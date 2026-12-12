"""A post-job check failure must not hide what a writing action did.

The document lifecycle reconciliation and the native Messages check run after the action has returned. Before this
fix a failure there replaced the action's result: the job said "failed" while the file on disk was changed, and the
receipt, journal and verification the action returned were lost. Now the job stays failed (never success), and its
error carries action_outcome = committed_unverified, the preserved action result (or its spilled file), the evidence
paths the result names, the declared target files with their SHA-256 and change, and the rollback decision (never
automatic: rollback happens only inside an action, before it returns). Read-only actions keep the plain error.
"""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SHA = "sha256:" + "c" * 64
T0, T1 = "2026-12-07T15:46:00Z", "2026-12-07T15:47:20Z"
LIFECYCLE = {"receipt_path": "C:\\work\\lifecycle\\job.json", "findings": [{"code": "BLOCKING_MODAL_INCIDENT_DURING_JOB", "count": 1}]}
RESULT = {
    "board_path": "C:\\work\\b.PcbDoc",
    "receipt_path": "C:\\work\\out\\receipt.json",
    "journal_path": "C:\\work\\out\\journal.json",
    "verification": {"rules": 35, "verification_report_path": "C:\\work\\out\\verify.json"},
    "output_path": "C:\\work\\out\\other.json",
}


def run(tmp_path: Path, **values) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "post-job-outcome", "--input", str(path)], text=True))


def lost_result_case(tmp_path: Path, **overrides) -> dict:
    values = {
        "action": "project.constraint_manager.migrate", "mutating": True, "action_returned": True,
        "check_details": LIFECYCLE, "action_result": RESULT,
        "starts": [{"path": "C:\\work\\b.PcbDoc", "existed": True, "length": 10, "last_write_utc": T0},
                   {"path": "C:\\work\\b.PrjPcb", "existed": True, "length": 5, "last_write_utc": T0}],
        "nows": [{"path": "C:\\work\\b.PcbDoc", "exists": True, "length": 12, "last_write_utc": T1, "sha256": SHA},
                 {"path": "C:\\work\\b.PrjPcb", "exists": True, "length": 5, "last_write_utc": T0, "sha256": SHA}],
    }
    values.update(overrides)
    return run(tmp_path, **values)


def test_action_succeeded_then_lifecycle_failed_keeps_result_and_receipt(tmp_path: Path) -> None:
    out = lost_result_case(tmp_path)
    assert out["applies"] is True
    details = out["details"]
    # The check's own details stay as they were (lifecycle receipt and findings).
    assert details["receipt_path"] == LIFECYCLE["receipt_path"] and details["findings"] == LIFECYCLE["findings"]
    assert details["action_outcome"] == "committed_unverified" and details["action_ran"] is True
    assert details["result_preserved"] is True and details["result_spilled"] is False
    assert details["action_result"] == RESULT
    assert [item["field"] for item in details["evidence_paths"]] == ["journal_path", "receipt_path", "verification.verification_report_path"]
    files = {item["path"]: item for item in details["declared_files"]}
    assert files["C:\\work\\b.PcbDoc"] == {"path": "C:\\work\\b.PcbDoc", "change": "changed", "sha256": SHA}
    assert files["C:\\work\\b.PrjPcb"]["change"] == "unchanged"


def test_rollback_is_reported_never_automatic(tmp_path: Path) -> None:
    rollback = lost_result_case(tmp_path)["details"]["rollback"]
    assert rollback["automatic"] is False and rollback["journal_available"] is True
    assert [item["path"] for item in rollback["journals"]] == [RESULT["journal_path"]]
    no_journal = lost_result_case(tmp_path, action_result={"saved": True})["details"]["rollback"]
    assert no_journal["automatic"] is False and no_journal["journal_available"] is False and no_journal["journals"] == []
    assert "version control" in no_journal["next_step"]


def test_spilled_result_reference_is_kept(tmp_path: Path) -> None:
    spill = {"artifact": {"path": "C:\\work\\_results\\job-x\\result.json", "bytes": 1, "sha256": "d" * 64}, "result_spilled": True}
    details = lost_result_case(tmp_path, action_result=spill, result_spilled=True)["details"]
    assert details["result_spilled"] is True and details["action_result"] == spill


def test_created_deleted_and_missing_files(tmp_path: Path) -> None:
    details = lost_result_case(tmp_path,
        starts=[{"path": "C:\\w\\new.PcbDoc", "existed": False}, {"path": "C:\\w\\gone.PcbDoc", "existed": True, "length": 1, "last_write_utc": T0}],
        nows=[{"path": "C:\\w\\new.PcbDoc", "exists": True, "length": 3, "last_write_utc": T1, "sha256": SHA}])["details"]
    files = {item["path"]: item for item in details["declared_files"]}
    assert files["C:\\w\\new.PcbDoc"]["change"] == "created"
    assert files["C:\\w\\gone.PcbDoc"] == {"path": "C:\\w\\gone.PcbDoc", "change": "deleted", "sha256": None}


@pytest.mark.parametrize(("mutating", "returned", "applies"), [
    (True, True, True),
    (None, True, True),     # unknown capability: treated as writing (fail-closed)
    (False, True, False),   # read-only: today's plain error
    (True, False, False),   # the action itself failed: its own error, nothing committed by a returned call
])
def test_applies_only_after_a_writing_action_returned(tmp_path: Path, mutating, returned, applies) -> None:
    out = lost_result_case(tmp_path, mutating=mutating, action_returned=returned)
    assert out["applies"] is applies
    assert (out["details"] is not None) is applies


def body(source: str, signature: str) -> str:
    start = source.index(signature)
    depth = 0
    for index in range(source.index("{", start), len(source)):
        depth += {"{": 1, "}": -1}.get(source[index], 0)
        if depth == 0:
            return source[start:index + 1]
    raise AssertionError(signature)


