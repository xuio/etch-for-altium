"""library.cmplib.inspect: read-only CmpLib inspection (gap LB2) is registered, read-only and its refusals are declared."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
ACTION_FILE = SRC / "Etch.Plugin/CmpLibActions.cs"
CODES = ("LIBRARY_CMPLIB_FILE_REQUIRED", "LIBRARY_CMPLIB_VAULT_REFUSED", "LIBRARY_CMPLIB_NOT_AVAILABLE",
         "LIBRARY_CMPLIB_LOAD_FAILED", "LIBRARY_CMPLIB_HASH_MISMATCH", "LIBRARY_CMPLIB_MUTATED_FILE")


def _action() -> str:
    return ACTION_FILE.read_text(encoding="utf-8")


def test_cmplib_inspect_registered_read_only() -> None:
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert re.search(r'new\("library\.cmplib\.inspect", "library", "available", false,', catalog)
    assert '"library.cmplib.inspect" => CmpLibActions.Inspect(parameters)' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\CmpLibActions.cs"' in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def test_cmplib_inspect_hashes_and_never_writes() -> None:
    action = _action()
    assert action.count("Hash(path)") >= 2 and '"LIBRARY_CMPLIB_MUTATED_FILE"' in action
    assert "ToLowerInvariant()" in action and "if_hash" in action
    assert "LoadFromFile(path)" in action and "DestroyAbstractObject" in action
    # writes, vault and UI routes stay out of this read-only unit
    for banned in ("SaveToFile", "DoFileSave", "SetComponentSet", "GenerateItemNames", "GetItemNameGenerator",
                   "DownloadWithReplacementComponentLinks", "RunCreateComponentDialog", "ChangeComponentLibraryToVault",
                   "CreateComponentLibrary(", "SetVaultGUID", "SetRevisionGUID"):
        assert banned not in action, banned


def test_cmplib_codes_declared() -> None:
    from etch_for_altium import etch_errors

    action = _action()
    reference = (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")
    for code in CODES:
        assert f'"{code}"' in action, code
        assert etch_errors.resolve(code) is not None, code
        assert code in reference, code
