"""DRC-MARKERS-SAVE (B29): no etch save of a PcbDoc persists violation objects.

pcb.drc leaves its violation objects in the board's memory on purpose (design.show reads them). Every etch document
save therefore runs ONE pre-save step, PcbPreSave.Clear(document), right before the native save: on a PCB document it
removes the violation objects (PcbActions.ClearTransientViolations); on any other kind it does nothing. The worker adds
`cleared_violation_count` to the reply of every job that saved a PCB document.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
PLUGIN = SRC / "Etch.Plugin"
HELPER = PLUGIN / "PcbPreSave.cs"

SAVE = re.compile(r'([A-Za-z_][\w\.]*)\.(DoSafeFileSave|DoSafeChangeFileNameAndSave)\(')
PRE = re.compile(r'^\s*PcbPreSave\.Clear\(([A-Za-z_][\w\.]*)\);\s*$')


def _save_sites():
    for path in sorted(PLUGIN.rglob("*.cs")):
        if path == HELPER or "/obj/" in path.as_posix():
            continue
        lines = path.read_text(encoding="utf-8").splitlines()
        for index, line in enumerate(lines):
            stripped = line.lstrip()
            if stripped.startswith("//") or stripped.startswith("///"):
                continue
            for match in SAVE.finditer(line):
                if line[: match.start()].count('"') % 2:
                    continue  # inside a string literal (route/authority text)
                yield path, index, lines, match.group(1)


def test_save_sites_exist():
    assert sum(1 for _ in _save_sites()) >= 90


def test_every_document_save_runs_the_pcb_pre_save_step():
    missing = []
    for path, index, lines, target in _save_sites():
        previous = next((lines[i] for i in range(index - 1, -1, -1) if lines[i].strip()), "")
        match = PRE.match(previous)
        if not match or match.group(1) != target:
            missing.append(f"{path.name}:{index + 1}: {lines[index].strip()[:90]}")
    assert not missing, f"{len(missing)} saves without PcbPreSave.Clear: {missing[:6]}"


def test_pre_save_step_clears_violations_on_pcb_documents_only():
    body = HELPER.read_text(encoding="utf-8")
    assert "internal static int Clear(" in body
    assert 'GetKind()' in body and '"PCB"' in body
    assert "PcbActions.ResetErrorMarkers(" in body
    assert "[ThreadStatic]" in body and "Reset()" in body and "Annotate(" in body


def test_worker_reports_cleared_violation_count():
    entry = (SRC / "Etch.Worker/WorkerEntry.cs").read_text(encoding="utf-8")
    assert "PcbPreSave.Reset()" in entry
    assert entry.index("PcbPreSave.Reset()") < entry.index("PcbPreSave.Annotate(Etch.Plugin.ManagedActions.Execute(")
    assert '"cleared_violation_count"' in HELPER.read_text(encoding="utf-8")
    csproj = (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert r'<Compile Include="..\Etch.Plugin\PcbPreSave.cs" Link="PcbPreSave.cs" />' in csproj


def test_drc_keeps_in_memory_markers_and_does_not_save():
    text = (PLUGIN / "PcbActions.cs").read_text(encoding="utf-8")
    start = text.index("internal static object RunDrc(")
    body = text[start:text.index("internal static object Initialize(", start)]
    assert "DoSafeFileSave" not in body and "PcbPreSave" not in body


def test_docs_and_changelog_describe_the_pre_save_clear():
    api = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    assert "cleared_violation_count" in api
    assert "saved before this fix or by Altium itself" in api
    changelog = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    start = changelog.index("\n## Unreleased")
    assert "cleared_violation_count" in changelog[start:changelog.index("\n## ", start + 1)]


# MARKERS-FIX: live (MARKERS-LIVE2 A1/A2) the reply said cleared 155/143 but the saved PcbDoc still held the violations.
# RemovePCBObject alone does not take them off the board that DoSafeFileSave writes; the working
# pcb.maintenance.run reset-error-markers path follows it with the native PCB:ResetAllErrorMarkers (+ DoEvents) and
# re-counts. Clear uses that same sequence and counts what is really gone.
def _clear_body():
    text = HELPER.read_text(encoding="utf-8")
    start = text.index("internal static int Clear(")
    return text[start:text.index("internal static object Annotate(", start)]


def test_pre_save_clear_uses_the_native_reset_only():
    # SAVEREOPEN1B: RemovePCBObject on the violations, then the native reset, faulted in ADVPCB.DLL after a large DRC
    # pass (BENCH1R-3H); the native reset alone drops them (b1ac, live).
    body = _clear_body()
    count = body.index("ObjectsOfKind(")
    assert "ClearTransientViolations(" not in body and "RemovePCBObject(" not in body
    reset = body.index("PcbActions.ResetErrorMarkers(")
    assert count < reset
    # the count after the native reset is read from a fresh board handle (the instance the save writes)
    after = body[reset:]
    assert "GetPCBBoardByPath(" in after and "ObjectsOfKind(" in after


def test_pre_save_clear_leaves_boards_without_violations_alone():
    body = _clear_body()
    remove = body.index("PcbActions.ResetErrorMarkers(")
    assert re.search(r"if \(before == 0\)", body[:remove]), "no violations: no removal, no native command"


def test_pre_save_clear_counts_removed_objects_and_warns_on_remaining():
    body = _clear_body()
    assert "before - remaining" in body
    helper = HELPER.read_text(encoding="utf-8")
    assert '"pre_save_remaining_violation_count"' in helper
    assert '"pre_save_warnings"' in helper
    annotate = helper[helper.index("internal static object Annotate("):]
    assert "remaining" in annotate and "Reset()" in helper


def test_maintenance_reset_error_markers_uses_the_native_reset_only():
    # SAVEREOPEN1C: RemovePCBObject on a large DRC's violations followed by PCB:ResetAllErrorMarkers faulted in ADVPCB
    # (SAVEREOPEN1B); the maintenance action runs no DRC and keeps PcbActions.ResetViolations (DrcRows removes only, REMOVE-RESET2E).
    text = (PLUGIN / "PcbAdvancedActions.cs").read_text(encoding="utf-8")
    start = text.index('else if (operation == "reset-error-markers")')
    block = text[start:text.index("else", start + 40)]
    assert "removedViolations = PcbActions.ResetViolations(client, path);" in block
    assert "ClearTransientViolations(" not in block and "RemovePCBObject(" not in block
    assert "IPCB_Board.RemovePCBObject for every eViolationObject" not in text


def test_docs_and_changelog_describe_the_remaining_warning():
    api = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    assert "pre_save_remaining_violation_count" in api
    changelog = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    start = changelog.index("\n## Unreleased")
    assert "pre_save_remaining_violation_count" in changelog[start:changelog.index("\n## ", start + 1)]
