"""dblink.inspect: read-only DbLink inspection (gap LB1) is registered, read-only and its refusals are declared."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
ACTION = (SRC / "Etch.Plugin/DbLinkActions.cs").read_text(encoding="utf-8")
CODES = ("DBLINK_FILE_REQUIRED", "DBLINK_NOT_AVAILABLE", "DBLINK_CONNECTION_FAILED", "DBLINK_MUTATED_FILE",
         "DBLIB_SVN_REFUSED", "DBLIB_VAULT_REFUSED")


def test_dblink_inspect_registered_read_only() -> None:
    catalog = (SRC / "Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert re.search(r'new\("dblink\.inspect", "library", "available", false,', catalog)
    assert '"dblink.inspect" => DbLinkActions.Inspect(parameters)' in (SRC / "Etch.Plugin/ManagedActions.cs").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\DbLinkActions.cs"' in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium import etch_mcp_capabilities

    assert "'dblink.inspect': _d('read'" in Path(etch_mcp_capabilities.__file__).read_text(encoding="utf-8")
    params = json.loads((ROOT / "fixtures/action-schemas/params.json").read_text(encoding="utf-8"))
    assert params["dblink.inspect"]["path"].endswith(".DbLink")


def test_dblink_inspect_hashes_closes_and_never_writes() -> None:
    assert ACTION.count("DbLibActions.Hash(path)") >= 2 and '"DBLINK_MUTATED_FILE"' in ACTION
    assert "DbLibActions.CloseDocument(client, path)" in ACTION and "DbLibActions.Redact(connection)" in ACTION
    assert "RT_Workspace.IDatabaseLinkDocument" in ACTION
    for setter in ("SetConnectionString", "ClearDbCache", "InstallLibrary", "DoFileSave", "SetModified"):
        assert setter not in ACTION


def test_dblink_codes_declared() -> None:
    from etch_for_altium import etch_errors

    reference = (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")
    for code in CODES:
        assert f'"{code}"' in ACTION
        assert etch_errors.resolve(code) is not None, code
        assert code in reference, code
