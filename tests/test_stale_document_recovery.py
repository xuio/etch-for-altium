"""A document whose file was deleted on disk (STALE_OPEN_DOCUMENTS) refuses every job, but the recovery jobs still
run: the ping, the workspace census and closing documents; a path-less close sweep also closes the stale ones."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _blocks(finding: str, action: str) -> bool:
    run = subprocess.run(["dotnet", str(ensure_cli()), "lifecycle-recovery", "--finding", finding, "--action", action],
                         capture_output=True, text=True, check=True)
    return json.loads(run.stdout)["blocks"]


@pytest.mark.parametrize("action", ["system.ping", "workspace.inspect", "workspace.close_document",
                                    "workspace.close_documents"])
def test_recovery_actions_run_with_stale_documents_open(action):
    assert not _blocks("STALE_OPEN_DOCUMENTS", action)
    # Other findings still refuse them (memory, budget, dialogs are not this recovery path).
    assert _blocks("MEMORY_BUDGET_EXCEEDED", action)


@pytest.mark.parametrize("action", ["pcb.inspect", "schematic.apply", "workspace.open_project", "design.show"])
def test_every_other_action_stays_refused(action):
    assert _blocks("STALE_OPEN_DOCUMENTS", action)


def test_preflight_reports_stale_documents_as_a_notice_for_recovery_and_the_sweep_closes_them():
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text()
    assert "(LifecycleRecovery.Blocks(LifecycleRecovery.StaleFinding, job.Action) ? findings : notices).Add(" in lifecycle
    assert "findings,\n            notices\n" in lifecycle
    close = (PLUGIN / "WorkspaceActions.cs").read_text()
    close = close[close.index("internal static object CloseDocuments("):]
    assert "var stale = sweepDefault ? StaleDocumentPaths(client) : [];" in close
    assert close.index("StaleDocumentPaths(client)") < close.index("foreach (var path in requested.OrderBy(")
