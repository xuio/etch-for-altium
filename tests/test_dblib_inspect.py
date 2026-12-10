"""dblib.inspect: read-only DbLib inspection (gap LB1) is registered, read-only and its refusals are declared."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
ACTION = (SRC / "Etch.Plugin/DbLibActions.cs").read_text(encoding="utf-8")
CODES = ("DBLIB_VAULT_REFUSED", "DBLIB_SVN_REFUSED", "DBLIB_FILE_REQUIRED", "DBLIB_NOT_AVAILABLE",
         "DBLIB_CONNECTION_FAILED", "DBLIB_MUTATED_FILE")


def test_dblib_inspect_registered_read_only() -> None:
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert re.search(r'new\("dblib\.inspect", "library", "available", false,', catalog)
    assert '"dblib.inspect" => DbLibActions.Inspect(parameters)' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\DbLibActions.cs"' in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def test_dblib_inspect_hashes_and_never_writes() -> None:
    assert ACTION.count("Hash(path)") >= 2 and '"DBLIB_MUTATED_FILE"' in ACTION
    for setter in ("SetConnectionString", "CreateTableInDatabase", "InstallLibrary", "ExportNewRecordFromIntLib"):
        assert setter not in ACTION
    assert "CloseDocument(client, path)" in ACTION


def test_dblib_codes_declared() -> None:
    from etch_for_altium import etch_errors

    reference = (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")
    for code in CODES:
        assert f'"{code}"' in ACTION
        assert etch_errors.resolve(code) is not None, code
        assert code in reference, code
