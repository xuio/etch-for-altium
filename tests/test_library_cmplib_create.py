"""library.cmplib.create.apply (gap LB2): a new local .CmpLib through the SDK's detached component set. Registered as a
mutating, canary-required write; only the approved SDK route; never vault/GUID/item-name/dialog members; the publish
protocol (temp file, readback, atomic move without overwrite) lives in the Altium-free CmpLibCreateCore, whose cases
run in test_plugin_core_cases."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
ACTION_FILE = SRC / "Etch.Plugin/CmpLibCreateActions.cs"
CORE_FILE = SRC / "Etch.Plugin/CmpLibCreateCore.cs"
CODES = ("LIBRARY_CMPLIB_FILE_REQUIRED", "LIBRARY_CMPLIB_VAULT_REFUSED", "LIBRARY_CMPLIB_NOT_AVAILABLE",
         "LIBRARY_CMPLIB_LOAD_FAILED", "LIBRARY_CMPLIB_SAVE_FAILED", "LIBRARY_CMPLIB_SAVE_NO_FILE", "LIBRARY_CMPLIB_READBACK_MISMATCH",
         "OUTPUT_EXISTS")


def test_cmplib_create_registered_as_canary_write() -> None:
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    match = re.search(r'new\("library\.cmplib\.create\.apply", "library", "canary-required", true, "([^"]*)"\)', catalog)
    assert match and len(match.group(1)) <= 58
    assert '"library.cmplib.create.apply" => CmpLibCreateActions.Create(client, parameters)' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text(encoding="utf-8")
    worker = (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\CmpLibCreateActions.cs"' in worker and 'Include="..\\Etch.Plugin\\CmpLibCreateCore.cs"' in worker
    cores = (ROOT / "native/managed-plugin/tools/PluginCoreTests/PluginCoreTests.csproj").read_text(encoding="utf-8")
    assert "CmpLibCreateCore.cs" in cores and "CmpLibCreateActions.cs" not in cores


def test_cmplib_create_mcp_entry_and_example() -> None:
    from etch_for_altium import etch_mcp_capabilities

    entry = etch_mcp_capabilities.ACTIONS["library.cmplib.create.apply"]
    assert entry["effect"] == "write-design" and entry["params"]["out_dir"] == "host-path"
    example = json.loads((ROOT / "fixtures/action-schemas/params.json").read_text(encoding="utf-8"))["library.cmplib.create.apply"]
    assert set(example) == {"out_dir", "name", "if_absent", "components"} and example["if_absent"] is True


def test_cmplib_create_uses_only_the_approved_route() -> None:
    action = ACTION_FILE.read_text(encoding="utf-8")
    for member in ("CreateComponentSet()", "LoadFromFile(temp)", "DestroyAbstractObject(set)",
                   "CreateComponentDefinition()", "SetId(spec.Id)", "SetParentGroup(top)", "CreateRequiredParameter()",
                   "SetParameterName(name)", "CreateParameter()", "SetRequiredParameter(requiredParameter)", "SetValue(value)",
                   "RequireAllowedPath(raw)", 'JsonFields.Only(parameters, "library.cmplib.create.apply params"'):
        assert member in action, member
    for banned in ("SetVaultGUID", "SetVaultName", "SetFolderGUID", "SetLifecycleDefinitionGUID", "SetRevisionNamingSchemeGUID",
                   "SetTemplate", "LoadComponentTemplate", "GenerateItemNames", "GetItemNameGenerator",
                   "DownloadWithReplacementComponentLinks", "RunCreateComponentDialog", "SetItemHRID", "SetRevision",
                   "SetReservationResult", "SetSourceVaultGUID", "DoFileSave", "SaveToFile(", "ActionDialogPolicy",
                   "File.Delete", "File.Move", "overwrite: true"):
        assert banned not in action, banned


def test_cmplib_create_core_never_overwrites() -> None:
    core = CORE_FILE.read_text(encoding="utf-8")
    assert "File.Move(temp, target, overwrite: false)" in core and "overwrite: true" not in core
    assert core.count("File.Delete(") == 1 and "File.Delete(temp)" in core
    assert "ToLowerInvariant()" in core
    # Altium-free: no SDK namespace import or SDK call (the reply's authority string may name the route)
    assert not re.search(r"^using\s+ComponentLib", core, re.M) and "GlobalVars" not in core and "IComponentSet " not in core


def test_cmplib_create_codes_declared() -> None:
    from etch_for_altium import etch_errors

    source = ACTION_FILE.read_text(encoding="utf-8") + CORE_FILE.read_text(encoding="utf-8")
    reference = (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")
    for code in CODES:
        assert f'"{code}"' in source, code
        assert etch_errors.resolve(code) is not None, code
        assert code == "OUTPUT_EXISTS" or code in reference, code


def test_cmplib_create_save_outcomes_split() -> None:
    """CMPLIB-SAVE1: the native save returning false and returning true without a file are two codes; the temp name is
    plain (no extra dots) and named in the no-file message so a misplaced file can be searched for."""
    core = CORE_FILE.read_text(encoding="utf-8")
    assert re.search(r'if \(!saved\)\s*throw new ApiException\(422, "LIBRARY_CMPLIB_SAVE_FAILED"', core)
    assert re.search(r'if \(!File\.Exists\(temp\)\)\s*throw new ApiException\(422, "LIBRARY_CMPLIB_SAVE_NO_FILE"[^;]*temp', core)
    assert ".etch-tmp-" not in core and '"etchtmp"' in core


def test_cmplib_create_document_route_names_saves_and_closes() -> None:
    """CMPLIB-SAVE2 (route b, main 05:25): SaveToFile on a detached set returned false on par3, so the file is written
    through a component-library document created with an explicit file name, saved under that same name (no Save As),
    and closed afterwards, also on failure."""
    action = ACTION_FILE.read_text(encoding="utf-8")
    core = CORE_FILE.read_text(encoding="utf-8")
    for member in ("document.GetComponentSet()", "document.SetComponentSet(set)",
                   'opened.DoSafeChangeFileNameAndSave(temp, "")', "IClientHelper.CloseDocument(client, document)",
                   "IClientHelper.GetDocumentByPath(client, temp)"):
        assert member in action, member
    assert re.search(r"finally\s*\{\s*CloseCreated\(client, opened, temp, stage\);", action)
    assert '"library.cmplib.create.apply" => CmpLibCreateActions.Create(client, parameters)' in (ACTION_FILE.parent / "ManagedActions.cs").read_text(encoding="utf-8")
    assert "SaveToFile" not in core and "cmplib_client_document" in core


def test_cmplib_create_save_failed_names_the_native_stage() -> None:
    """CMPLIB-SAVE4 (main 05:54): route (b) raised an access violation in UnifiedComponent.DLL on par3 with no clue
    which native step failed. Every native step of the save path enters a named stage; LIBRARY_CMPLIB_SAVE_FAILED
    carries it in details.stage and in the message."""
    action = ACTION_FILE.read_text(encoding="utf-8")
    core = CORE_FILE.read_text(encoding="utf-8")
    stages = ("register document", "find library document", "get component set", "create component set",
              "add components", "set component set", "save", "close")
    for stage in stages:
        assert f'stage.Enter("{stage}")' in action, stage
    assert action.index('stage.Enter("save")') < action.index('opened.DoSafeChangeFileNameAndSave(temp, "")')
    assert "internal sealed class CmpLibSaveStage" in core
    assert re.search(r'"LIBRARY_CMPLIB_SAVE_FAILED",[^;]*stage\.Name[^;]*new \{ stage = stage\.Name, set_source = stage\.SetSource \}', core)


def test_cmplib_create_registers_the_document_with_the_client() -> None:
    """CMPLIB-SAVE5 route (A), main 06:16: DoSafeChangeFileNameAndSave on a manager-made, unregistered document raised
    an access violation in UnifiedComponent.DLL (CMPLIB-SAVE4). The client creates the CmpLib document first (server
    UnifiedComponent, kind CmpLib, so it has an editor); the library view of that same document is filled and saved
    through the registered server document. details.set_source records whether the document supplied the set."""
    action = ACTION_FILE.read_text(encoding="utf-8")
    assert 'client.StartServer("UnifiedComponent")' in action
    assert 'IClientHelper.OpenNewDocument(client, "CmpLib", Path.GetFileName(temp), temp, false)' in action
    assert "manager.GetComponentLibraryByFileName(" in action
    assert "manager.CreateComponentLibrary(" not in action
    assert action.index('stage.Enter("register document")') < action.index("IClientHelper.OpenNewDocument(")
    assert action.index("IClientHelper.OpenNewDocument(") < action.index("manager.GetComponentLibraryByFileName(")
    assert 'stage.SetSource = attach ? "created" : "document"' in action


def test_cmplib_create_derived_errors_complete() -> None:
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))
    errors = params["actions"]["library.cmplib.create.apply"]["errors"]
    for code, status in (("OUTPUT_EXISTS", 409), ("LIBRARY_CMPLIB_SAVE_FAILED", 422), ("LIBRARY_CMPLIB_SAVE_NO_FILE", 422),
                         ("LIBRARY_CMPLIB_LOAD_FAILED", 422), ("LIBRARY_CMPLIB_READBACK_MISMATCH", 500)):
        assert errors.get(code) == status, (code, errors.get(code))
