"""HASH-CASE-SWEEP: every caller-supplied expected hash is compared through the one normalization.

RULES-STALE1 (pcb.rules.import) and JRNROLL-LIVE2 (pcb.grids.apply) refused an unchanged file because the expected
sha256 came upper case (Get-FileHash) or "sha256:"-prefixed and the action compared it with `!=` / `Equals`.
Managed code uses Etch.ProviderData.FileSha256.Matches (or feeds FileSha256.Bare into a fixed-time compare); Python
uses etch_for_altium.artifacts.sha256_matches.
"""
from __future__ import annotations

import hashlib
import re
from pathlib import Path

import pytest

from etch_for_altium.artifacts import sha256_bare, sha256_matches

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native" / "managed-plugin" / "src"
CS_FILES = sorted(p for d in ("Etch.Plugin", "Etch.ProviderData") for p in (SRC / d).rglob("*.cs")
                  if "/obj/" not in p.as_posix() and "/bin/" not in p.as_posix())

# An identifier or parameter literal that names a caller-supplied expected hash.
EXP = r'(?:\b(?:\w+\.)?[Ee]xpected\w*(?:Sha|Hash)\w*\b|"expected_\w*(?:sha|hash)\w*"\)|"if_hash"\))'
RAW_COMPARE = re.compile(
    rf'{EXP}\s*(?:!=|==)\s*(?!null\b|""|0\b)|(?<!\.Length )(?:!=|==)\s*(?:Qualified\()?{EXP}'
    rf'|\.Equals\(\s*{EXP}|{EXP}(?:\?\.Trim\(\))?\.Equals\(|string\.Equals\((?:[^,;()]|\([^()]*\))*,\s*{EXP}|string\.Equals\(\s*{EXP}')


@pytest.mark.parametrize("path", CS_FILES, ids=lambda p: p.name)
def test_managed_expected_hash_comparisons_use_file_sha256_matches(path: Path) -> None:
    offenders = []
    for no, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        code = line.split("//")[0]
        if "FileSha256." in code or not RAW_COMPARE.search(code):
            continue
        offenders.append(f"{path.name}:{no}: {code.strip()[:140]}")
    assert not offenders, "compare expected hashes with FileSha256.Matches:\n" + "\n".join(offenders)


# Sites whose expected hash sits in a plain `expected` / `before` variable (the scan above cannot see them).
ACTION_SITES = [
    ("pcb.grids.apply", "PcbGridActions.cs", "!FileSha256.Matches(expected, before)"),
    ("pcb.rules.import", "PcbRuleImportActions.cs", "Etch.ProviderData.FileSha256.Matches(expected, input)"),
    ("pcb.stackup.apply", "PcbStackupActions.cs", "!FileSha256.Matches(expected, beforeHash)"),
    ("pcb.exchange", "PcbExchangeActions.cs", "!FileSha256.Matches(expected, before)"),
    ("pcb.construction", "PcbConstructionActions.cs", "!FileSha256.Matches(expected, input)"),
    ("project.options.apply", "ProjectOptionsActions.cs", "!FileSha256.Matches(expectedHash, Hash(projectPath))"),
    ("outjob.*.apply", "OutJobActions.cs", "!Etch.ProviderData.FileSha256.Matches(expected, before)"),
    ("library.model.*", "LibraryModelActions.cs", "!FileSha256.Matches(expected, libraryBefore)"),
    ("variant.delete", "VariantDeleteActions.cs", "!FileSha256.Matches(expected, before)"),
    ("schematic.*", "SchematicActions.cs", "!FileSha256.Matches(expected, before)"),
    ("multiboard.assembly.*", "MultiBoardAssemblyActions.cs", "!FileSha256.Matches(expected, actual)"),
    ("plan state (content_hash)", "WorkspaceStateActions.cs", 'FileSha256.Matches(expected, saved["content_hash"]'),
    ("plan hash (fixed-time)", "ChangeSetActions.cs", "GetBytes(FileSha256.Bare(expectedPlan))"),
    ("FixedHash helper", "ConnectivityActions.cs", "FixedHash(string expected, string actual) => FileSha256.Matches(expected, actual);"),
]


