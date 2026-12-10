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
    assert "PcbActions.ClearTransientViolations(" in body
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
