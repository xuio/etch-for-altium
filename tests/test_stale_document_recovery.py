"""A document whose file was deleted on disk (STALE_OPEN_DOCUMENTS) refuses every job, but the recovery jobs still
run: the ping, the workspace census and closing documents; a path-less close sweep also closes the stale ones."""
from __future__ import annotations

import json
import subprocess

import pytest

from providerdata_cli import ensure_cli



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


def _close(stale: bool, modified: bool, force: bool) -> str:
    run = subprocess.run(["dotnet", str(ensure_cli()), "review-rules", "--stale", str(stale).lower(), "--modified",
                          str(modified).lower(), "--force", str(force).lower()], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)["close"]


def test_close_never_drops_unsaved_edits_of_a_document_whose_file_is_gone():
    assert _close(stale=True, modified=False, force=False) == "close"
    assert _close(stale=True, modified=True, force=True) == "skip-stale-modified"
    assert _close(stale=True, modified=True, force=False) == "skip-stale-modified"
    assert _close(stale=False, modified=True, force=False) == "skip-modified"
    assert _close(stale=False, modified=True, force=True) == "close"
