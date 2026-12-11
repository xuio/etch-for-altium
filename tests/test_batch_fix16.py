"""BATCH-FIX16.

F17 (READONLY-FIX9, par7 job ebe3d38d): workspace.project_group.export saved the .DsnWrk correctly, but the job ended
422 DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED: its own reopen (IWSM_Workspace.Import_FromFile) closed the member
project's open documents (PcbDoc + three SchDocs) and the previous unsaved project group, and the lifecycle read each
one as OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED. The action now reports the documents its switch released
(resource_actuals.workspace_switch_released_paths) and the lifecycle accepts exactly those for import/export.

F20 (READONLY-FIX11, par7 job a85fc386): harness.inspect on a .PrjHar -> ALTIUM_OPERATION_FAILED "The method or
operation is not implemented": BuildHarnessInspection read DM_HarnessConnectorCount/DM_HarnessNetCount directly, and
Har.Core's DocumentAdapterBase throws NotImplementedException there (the same members workspace.inspect already
degrades, PRJHAR-INSPECT-NIE).

Census: every test that builds or `dotnet run`s a tool project holds that project's lock (and the shared
Etch.ProviderData lock when the project references it), so pytest-xdist workers never build the same obj/ at once.
"""

from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
TESTS = ROOT / "tests"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
EXPORT, IMPORT = "workspace.project_group.export", "workspace.project_group.import"


def _cli(tmp_path: Path, command: str, **values) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), command, "--input", str(path)], text=True))


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


# F17 ---------------------------------------------------------------------------------------------------------------

def test_switch_released_accepts_exactly_the_reported_documents(tmp_path):
    pcb, sch, old = r"C:\w\s4c\Bench1R.PcbDoc", r"C:\w\s4c\TOP.SchDoc", "Project Group 1.DsnWrk"
    released = [pcb, sch, old]
    for action in (EXPORT, IMPORT):
        for path in (pcb, sch.upper(), old):
            assert _cli(tmp_path, "lifecycle-workspace-released", action=action, path=path, released_paths=released)["released"] is True
        assert _cli(tmp_path, "lifecycle-workspace-released", action=action, path=r"C:\w\s4c\MCU.SchDoc", released_paths=released)["released"] is False
        assert _cli(tmp_path, "lifecycle-workspace-released", action=action, path=pcb, released_paths=[])["released"] is False
        assert _cli(tmp_path, "lifecycle-workspace-released", action=action, path="", released_paths=released)["released"] is False
    for action in ("workspace.close_project", "workspace.open_project", "harness.inspect"):
        assert _cli(tmp_path, "lifecycle-workspace-released", action=action, path=pcb, released_paths=released)["released"] is False


def test_export_and_import_report_what_their_switch_released():
    source = (SRC / "Etch.Plugin/WorkspaceProjectGroupActions.cs").read_text(encoding="utf-8")
    save = _between(source, "internal static object Save(", "private static string GroupPath(")
    opened = _between(source, "internal static object Open(", "internal static object Save(")
    for body, reopen in ((save, "workspace.Import_FromFile(outPath, true);"), (opened, "workspace.Import_FromFile(path, true);")):
        assert body.index("OpenDocumentPaths(client)") < body.index(reopen)
        assert "workspace_switch_released_paths = SwitchReleased(" in body
    # The export reopen must not meet a modified document (Altium would ask to save it): refuse first, like import.
    assert save.index("ModifiedDocuments(client)") < save.index("workspace.Export_ToFile(outPath);")
    assert "PROJECT_GROUP_UNSAVED_CHANGES" in save


def test_lifecycle_reads_and_applies_the_released_paths():
    lifecycle = (SRC / "Etch.Plugin/DocumentLifecycle.cs").read_text(encoding="utf-8")
    actuals = _between(lifecycle, "private static ResourceActuals Actuals(", "private static JsonObject WorkerIdentity()")
    assert '"workspace_switch_released_paths"' in actuals
    release = _between(lifecycle, "var intentionalRelease =", "var ownership =")
    assert "DocumentLifecycleCore.WorkspaceSwitchReleased(_job.Action, initial.Path, resourceActuals.SwitchReleasedPaths)" in release


