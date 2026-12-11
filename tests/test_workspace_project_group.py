"""workspace.project_group.import / .export are native project-group (.DsnWrk) actions on the live
IWSM_Workspace (Import_FromFile / Export_ToFile / DM_WorkspaceFullPath), never a show_document side effect or a
text write; import refuses unsaved changes, export is hash-guarded and reads the members back after a reopen."""

from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
NAMES = ("workspace.project_group.import", "workspace.project_group.export")


def _source() -> str:
    return (SRC / "Etch.Plugin/WorkspaceProjectGroupActions.cs").read_text(encoding="utf-8")


def test_actions_are_registered_in_catalog_dispatch_worker_and_mcp():
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    dispatch = (SRC / "Etch.Plugin/ManagedActions.cs").read_text(encoding="utf-8")
    worker = (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    mcp = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text(encoding="utf-8")
    params = (ROOT / "fixtures/action-schemas/params.json").read_text(encoding="utf-8")
    for name in NAMES:
        assert f'new("{name}", "workspace", "available"' in catalog
        assert f'"{name}" => WorkspaceProjectGroupActions.' in dispatch
        assert f"'{name}': _d(" in mcp
        assert f'"{name}":' in params
    assert 'Include="..\\Etch.Plugin\\WorkspaceProjectGroupActions.cs"' in worker


def test_open_uses_native_import_refuses_unsaved_and_reads_back_path_and_members():
    source = _source()
    body = source[source.index("internal static object Open("):source.index("internal static object Save(")]
    assert 'JsonFields.Only(parameters, "workspace.project_group.import params", "path");' in body
    assert "workspace.Import_FromFile(path, true);" in body
    assert '"PROJECT_GROUP_UNSAVED_CHANGES"' in body
    assert '"PROJECT_GROUP_OPEN_PATH_DRIFT"' in body
    assert '"PROJECT_GROUP_MUTATED_FILE"' in body
    assert "show_document" not in source and "File.WriteAll" not in source


def test_save_is_hash_guarded_exports_natively_and_reopens_for_readback():
    source = _source()
    body = source[source.index("internal static object Save("):]
    assert 'JsonFields.Only(parameters, "workspace.project_group.export params", "out_path", "if_hash");' in body
    assert '"PROJECT_GROUP_HASH_STALE"' in body
    assert '"PROJECT_GROUP_OUT_EXISTS"' in body
    assert "workspace.Export_ToFile(outPath);" in body
    assert "workspace.Import_FromFile(outPath, true);" in body
    assert '"PROJECT_GROUP_READBACK_MISMATCH"' in body


def test_docs_and_changelog_describe_both_actions():
    api = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    changelog = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    for name in NAMES:
        assert f"`{name}`" in api and f"`{name}`" in changelog


# P10-WSOPEN3: hash compare strips "sha256:" on both sides; the workspace switch of import/export is expected by the
# job lifecycle only for the exact .DsnWrk paths the action reports in resource_actuals.document_paths.
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
HEX = "ab" * 32


def _cli(tmp_path: Path, command: str, **values) -> dict:
    import json
    import subprocess

    import pytest

    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), command, "--input", str(path)], text=True))


def test_sha256_equal_strips_prefix_on_both_sides(tmp_path):
    for left in (HEX, "sha256:" + HEX, " SHA256:" + HEX.upper() + " "):
        for right in (HEX, "sha256:" + HEX):
            assert _cli(tmp_path, "sha256-equal", left=left, right=right)["equal"] is True
    assert _cli(tmp_path, "sha256-equal", left="a" * 64, right="sha256:" + HEX)["equal"] is False
    assert _cli(tmp_path, "sha256-equal", left=HEX, right=None)["equal"] is False
    assert _cli(tmp_path, "sha256-equal", left="", right="")["equal"] is False


def test_workspace_switch_expected_only_for_reported_dsnwrk_paths(tmp_path):
    old, new = r"C:\s\old.DsnWrk", r"C:\s\new.DsnWrk"
    reported = [old, new]
    for action in ("workspace.project_group.import", "workspace.project_group.export"):
        assert _cli(tmp_path, "lifecycle-workspace-switch", action=action, path=old, document_paths=reported)["expected"] is True
        assert _cli(tmp_path, "lifecycle-workspace-switch", action=action, path=new.upper(), document_paths=reported)["expected"] is True
        assert _cli(tmp_path, "lifecycle-workspace-switch", action=action, path=r"C:\s\other.DsnWrk", document_paths=reported)["expected"] is False
        assert _cli(tmp_path, "lifecycle-workspace-switch", action=action, path=r"C:\s\a.PrjPcb", document_paths=reported + [r"C:\s\a.PrjPcb"])["expected"] is False
        assert _cli(tmp_path, "lifecycle-workspace-switch", action=action, path=old, document_paths=[])["expected"] is False
    for action in ("workspace.close_project", "workspace.open_project", "workspace.inspect"):
        assert _cli(tmp_path, "lifecycle-workspace-switch", action=action, path=old, document_paths=reported)["expected"] is False


def test_export_hash_compare_and_reported_paths_are_wired():
    source = _source()
    save = source[source.index("internal static object Save("):source.index("private static string GroupPath(")]
    opened = source[source.index("internal static object Open("):source.index("internal static object Save(")]
    assert "DocumentLifecycleCore.Sha256Equal(ifHash, currentHash)" in save
    assert 'Replace("sha256:", "")' not in source
    assert "resource_actuals = new { document_paths = ReportedPaths(current, outPath), workspace_switch_released_paths = SwitchReleased(openBefore, client, current) }" in save
    assert "resource_actuals = new { document_paths = ReportedPaths(pathBefore, path), workspace_switch_released_paths = SwitchReleased(openBefore, client, pathBefore) }" in opened
    lifecycle = (SRC / "Etch.Plugin/DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert lifecycle.count("DocumentLifecycleCore.WorkspaceSwitchExpected(_job.Action, ") == 3
    assert '"job-retained-workspace"' in lifecycle