@pytest.mark.parametrize(("action", "file", "snippet"), ACTION_SITES, ids=[a for a, _, _ in ACTION_SITES])
def test_action_compares_expected_hash_in_any_printed_form(action: str, file: str, snippet: str) -> None:
    text = next(SRC.rglob(file)).read_text(encoding="utf-8")
    assert snippet in text, f"{action}: {file} must compare its expected hash with FileSha256.Matches/Bare"


PY_SITES = ["etch_cli.py", "etch_daily.py", "managed_bridge.py", "model_alignment.py", "schematic_plan_ir.py"]


@pytest.mark.parametrize("module", PY_SITES)
def test_python_expected_hash_checks_use_sha256_matches(module: str) -> None:
    text = (ROOT / "src" / "etch_for_altium" / module).read_text(encoding="utf-8")
    assert "sha256_matches(" in text


HASH = hashlib.sha256(b"etch").hexdigest()
OTHER = hashlib.sha256(b"other").hexdigest()


@pytest.mark.parametrize(("expected", "ok"), [
    (HASH, True), (HASH.upper(), True), ("sha256:" + HASH, True), ("SHA256:" + HASH.upper(), True), (f"  {HASH}\n", True),
    (OTHER, False), (OTHER.upper(), False), ("sha256:" + OTHER, False), (HASH[:-1], False), ("", False), (None, False),
], ids=["lower", "upper", "prefixed", "upper-prefixed", "padded", "other", "other-upper", "other-prefixed", "short",
        "empty", "none"])
def test_sha256_matches_accepts_any_printed_form_and_refuses_other_hashes(expected: str | None, ok: bool) -> None:
    assert sha256_matches(expected, HASH) is ok
    assert sha256_matches(expected, "sha256:" + HASH) is ok
    assert sha256_bare("Sha256:" + HASH.upper()) == HASH


# HASH-CASE2: the managed helpers themselves (ProviderDataCli), one case per helper kind. The ruling (main 01:22):
# absent/empty keeps refusing where it refused before, a malformed non-empty value is refused with the site's code,
# only upper case and the "sha256:" prefix become accepted.
def _cli(tmp_path: Path, command: str, payload: dict) -> dict:
    import json
    import subprocess

    from providerdata_cli import ensure_cli

    cli = ensure_cli()
    path = tmp_path / f"{command}.json"
    path.write_text(json.dumps(payload), encoding="utf-8")
    result = subprocess.run(["dotnet", str(cli), command, "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr[-400:]
    return json.loads(result.stdout)


MANAGED_CASES = [
    (HASH.upper(), True), ("sha256:" + HASH, True), ("SHA256:" + HASH.upper(), True), (HASH, True),
    (OTHER.upper(), False), ("sha256:" + OTHER, False), ("", False), ("ABC1", False),
]
MANAGED_IDS = ["upper", "prefixed", "upper-prefixed", "lower", "other-upper", "other-prefixed", "empty", "malformed"]


@pytest.mark.parametrize(("expected", "ok"), MANAGED_CASES + [(None, False)], ids=MANAGED_IDS + ["none"])
def test_managed_file_sha256_matches(tmp_path: Path, expected: str | None, ok: bool) -> None:
    payload = {"op": "sha256-matches", "actual": HASH} | ({} if expected is None else {"expected": expected})
    assert _cli(tmp_path, "plugin-reliability", payload) == {"matches": ok}


@pytest.mark.parametrize(("expected", "ok"), MANAGED_CASES, ids=MANAGED_IDS)
def test_managed_annotate_plan_hash_gate(tmp_path: Path, expected: str, ok: bool) -> None:
    # pcb.reannotate / schematic.annotate: the plan's content_hash is "sha256:" + lower hex.
    payload = {"step": "plan-hash", "expected": expected, "actual": "sha256:" + HASH, "code": "ANNOTATE_PLAN_STALE"}
    result = _cli(tmp_path, "annotate-apply-step", payload)
    if ok:
        assert result == {"allowed": True}
    else:
        assert (result["refusal"], result["status"]) == ("ANNOTATE_PLAN_STALE", 409)
