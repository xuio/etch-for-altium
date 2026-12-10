"""HARNESS-PRJ2: an open harness project (.PrjHar) is a first-class project for the job lifecycle and the workspace
inventory. Live HARNESS-PRJ1 (par5): workspace.close_project on a .PrjHar returned DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED
(OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED: .prjhar was not a declared lifecycle extension), and workspace.inspect with a
.PrjHar open returned 500 "The method or operation is not implemented" (Altium's Har.Core DocumentAdapterBase throws
NotImplementedException for DM_IsPrimaryImplementationDocument and DM_HarnessConnectorCount)."""

from __future__ import annotations

import json
import os
import re
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
WORK = "C:\\Etch\\instances\\par5\\work\\"


def _lifecycle(tmp_path: Path, params: dict, action: str) -> dict:
    source = tmp_path / "params.json"
    source.write_text(json.dumps(params))
    done = subprocess.run(["dotnet", str(ensure_cli()), "declared-path-guard", "--params", str(source),
                           "--root", WORK, "--action", action, "--walk", "lifecycle"],
                          check=True, capture_output=True, text=True, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    return json.loads(done.stdout)


def test_close_project_declares_a_harness_project(tmp_path):
    project = WORK + "hp\\Harness_Demo.PrjHar"
    assert _lifecycle(tmp_path, {"project_path": project}, "workspace.close_project") == {"paths": [project]}


def test_host_document_count_counts_a_harness_project():
    source = (PLUGIN / "DocumentLifecycle.cs").read_text()
    walk = source[source.index("private static int DeclaredDocumentCount"):]
    walk = walk[:walk.index("private static object WatchdogHealth")]
    assert '".prjpcb" or ".prjhar"' in walk


def test_inspect_degrades_the_fields_a_harness_document_does_not_implement():
    source = (PLUGIN / "WorkspaceActions.cs").read_text()
    inspect = source[source.index("internal static object Inspect()"):]
    inspect = inspect[:inspect.index("private sealed record CompileSourceGuard")]
    for member in ("DM_IsPrimaryImplementationDocument", "DM_HarnessConnectorCount"):
        assert f"NotImplementedField(document.{member})" in inspect
        assert f"document.{member}()" not in inspect
    assert re.search(r"catch \(NotImplementedException\)\s*\{\s*return null;", inspect)
