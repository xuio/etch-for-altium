"""Source contracts for library.pvlib.inspect / pcb.padvia_links.inspect (F06-PVLIB1, read-only) and
library.pvlib.export (F06-PVLIB3/4, write); not yet live-proven."""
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


def test_read_only_actions_never_touch_the_installed_library_list_or_dialogs():
    full = _src()
    body = full[full.index("internal static object PvLibInspect("):full.index("internal static object PvLibExport(")]
    src = "\n".join(line for line in body.splitlines() if not line.lstrip().startswith("//"))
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


def _export_body() -> str:
    src = _src()
    start = src.index("internal static object PvLibExport(")
    return src[start:src.index("\n    }\n", start)]


def test_export_is_a_catalogued_write_action_with_if_hash_and_out_dir():
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text()
    dispatch = (PLUGIN / "ManagedActions.cs").read_text()
    params = json.loads((ROOT / "fixtures/action-schemas/params.json").read_text())
    mcp = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    api = (ROOT / "docs/MANAGED-API.md").read_text()
    changelog = (ROOT / "CHANGELOG.md").read_text()
    unreleased = changelog[changelog.index("## Unreleased"):changelog.index("\n## ", changelog.index("## Unreleased") + 5)]
    action = "library.pvlib.export"
    assert re.search(rf'new\("{re.escape(action)}", "[a-z-]+", "available", true,', catalog)
    assert f'"{action}" => PadViaLibraryActions.PvLibExport(' in dispatch
    assert {"source", "out_dir", "if_hash"} <= set(params[action])
    assert re.search(rf"'{re.escape(action)}': _d\('write-design', \{{[^}}]*\"out_dir\"", mcp)
    assert f"`{action}`" in api and f"`{action}`" in unreleased


def test_export_requires_if_hash_and_refuses_a_changed_source():
    body = _export_body()
    assert 'JsonFields.Only(parameters, "library.pvlib.export params", "source", "out_dir", "if_hash", "if_absent", "name")' in body
    assert 'throw new ApiException(400, "FIELD_REQUIRED", "if_hash")' in body
    assert '"PVLIB_EXPORT_SOURCE_HASH_MISMATCH"' in body and "ReadOnlyDocumentGuard.Begin(" in body
    assert '"PVLIB_EXPORT_SOURCE_MUTATED"' in body and "guard.Seal(" in body
    assert "sourceWasOpen" in body and "Close(client, source)" in body


def test_export_adds_templates_natively_saves_sealed_and_reads_back():
    body = _export_body()
    assert 'ProjectScaffoldActions.CreateNativeDocument(client, "PVLIB", "PCB", target)' in body
    assert "PCB.IPCB_PadViaLibraryHelper.AddTemplate_1(library, template)" in body
    assert "AddTemplateByPrimitive" not in body
    assert "RestartRollbackCore.Sealed(document.DoSafeFileSave(" in body and "EtchSelfWriteGuard.BeginSelfSave()" in body
    assert 'IClientHelper.OpenDocument(client, "PVLIB", target)' in body and "Templates(reread)" in body
    assert '"PVLIB_EXPORT_READBACK_MISMATCH"' in body
    rollback = body[body.index("catch"):]
    assert "File.Delete(target)" in rollback and "throw new ApiException(api?.HttpStatus" in rollback  # CLOSEAUDIT6: rethrown with the rollback verdict


def test_export_if_hash_accepts_both_printed_forms():
    """F06-PVLIB-FIX2: etch prints hashes as "sha256:<hex>" (native_sha256), so a caller passing one back works;
    bare hex too, any case; anything else (wrong length, other prefix) stays the 409 mismatch refusal."""
    body = _export_body()
    assert 'Etch.ProviderData.FileSha256.Bare(JsonFields.String(parameters, "if_hash")' in body
    assert "Etch.ProviderData.FileSha256.Matches(ifHash, sourceSha)" in body
    assert 'JsonFields.String(parameters, "if_hash") ?? throw new ApiException(400, "FIELD_REQUIRED", "if_hash")).ToLowerInvariant()' not in body
    api = (ROOT / "docs/MANAGED-API.md").read_text()
    doc = api[api.index("`library.pvlib.export` `{source, out_dir, if_hash"):][:1500]
    assert '"sha256:<hex>"' in doc and "bare hex" in doc


def test_export_closes_the_source_it_opened_on_every_refusal():
    """F06-PVLIB-FIX2 (code review): PVLIB_EXPORT_NO_TEMPLATES (and every other failure after the source was
    opened) closes the source document again when this call opened it."""
    body = _export_body()
    opened = body.index("PcbTopologyActions.Open(")
    guarded = body.index("try", opened)
    assert guarded < body.index("ReadOnlyDocumentGuard.Begin(") < body.index('"PVLIB_BOARD_LIBRARY_UNAVAILABLE"')
    assert guarded < body.index('"PVLIB_EXPORT_NO_TEMPLATES"')
    final = body[body.rindex("finally"):]
    assert body.rindex("finally") > body.index('"PVLIB_EXPORT_NO_TEMPLATES"')
    assert "if (!sourceWasOpen)" in final and "Close(client, source)" in final
    assert 'receipt["source_closed_after"] = IClientHelper.GetDocumentByPath(client, source) is null' in final