# F20 ---------------------------------------------------------------------------------------------------------------

def test_harness_inspection_degrades_the_counts_a_harness_document_does_not_implement():
    source = (SRC / "Etch.Plugin/WorkspaceActions.cs").read_text(encoding="utf-8")
    build = _between(source, "internal static object BuildHarnessInspection(", "internal static class ProjectLoadTransient")
    for member in ("DM_HarnessConnectorCount", "DM_HarnessNetCount"):
        assert f"document.{member}()" not in build
        assert f"NotImplementedField(document.{member})" in build


# project_lock census ----------------------------------------------------------------------------------------------

DOTNET_TOOL = re.compile(r'"dotnet",\s*"(run|build)"')
# A call that needs no lock, with the reason.
UNLOCKED_OK = {
    "test_providerdata_cli_overlay.py": "asserts the build command, never runs it",
    "test_routing_geometry_numeric.py": "dotnet run of a fresh project in its own tmp_path_factory folder",
    "test_routing_quality_numeric.py": "dotnet run of a fresh project in its own tmp_path_factory folder",
}


def _unlocked_calls(path: Path) -> list[int]:
    lines = path.read_text(encoding="utf-8").splitlines()
    bad = []
    for index, line in enumerate(lines):
        if not DOTNET_TOOL.search(line) or line.lstrip().startswith(("#", "assert")):
            continue
        start = next((j for j in range(index, -1, -1) if "subprocess." in lines[j]), None)
        if start is None:  # a command list built for a later call (providerdata_cli.build_command): checked below
            continue
        indent = len(lines[start]) - len(lines[start].lstrip())
        parent = next((lines[j] for j in range(start - 1, -1, -1)
                       if lines[j].strip() and len(lines[j]) - len(lines[j].lstrip()) < indent), "")
        if not re.match(r"\s*with .*_lock\(", parent):
            bad.append(index + 1)
    return bad


def test_every_tool_build_or_run_holds_its_project_lock():
    unlocked = {path.name: lines for path in sorted(TESTS.glob("*.py"))
                if path.name not in UNLOCKED_OK and (lines := _unlocked_calls(path))}
    assert unlocked == {}


def test_providerdata_cli_build_is_locked_and_rechecked():
    source = (TESTS / "providerdata_cli.py").read_text(encoding="utf-8")
    ensure = _between(source, "def ensure_cli()", "class _LazyCli")
    assert "with tool_lock(PROJECT):" in ensure
    locked = ensure[ensure.index("with tool_lock(PROJECT):"):]
    assert "_fresh()" in locked and locked.index("_fresh()") < locked.index("subprocess.run(build_command()")


def test_tool_lock_takes_the_shared_provider_data_lock_first(tmp_path):
    from dotnet_build_lock import PROVIDER_DATA, lock_order

    plain = tmp_path / "Plain/Plain.csproj"
    plain.parent.mkdir()
    plain.write_text("<Project />", encoding="utf-8")
    referencing = tmp_path / "Ref/Ref.csproj"
    referencing.parent.mkdir()
    referencing.write_text('<Project><ItemGroup><ProjectReference Include="..\\Etch.ProviderData\\Etch.ProviderData.csproj" />'
                           "</ItemGroup></Project>", encoding="utf-8")
    smoke = tmp_path / "Smoke"
    smoke.mkdir()
    (smoke / "Smoke.csproj").write_text(referencing.read_text(encoding="utf-8"), encoding="utf-8")
    assert lock_order(plain) == [plain]
    assert lock_order(referencing) == [PROVIDER_DATA, referencing]
    assert lock_order(smoke) == [PROVIDER_DATA, smoke / "Smoke.csproj"]
    assert lock_order(PROVIDER_DATA) == [PROVIDER_DATA]
