"""JOB-RB-VIEW1: `etch job <id>` shows the job's restart_rollback outcome {status, reason, restored_paths} (from the
host's job journal), /v1/recovery lists the same summary per job, and `etch recovery` prints GET /v1/recovery."""
import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_cli_ux as ux
from test_restart_rollback import CLI, PLUGIN, run, write


def summary(tmp_path: Path, restore: dict) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    request = tmp_path / "summary-input.json"
    request.write_text(json.dumps(restore), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "restart-rollback-summary", "--input", str(request)], text=True))


def test_restored_job_summary_lists_the_restored_paths(tmp_path):
    target, _, record = write(tmp_path, b"original", b"changed")
    assert summary(tmp_path, run(tmp_path, [record])) == {"status": "restored", "reason": None, "restored_paths": [str(target)]}


def test_needs_attention_summary_carries_the_first_file_reason(tmp_path):
    target, _, record = write(tmp_path, b"original", b"changed")
    target.write_bytes(b"someone else")
    assert summary(tmp_path, run(tmp_path, [record])) == {"status": "needs_attention", "reason": "changed_since_write", "restored_paths": []}


def test_save_unconfirmed_is_the_reason_of_an_unsealed_pending_save(tmp_path):
    restore = {"status": "needs_attention", "files": [{"path": "C:/p.PrjPcb", "status": "needs_attention", "reason": "save_unconfirmed"}]}
    assert summary(tmp_path, restore) == {"status": "needs_attention", "reason": "save_unconfirmed", "restored_paths": []}


def test_unreadable_ledger_summary_says_so(tmp_path):
    restore = {"status": "needs_attention", "files": [], "error": "bad json", "ledger": "C:/x.rollback-ledger"}
    assert summary(tmp_path, restore) == {"status": "needs_attention", "reason": "ledger_unreadable", "restored_paths": []}


def test_job_view_and_recovery_carry_the_summary():
    recovery = (PLUGIN / "JobRecovery.cs").read_text(encoding="utf-8")
    public_job = recovery[recovery.index("internal static object PublicJob("):]
    public_job = public_job[:public_job.index("\n    }\n")]
    assert "restart_rollback = " in public_job and "RestartRollbackCore.Summary(" in public_job
    startup = recovery[recovery.index("internal static void Initialize()"):recovery.index("internal static void AttachRollback(")]
    assert "RestartRollbackCore.Summary(" in startup


def test_etch_recovery_prints_the_host_recovery_reply(monkeypatch, capsys):
    reply = {"startup": {"interrupted": ["j1"], "restart_rollback": [{"job_id": "j1", "status": "restored", "reason": None,
                                                                     "restored_paths": ["C:/p.PrjPcb"]}],
                         "stale_document_locks": []}, "authority": "host job journals and document lease manifests"}

    class Bridge:
        def recovery(self):
            return reply

    monkeypatch.setattr(etch_cli, "_bridge", lambda args: Bridge())
    assert etch_cli.main(["recovery"]) == 0
    assert json.loads(capsys.readouterr().out) == reply


def test_etch_recovery_is_listed_with_an_example():
    assert "recovery" in ux.VISIBLE_COMMANDS and ux.EXAMPLES["recovery"]
