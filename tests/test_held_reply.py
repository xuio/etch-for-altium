"""HELDREPLY1 (DIRTYFIXLIVE11 Flag 1, DIRTYFIXLIVE10 Flag 5). (1) workspace.close_project's reply (success and
error.details) carried held_release null although its own job preflight had completed a held release: the preflight
walk now travels in the lifecycle session and close_project reports it merged with its own walk (same shape as a job
reply). (2) A hash-mismatch ledger entry was 'kept' in its own project but 'refused' (code null) when met by a job in
another project that was not refused: every entry that stays is now outcome 'kept' + a code + its project."""
from __future__ import annotations

import json
import subprocess

from providerdata_cli import ensure_cli
from test_prior_document_focus import PLUGIN, WORKSPACE, _body

CONSUME = "internal static HeldReleaseWalk ConsumeHeldReleases("
CLOSE = "internal static object CloseProject("


def _kept(reason: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), "held-entry-kept", "--reason", reason],
                         capture_output=True, text=True, check=True)
    return json.loads(run.stdout.strip().splitlines()[-1])


def test_hash_mismatch_is_kept_with_a_code_everywhere():
    assert _kept("hash-mismatch") == {"outcome": "kept", "code": "HELD_SHEET_HASH_MISMATCH"}
    assert _kept("hash-unreadable") == {"outcome": "kept", "code": "HELD_SHEET_HASH_MISMATCH"}


def test_failed_sha_matching_release_is_kept_with_the_held_code():
    for reason in ("still-modified", "force-close-failed", "other-modified", "error"):
        assert _kept(reason) == {"outcome": "kept", "code": "HELD_SHEET_RELEASE_REFUSED"}


def test_walk_never_reports_refused_and_names_the_project():
    body = _body(WORKSPACE, CONSUME)
    assert 'outcome = "refused"' not in body and "code = match == \"consume\" ? HeldCode : null" not in body
    assert body.count("LifecycleRecovery.HeldEntryKept(") == 2
    assert "project = item.Project" in body and "project = entry.Project" in body


def _merge(reply: dict, preflight: dict | None) -> dict:
    args = ["held-release-merge", "--reply", json.dumps(reply)]
    if preflight is not None:
        args += ["--preflight", json.dumps(preflight)]
    run = subprocess.run(["dotnet", str(ensure_cli()), *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout.strip().splitlines()[-1])


PRE = {"ledger_files": ["C:/w/p/.etch-held.json"], "completed": ["3964da8c"],
       "entries": [{"path": "C:/w/p/MCU.SchDoc", "outcome": "completed", "steps": ["member-load-flag-cleared:2"]}],
       "failed": []}


def test_close_project_success_reply_carries_the_preflight_walk_instead_of_null():
    closed = {"status": "closed", "held_release_completed": [], "held_release": None, "held_release_entries": []}
    out = _merge(closed, PRE)
    assert out["held_release"] == PRE                       # same shape as a job reply, never null
    assert out["held_release_completed"] == ["3964da8c"] and out["held_release_entries"] == PRE["entries"]
    assert out["status"] == "closed"


def test_close_project_error_details_merge_own_walk_after_preflight_without_duplicates():
    own = {"ledger_files": ["C:/w/p/.etch-held.json"], "completed": [], "failed": [],
           "entries": [{"path": "C:/w/p/PWR.SchDoc", "outcome": "kept", "code": "HELD_SHEET_HASH_MISMATCH"}]}
    details = {"project_path": "C:/w/p/p.PrjPcb", "modified": ["x"], "held_release": own, "held_release_entries": own["entries"]}
    out = _merge(details, PRE)
    assert out["held_release"]["ledger_files"] == ["C:/w/p/.etch-held.json"]
    assert [e["path"] for e in out["held_release"]["entries"]] == ["C:/w/p/MCU.SchDoc", "C:/w/p/PWR.SchDoc"]
    assert out["held_release_entries"] == out["held_release"]["entries"] and "held_release_completed" not in out
    assert _merge(details, None) == details                  # no preflight walk: unchanged


def test_host_applies_the_merge_to_close_project_result_and_error_details():
    host = (PLUGIN / "MainThreadDispatcher.cs").read_text(encoding="utf-8")
    assert "new ApiError(api.Code, api.Message, WithPreflightHeldRelease(job, api.Details), api.HttpStatus)" in host
    assert 'finalOutcome == "succeeded" ? WithPreflightHeldRelease(job, nativeResult) : null' in host
    helper = _body(host, "internal static object? WithPreflightHeldRelease(")
    assert 'job.Action != "workspace.close_project" || job.HeldRelease is null' in helper
    assert "LifecycleRecovery.MergeHeldReleaseReply(" in helper


def test_persisted_job_record_carries_the_same_held_release_as_the_direct_reply():
    recovery = (PLUGIN / "JobRecovery.cs").read_text(encoding="utf-8")
    persist = _body(recovery, "internal static void Persist(")
    assert "held_release = job.HeldRelease," in persist          # same source as PublicJob/CompactJob
    assert "error = job.Error," in persist                        # error.details stored as replied (incl. its held_release)
    stored = _body(recovery, "internal static object PublicJob(string id)")
    assert 'held_release = Optional("held_release")' in stored
