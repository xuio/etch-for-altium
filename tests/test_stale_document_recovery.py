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
    assert "findings,\n            notices,\n            held_release_completed" in lifecycle   # DIRTYFIX6: + held_release fields
    close = (PLUGIN / "WorkspaceActions.cs").read_text()
    close = close[close.index("internal static object CloseDocuments("):]
    assert "var stale = sweepDefault ? StaleDocumentPaths(client) : [];" in close
    assert close.index("StaleDocumentPaths(client)") < close.index("foreach (var path in requested.OrderBy(")


def _close(modified: bool, stale: bool, force: bool) -> str:
    run = subprocess.run(["dotnet", str(ensure_cli()), "close-decision", "--modified", str(modified).lower(),
                          "--stale", str(stale).lower(), "--force", str(force).lower()], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)["decision"]


def test_a_stale_document_with_unsaved_edits_survives_force_modified():
    # Its file is gone: the open copy is the only copy, so even force_modified never discards it.
    assert _close(modified=True, stale=True, force=True) == "skip-stale-modified"
    assert _close(modified=True, stale=True, force=False) == "skip-stale-modified"
    # A stale document without edits is closed (that is the recovery); live files keep the old rule.
    assert _close(modified=False, stale=True, force=False) == "close"
    assert _close(modified=False, stale=True, force=True) == "close"
    # SCH-RENDER-DIRTY: a forced modified close discards (flag cleared first), never a plain CloseDocument that prompts.
    assert _close(modified=True, stale=False, force=True) == "discard"
    assert _close(modified=True, stale=False, force=False) == "skip-modified"
    assert _close(modified=False, stale=False, force=False) == "close"


def test_close_documents_applies_the_close_decision_and_reports_stale_modified_skips():
    close = (PLUGIN / "WorkspaceActions.cs").read_text()
    close = close[close.index("internal static object CloseDocuments("):]
    loop = close[close.index("foreach (var path in requested.OrderBy("):]
    assert loop.index("LifecycleRecovery.CloseDecision(document.GetModified(), IsStale(path), forceModified)") < loop.index("ForegroundLease.CloseDocument(")
    assert "skipped_stale_modified = skippedStaleModified" in close
def _review_close(stale: bool, modified: bool, force: bool) -> str:
    run = subprocess.run(["dotnet", str(ensure_cli()), "review-rules", "--stale", str(stale).lower(), "--modified",
                          str(modified).lower(), "--force", str(force).lower()], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)["close"]


def test_close_never_drops_unsaved_edits_of_a_document_whose_file_is_gone():
    assert _review_close(stale=True, modified=False, force=False) == "close"
    assert _review_close(stale=True, modified=True, force=True) == "skip-stale-modified"
    assert _review_close(stale=True, modified=True, force=False) == "skip-stale-modified"
    assert _review_close(stale=False, modified=True, force=False) == "skip-modified"
    assert _review_close(stale=False, modified=True, force=True) == "discard"


def test_close_documents_discards_forced_modified_documents_without_a_save_prompt():
    # SCH-RENDER-DIRTY (BENCH1-CLOSE job 4f180268): IClientHelper.CloseDocument on a modified SchDoc raised Altium's save
    # prompt, which the worker's global monitor fails closed -> E_UNEXPECTED. "discard" clears the flag first.
    close = (PLUGIN / "WorkspaceActions.cs").read_text()
    close = close[close.index("internal static object CloseDocuments("):close.index("internal static object CloseProject(")]
    loop = close[close.index("foreach (var path in requested.OrderBy("):]
    assert 'if (decision == "discard")' in loop
    # DIRTYFIX4: the discard runs through ForceModifiedClose (shared with the closed-case rollback probe).
    assert loop.index('if (decision == "discard")') < loop.index("ForceModifiedClose(client, document, path)") < loop.index("ForegroundLease.CloseDocument(client, document)")
    src = (PLUGIN / "WorkspaceActions.cs").read_text()
    force = src[src.index("internal static ForceCloseFailure? ForceModifiedClose("):]
    force = force[:force.index("\n    internal static ", 1)]
    assert "ProjectScaffoldActions.CloseDiscarding(client, document)" in force
    assert "SaveDocument" not in force and "DoFileSave" not in force
    assert '"DOCUMENT_DISCARD_FAILED"' in loop
    assert "discarded_modified = discardedModified" in close
    assert "SaveDocument" not in close and "DoFileSave" not in close
