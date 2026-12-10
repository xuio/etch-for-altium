"""library.cmplib.create.apply (gap LB2): validates a request for a new local .CmpLib and refuses before any native save
with 422 LIBRARY_CMPLIB_SAVE_UNAVAILABLE (main 06:40, CMPLIB-CODEONLY: no save route without the Workspace connection);
the validated plan rides in the refusal's details. Registered as a canary-required write; never vault/GUID/item-name/
dialog members. The publish protocol (temp file, readback, atomic move without overwrite) and its stage diagnostics stay
in the Altium-free CmpLibCreateCore, whose cases run in test_plugin_core_cases."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
ACTION_FILE = SRC / "Etch.Plugin/CmpLibCreateActions.cs"
CORE_FILE = SRC / "Etch.Plugin/CmpLibCreateCore.cs"
CODES = ("LIBRARY_CMPLIB_FILE_REQUIRED", "LIBRARY_CMPLIB_VAULT_REFUSED",
         "LIBRARY_CMPLIB_LOAD_FAILED", "LIBRARY_CMPLIB_SAVE_FAILED", "LIBRARY_CMPLIB_SAVE_NO_FILE", "LIBRARY_CMPLIB_READBACK_MISMATCH",
         "LIBRARY_CMPLIB_SAVE_UNAVAILABLE", "OUTPUT_EXISTS")


def test_cmplib_create_registered_as_canary_write() -> None:
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    match = re.search(r'new\("library\.cmplib\.create\.apply", "library", "canary-required", true, "([^"]*)"\)', catalog)
    assert match and len(match.group(1)) <= 58
    assert '"library.cmplib.create.apply" => CmpLibCreateActions.Create(parameters)' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text(encoding="utf-8")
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


def test_cmplib_create_apply_refuses_before_any_native_save() -> None:
    """CMPLIB-CODEONLY (main 06:40): every SDK save route failed or reached the Workspace Connection window, so apply
    validates the request and then refuses with LIBRARY_CMPLIB_SAVE_UNAVAILABLE; no SDK, client, document or file call."""
    action = ACTION_FILE.read_text(encoding="utf-8")
    for member in ("RequireAllowedPath(raw)", 'JsonFields.Only(parameters, "library.cmplib.create.apply params"',
                   "CmpLibCreateCore.ParseComponents(parameters)", "CmpLibCreateCore.RequireIfAbsent(parameters)"):
        assert member in action, member
    code = "\n".join(line for line in action.splitlines() if not line.lstrip().startswith("//"))  # the doc comment names the failed routes
    refusal = action.index('throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_UNAVAILABLE", CmpLibCreateCore.SaveUnavailableReason,')
    assert action.index("RequireAllowedPath(raw)") < refusal
    assert "CmpLibCreateCore.SavePlan(outDir, name, requested)" in action[refusal:]
    for banned in ("using ComponentLib", "using DXP", "GlobalVars", "IClient", "IServerDocument", "StartServer", "OpenNewDocument",
                   "CreateComponentLibrary", "CreateComponentSet", "SaveToFile", "DoSafeChangeFileNameAndSave", "DoFileSave",
                   "LoadFromFile", "Publish(", "File.", "Directory.", "ActionDialogPolicy", "SetVaultGUID", "SetFolderGUID",
                   "GenerateItemNames", "RunCreateComponentDialog"):
        assert banned not in code, banned
    core = CORE_FILE.read_text(encoding="utf-8")
    plan = core[core.index("internal static object SavePlan("):]
    plan = plan[:plan.index("\n    }\n")]
    assert "File.Exists(target)" in plan and "Directory.Exists(outDir)" in plan
    for write in ("File.Write", "File.Move", "File.Delete", "File.Create", "CreateDirectory", "Save"):
        assert write not in plan.replace("SavePlan", ""), write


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


def test_cmplib_create_save_failed_names_the_native_stage() -> None:
    """CMPLIB-SAVE4 (main 05:54): route (b) raised an access violation in UnifiedComponent.DLL on par3 with no clue
    which native step failed. The save callback enters a named stage before each native step; LIBRARY_CMPLIB_SAVE_FAILED
    carries it (and details.set_source, CMPLIB-SAVE5) in details and in the message. CMPLIB-CODEONLY keeps this core
    diagnostic for a future save route; apply itself refuses before any save."""
    core = CORE_FILE.read_text(encoding="utf-8")
    assert "internal sealed class CmpLibSaveStage" in core
    assert re.search(r'"LIBRARY_CMPLIB_SAVE_FAILED",[^;]*stage\.Name[^;]*new \{ stage = stage\.Name, set_source = stage\.SetSource \}', core)


def test_cmplib_create_derived_errors_complete() -> None:
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))
    errors = params["actions"]["library.cmplib.create.apply"]["errors"]
    assert errors.get("LIBRARY_CMPLIB_SAVE_UNAVAILABLE") == 422, errors
    for code in ("OUTPUT_EXISTS", "LIBRARY_CMPLIB_SAVE_FAILED", "LIBRARY_CMPLIB_SAVE_NO_FILE", "LIBRARY_CMPLIB_LOAD_FAILED",
                 "LIBRARY_CMPLIB_READBACK_MISMATCH", "LIBRARY_CMPLIB_NOT_AVAILABLE"):
        assert code not in errors, (code, errors[code])
