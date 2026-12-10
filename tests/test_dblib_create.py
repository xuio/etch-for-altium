"""dblib.create.apply: new-file-only DbLib creation (gap LB1) is registered, guarded and read back via dblib.inspect."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
ACTION = (SRC / "Etch.Plugin/DbLibCreateActions.cs").read_text(encoding="utf-8")
CODES = ("DBLIB_CREATE_PARAMS", "DBLIB_CREATE_EXISTS", "DBLIB_CREATE_HASH_MISMATCH", "DBLIB_CREATE_FAILED",
         "DBLIB_CREATE_SAVE_REJECTED")


def test_dblib_create_registered_as_write() -> None:
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert re.search(r'new\("dblib\.create\.apply", "library", "available", true,', catalog)
    assert '"dblib.create.apply" => DbLibCreateActions.Create(parameters)' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\DbLibCreateActions.cs"' in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium import etch_mcp_capabilities

    assert etch_mcp_capabilities.ACTIONS["dblib.create.apply"]["effect"] == "write-design"


def test_dblib_create_guards_new_file_hash_and_rollback() -> None:
    guard = 'if (File.Exists(path))\n            throw new ApiException(409, "DBLIB_CREATE_EXISTS", path);'
    assert guard in ACTION and ACTION.index(guard) < ACTION.index("IClientHelper.OpenNewDocument(")
    assert ACTION.index('"DBLIB_CREATE_HASH_MISMATCH"') < ACTION.index("doc.SetConnectionString(")
    assert "File.Copy(backup, db, true)" in ACTION and "File.Delete(path)" in ACTION
    assert "DbLibActions.Inspect(" in ACTION
    assert '"connect_only" or "export_from_intlib"' in ACTION
    assert "RequireAllowedPath" in ACTION


def test_dblib_create_codes_declared() -> None:
    from etch_for_altium import etch_errors

    reference = (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")
    for code in CODES:
        assert f'"{code}"' in ACTION
        assert etch_errors.resolve(code) is not None, code
        assert code in reference, code