def test_dispatcher_keeps_the_result_after_a_post_job_failure() -> None:
    source = (PLUGIN / "MainThreadDispatcher.cs").read_text(encoding="utf-8")
    # The flag is set only after the action's own call returned, never in the catch of an action error.
    assert source.index("nativeResult = result;") < source.index("actionReturned = true;") < source.index("catch (Exception ex)\n            {\n                outcome = \"failed\";")
    # The declared files are stat'ed (no hashing) when a writing job starts, after its lease.
    assert source.index("DocumentLease.Acquire(job, capability.Mutating);") < source.index("filesAtStart = PostJobEvidence.Snapshot(job.Params, job.Action);")
    # The success path is unchanged; the preserved result goes only to a failed post-job outcome of a writing action.
    # (HELDREPLY1: the success result additionally carries the preflight held_release walk.)
    assert 'var result = finalOutcome == "succeeded" ? WithPreflightHeldRelease(job, nativeResult) : null;' in source
    assert 'var preserved = finalOutcome != "succeeded" && Etch.ProviderData.PostJobOutcomeCore.Applies(capability?.Mutating, actionReturned) ? nativeResult : null;' in source
    # The Messages error no longer claims a preserved result it dropped.
    assert "result_preserved = true" not in source
    complete = body(source, "private void Complete(")
    # Preservation happens before the terminal journal and state: an immediate replay sees the full error.
    assert complete.index("PostJobEvidence.Details(") < complete.index("JobJournal.Persist(job, outcome);") < complete.index("job.Status = outcome;")
    # The job is never turned into success, and a failure to build the details still marks the outcome.
    assert 'outcome = "succeeded"' not in complete
    assert "PostJobEvidence.Minimal(postJobError" in complete


def test_lifecycle_error_still_fails_the_job() -> None:
    source = (PLUGIN / "MainThreadDispatcher.cs").read_text(encoding="utf-8")
    finish = source[source.index("lifecycle?.Finish(nativeResult, outcome);"):source.index('job.TimingsMs["lifecycle_finish"]')]
    assert 'outcome = "failed";' in finish
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert '"DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED"' in lifecycle


JOURNAL = {"schema": "org.etch.annotation-swap-transaction-journal", "resources": [
    {"path": "C:\\work\\b.PcbDoc", "existed": True, "backup": "C:\\work\\.etch\\bk\\b.PcbDoc", "sha256": "sha256:" + "a" * 64},
    {"path": "C:\\work\\sheet.SchDoc", "existed": True, "backup": "C:\\work\\.etch\\bk\\sheet.SchDoc", "sha256": "sha256:" + "a" * 64},
    {"path": "C:\\work\\same.SchDoc", "existed": True, "backup": "C:\\work\\.etch\\bk\\same.SchDoc", "sha256": SHA},
    {"path": "C:\\work\\new.SchDoc", "existed": False, "backup": None, "sha256": None}]}
JOURNAL_NOWS = [{"path": "C:\\work\\sheet.SchDoc", "exists": True, "length": 9, "last_write_utc": T1, "sha256": SHA},
                {"path": "C:\\work\\same.SchDoc", "exists": True, "length": 9, "last_write_utc": T0, "sha256": SHA},
                {"path": "C:\\work\\new.SchDoc", "exists": True, "length": 9, "last_write_utc": T1, "sha256": SHA}]


def test_journal_backed_files_are_declared(tmp_path: Path) -> None:
    # PS-RECEIPT-UNDECLARED: every file the journal backs up is listed, not only the param-declared ones.
    base = lost_result_case(tmp_path)
    nows = base["details"]["declared_files"]
    out = lost_result_case(tmp_path, journal=JOURNAL,
        nows=[{"path": "C:\\work\\b.PcbDoc", "exists": True, "length": 12, "last_write_utc": T1, "sha256": SHA},
              {"path": "C:\\work\\b.PrjPcb", "exists": True, "length": 5, "last_write_utc": T0, "sha256": SHA}] + JOURNAL_NOWS)
    files = {item["path"]: item for item in out["details"]["declared_files"]}
    assert len(out["details"]["declared_files"]) == len(files) == 5
    # A param-declared file the journal also backs up stays a single, unchanged declared entry.
    assert files["C:\\work\\b.PcbDoc"] == {"path": "C:\\work\\b.PcbDoc", "change": "changed", "sha256": SHA} == {i["path"]: i for i in nows}["C:\\work\\b.PcbDoc"]
    assert files["C:\\work\\sheet.SchDoc"] == {"path": "C:\\work\\sheet.SchDoc", "change": "changed", "sha256": SHA, "source": "journal"}
    assert files["C:\\work\\same.SchDoc"]["change"] == "unchanged" and files["C:\\work\\same.SchDoc"]["source"] == "journal"
    assert files["C:\\work\\new.SchDoc"]["change"] == "created"


def test_journal_file_without_current_state_is_reported(tmp_path: Path) -> None:
    out = lost_result_case(tmp_path, journal={"resources": [{"path": "C:\\work\\gone.SchDoc", "existed": True, "sha256": SHA}]})
    files = {item["path"]: item for item in out["details"]["declared_files"]}
    assert files["C:\\work\\gone.SchDoc"] == {"path": "C:\\work\\gone.SchDoc", "change": "deleted", "sha256": None, "source": "journal"}


def test_next_step_names_the_journal_restore_not_a_missing_action(tmp_path: Path) -> None:
    # No journal-rollback action exists: the text must name the real step (restore the journal's backups).
    step = lost_result_case(tmp_path)["details"]["rollback"]["next_step"]
    assert "own rollback" not in step
    assert "resources" in step and "backup" in step and "version control" in step
