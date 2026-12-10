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
