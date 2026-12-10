"""Source contracts for library.pvlib.inspect / pcb.padvia_links.inspect (F06-PVLIB1, read-only; not yet live-proven)."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
ACTIONS = ("library.pvlib.inspect", "pcb.padvia_links.inspect")


def _src() -> str:
    return (PLUGIN / "PadViaLibraryActions.cs").read_text()


def test_actions_are_catalogued_dispatched_and_documented():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    dispatch = (PLUGIN / "ManagedActions.cs").read_text()
    params = json.loads((ROOT / "fixtures/action-schemas/params.json").read_text())
    mcp = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    api = (ROOT / "docs/MANAGED-API.md").read_text()
    changelog = (ROOT / "CHANGELOG.md").read_text()
    unreleased = changelog[changelog.index("## Unreleased"):changelog.index("\n## ", changelog.index("## Unreleased") + 5)]
    for action in ACTIONS:
        assert re.search(rf'new\("{re.escape(action)}", "[a-z-]+", "available", false,', catalog), action
        assert f'"{action}" => PadViaLibraryActions.' in dispatch, action
        assert action in params, action
        assert f"'{action}': _d('read'," in mcp, action
        assert f"`{action}`" in api, action
        assert f"`{action}`" in unreleased, action


def test_pvlib_inspect_opens_the_file_read_only_and_closes_what_it_opened():
    src = _src()
    body = src[src.index("internal static object PvLibInspect("):src.index("internal static object LinksInspect(")]
    assert 'JsonFields.Only(parameters, "library.pvlib.inspect params", "path", "artifact_path")' in body
    assert '.PvLib"' in src and '"PVLIB_NOT_FOUND"' in src
    assert 'IClientHelper.OpenDocument(client, "PVLIB", path)' in src
    assert "ReadOnlyDocumentGuard.Begin(" in body and "guard.Seal(" in body
    assert "wasOpen" in body and "finally" in body and "Close(client, path)" in body
    assert '"PVLIB_DOCUMENT_UNAVAILABLE"' in src and '"READ_ONLY_INSPECTION_MUTATED_FILE"' in src


def test_links_inspect_reports_linked_unlinked_out_of_date():
    src = _src()
    body = src[src.index("internal static object LinksInspect("):]
    assert 'JsonFields.Only(parameters, "pcb.padvia_links.inspect params", "path", "artifact_path", "limit")' in body
    for status in ('"linked"', '"unlinked"', '"out_of_date"', '"missing_template"'):
        assert status in src, status
    assert "GetState_TemplateLink(" in src and "GetState_RevisionID()" in src


def test_never_touches_the_installed_library_list_or_dialogs():
    src = "\n".join(line for line in _src().splitlines() if not line.lstrip().startswith("//"))
    for forbidden in ("AddRemoveLibraries", "InstallLibrary", "UninstallLibrary", "AddTemplate", "DeleteTemplate",
                      "RemoveTemplate", "DoSafeFileSave", "ActionDialogPolicy"):
        assert forbidden not in src, forbidden


def test_template_rows_carry_kind_sizes_and_a_content_hash():
    src = _src()
    row = src[src.index("static JsonObject TemplateRow("):][:3000]
    for key in ('"name"', '"template_id"', '"kind"', '"revision_id"', '"library_id"', '"hole_nm"', '"template_sha256"'):
        assert key in row, key
    assert '["kind"] = Kind(template)' in row
    assert 'AltiumCast.ViaTemplate(template) is not null ? "via" : "pad"' in src


def test_worker_compiles_the_new_file_if_it_lists_files():
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    if "<Compile Include=" in worker and "PcbHoleActions.cs" in worker:
        assert "PadViaLibraryActions.cs" in worker
