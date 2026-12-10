"""Shared read-only document guard: ReadOnlyGuardCore (via ProviderDataCli read-only-guard) decides, ReadOnlyDocumentGuard
applies it. A read-only action never resets the document modified flag (owner 2026-12-03, "Change all 8")."""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
A, B = "a" * 64, "b" * 64

# file -> (guard Begin count, error code(s) — one literal factory per Begin unless noted)
SITES = {
    "RoomActions.cs": (3, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "ConnectivityActions.cs": (2, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "PcbRoomStateActions.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "SchematicActions.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "PcbComponentStateActions.cs": (2, "READ_ONLY_COMPONENT_INSPECTION_MUTATED_DOCUMENT"),
    "PcbJumperActions.cs": (1, "PCB_JUMPERS_INSPECT_MUTATED_FILE"),
    "PcbActions.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "ReusableBlockActions.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "SchematicComponentLinkActions.cs": (2, "READ_ONLY_INSPECTION_MUTATED_FILE"),  # inspect + plan (RO-GUARD-2)
    "PcbCopperActions.cs": (1, "READ_ONLY_COPPER_INSPECTION_MUTATED_FILE"),
    # RO-GUARD-2 conversions of the old `if (!initiallyModified) SetModified(false)` finally pattern
    "QueryActions.cs": (2, "QUERY_MUTATED_FILE"),
    "GeometryDistanceActions.cs": (1, "DISTANCE_MUTATED_FILE"),
    "PcbCollisionActions.cs": (1, "COLLISION_MUTATED_FILE"),
    "SelectionActions.cs": (2, "SELECTION_READ_MUTATED"),
    "SchematicStateActions.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "PinTerminalActions.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "PinTerminalSources.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "ShowActions.cs": (1, ("SHOW_MUTATED_FILE", "SHOW_MODIFIED_DOCUMENT")),  # one factory, bytes vs flag
    # sessionQ: last two read paths of the old reset pattern (SchLib library.inspect, framed/sch-region render.document)
    "LibraryActions.cs": (1, "READ_ONLY_INSPECTION_MUTATED_FILE"),
    "RenderActions.cs": (1, "RENDER_MUTATED_FILE"),
}


def guard(tmp_path: Path, **values) -> tuple[int, dict]:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "guard.json"
    path.write_text(json.dumps({"action": "pcb.room.inspect", "path": "C:/x.PcbDoc", **values}), encoding="utf-8")
    run = subprocess.run(["dotnet", str(CLI), "read-only-guard", "--input", str(path)], text=True, capture_output=True)
    return run.returncode, json.loads(run.stdout)


@pytest.mark.parametrize("initially, after, h_after, code, unchanged, mutated", [
    (False, False, A, 0, True, False),                                    # clean before and after: verified
    (True, True, A, 0, "unverified_document_already_modified", False),   # already modified: only the hash is verified
    (False, True, A, 5, None, True),                                      # flag set during the call: fail, flag left set
    (False, False, B, 5, None, True),                                     # file bytes changed: fail
    (True, True, B, 5, None, True),                                       # already modified and bytes changed: fail
])
def test_guard_verdicts(tmp_path, initially, after, h_after, code, unchanged, mutated):
    rc, out = guard(tmp_path, initially_modified=initially, modified_after=after, hash_before=A, hash_after=h_after)
    assert rc == code and out["mutated"] is mutated and out["read_only_unchanged"] == unchanged
    if mutated:
        assert "left as found (not reset)" in out["message"] and out["details"]["modified_flag_left_set"] is after
        assert out["details"]["initially_modified"] is initially and out["details"]["before"] == A
        assert out["details"]["read_only_guard"] is True  # shared marker (design.state never absorbs it)


METHOD = re.compile(r"^    (?:internal|private|public)\s+static\s[^\n]*\(", re.M)


def guarded_methods(source: str):
    """Yield the body (from Begin to the method's closing brace) of every method that begins a guard."""
    for begin in re.finditer(r"ReadOnlyDocumentGuard\.Begin\(", source):
        start = [m.start() for m in METHOD.finditer(source, 0, begin.start())][-1]
        depth, i = 0, source.index("{", start)
        while True:
            depth += {"{": 1, "}": -1}.get(source[i], 0)
            if depth == 0:
                break
            i += 1
        yield source[start:begin.start()], source[begin.start():i]


def method_returns(body: str):
    """Returns of the method itself; returns inside lambda blocks (`=> { ... }`) belong to the lambda."""
    stack: list[bool] = []
    for match in re.finditer(r"[{}]|\breturn\b[^;]*;", body):
        token = match.group(0)
        if token == "{":
            stack.append(body[:match.start()].rstrip().endswith("=>"))
        elif token == "}":
            if stack:
                stack.pop()
        elif not any(stack):
            yield match


def test_every_guarded_return_is_sealed_or_verified():
    for name in SITES:
        for head, body in guarded_methods((POC / name).read_text(encoding="utf-8")):
            assert "SetModified(false)" not in head + body, name
            assert "guard.Seal(" in body or "guard.Verify()" in body, name
            for ret in method_returns(body):
                assert "guard.Seal(" in ret.group(0) or "guard.Verify()" in body[:ret.start()], (name, ret.group(0)[:120])


def test_guard_never_resets_the_modified_flag():
    helper = (POC / "ReadOnlyDocumentGuard.cs").read_text(encoding="utf-8")
    assert "SetModified" not in (POC / "RenderHighlight.cs").read_text(encoding="utf-8")  # RequireRenderReadOnly reset removed
    assert "SetModified" not in helper and "ReadOnlyGuardCore.Evaluate(" in helper
    for name, (count, code) in SITES.items():
        source = (POC / name).read_text(encoding="utf-8")
        # PcbActions (pcb.drc) and PcbComponentStateActions (validate_placement) keep a flag reset on their DRC-marker paths.
        if name not in ("PcbActions.cs", "PcbComponentStateActions.cs"):
            assert not re.search(r"if \(!(initiallyModified|modified|modifiedBefore|wasModified)\)\s*\w+\.SetModified\(false\);", source), name
            # Read-only paths never clear the flag. The only reset allowed in a guarded file is a WRITE action's rollback:
            # discard the failed in-memory edit, close, then restore the backup bytes (closing a modified document would
            # raise Altium's save prompt). It must sit outside every guarded method and have exactly that shape.
            for _prefix, body in guarded_methods(source):
                assert "SetModified(" not in body, name
            rollback = re.compile(r"\?\.SetModified\(false\);\s*Close\(client, path\);\s*File\.Copy\(backup, path, true\);")
            assert source.count("SetModified(false)") == len(rollback.findall(source)), name
        assert len(re.findall(r"ReadOnlyDocumentGuard\.Begin\(\w+, path, ", source)) == count, name
        for literal in (code if isinstance(code, tuple) else (code,)):
            assert source.count(f'new ApiException(500, "{literal}", message, details)') == count, (name, literal)
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "ReadOnlyDocumentGuard.cs" in worker
    design_state = (POC / "DesignStateActions.cs").read_text(encoding="utf-8")
    assert '"read_only_unchanged"];' in design_state  # guard verdict is observation-only for design-state hashing
    # A read-only violation is never absorbed into failed_scopes: shared marker predicate, no per-site suffix list.
    assert "ReadOnlyGuardCore.IsReadOnlyViolation(guarded.Code, guarded.Details as JsonNode)" in design_state
    assert "EndsWith(\"_MUTATED" not in design_state


def violation(tmp_path: Path, code: str, details=None) -> bool:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "violation.json"
    path.write_text(json.dumps({"code": code, "details": details}), encoding="utf-8")
    run = subprocess.run(["dotnet", str(CLI), "read-only-violation", "--input", str(path)], text=True, capture_output=True)
    assert run.returncode == 0, run.stderr
    return json.loads(run.stdout)["violation"]


@pytest.mark.parametrize("code, details, expected", [
    ("SHOW_MODIFIED_DOCUMENT", {"read_only_guard": True}, True),        # guard marker, code name irrelevant
    ("SELECTION_READ_MUTATED", {"read_only_guard": True}, True),
    ("SOME_FUTURE_GUARD_CODE", {"read_only_guard": True}, True),
    ("MBA_VALIDATE_MUTATED_STATE", None, True),                           # legacy hand-rolled codes
    ("LIBRARY_REVIEW_MUTATED_NATIVE", None, True),
    ("READ_ONLY_PULL_MUTATED_DOCUMENT", "MbaDoc changed", True),
    ("DRAFTSMAN_PREFLIGHT_MUTATED_DOCUMENT", None, True),
    ("UNEXPECTED_MODIFIED_DOCUMENT", None, True),
    ("PCBDOC_OPEN_FAILED", None, False),                                  # ordinary scope failures are absorbed
    ("MBA_INSPECT_FAILED", {"read_only_guard": False}, False),
    ("FILE_NOT_FOUND", {"path": "C:/x"}, False),
])
def test_read_only_violation_predicate(tmp_path, code, details, expected):
    assert violation(tmp_path, code, details) is expected


def test_guard_verdict_is_carried_into_results():
    """review-P #1: no site discards the verdict (read_only_unchanged reaches the result or per-sheet/per-target record)."""
    # pcb.connectivity.plan / pcb.component_links.plan: hash-bound plan output carries no read_only_unchanged (documented).
    exempt = {"ConnectivityActions.cs": 1}
    for name in SITES:
        source = (POC / name).read_text(encoding="utf-8")
        assert len(re.findall(r"^\s*guard\.Verify\(\);", source, re.M)) == exempt.get(name, 0), name
