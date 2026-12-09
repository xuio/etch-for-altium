"""JOURNAL-NO-RESTART-ROLLBACK: a host restart during an apply must not leave a changed file behind silently.

A writing action records (path, backup, pre sha, post sha) in the running job's rollback ledger after each native
save. At host start, for a job that ends "interrupted", each file is restored from its backup ONLY while its current
hash still equals the recorded post-write hash; a file changed since, or without its backup, is left alone and
flagged needs-attention. The pure core runs through ProviderDataCli `restart-rollback`.
"""
from __future__ import annotations

import hashlib
import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def sha(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run(tmp_path: Path, records: list[dict]) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    request = tmp_path / "input.json"
    request.write_text(json.dumps({"ledger": str(tmp_path / "job.rollback.json"), "records": records}), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "restart-rollback", "--input", str(request)], text=True))


def write(tmp_path: Path, original: bytes, changed: bytes, backup_name: str = "p.PrjPcb.1.bak") -> tuple[Path, Path, dict]:
    target = tmp_path / "p.PrjPcb"
    backup = tmp_path / backup_name
    backup.write_bytes(original)
    target.write_bytes(changed)
    record = {"path": str(target), "backup": str(backup), "pre_sha256": sha(backup), "post_sha256": sha(target)}
    return target, backup, record


def test_restores_when_the_file_still_has_the_post_write_hash(tmp_path):
    target, _, record = write(tmp_path, b"[Design]\nold\n", b"[Design]\nold\nnew-doc\n")
    result = run(tmp_path, [record])
    assert result["status"] == "restored"
    assert target.read_bytes() == b"[Design]\nold\n"
    (entry,) = result["files"]
    assert entry["status"] == "restored" and entry["sha256_after"] == record["pre_sha256"]


def test_leaves_a_file_changed_by_someone_else_and_flags_it(tmp_path):
    target, _, record = write(tmp_path, b"old", b"etch-write")
    target.write_bytes(b"user-edit-after-restart")
    result = run(tmp_path, [record])
    assert result["status"] == "needs_attention"
    assert target.read_bytes() == b"user-edit-after-restart"
    (entry,) = result["files"]
    assert entry["status"] == "needs_attention" and entry["reason"] == "changed_since_write"


def test_missing_backup_is_flagged_and_the_file_left_alone(tmp_path):
    target, backup, record = write(tmp_path, b"old", b"etch-write")
    backup.unlink()
    result = run(tmp_path, [record])
    assert result["status"] == "needs_attention"
    assert target.read_bytes() == b"etch-write"
    assert result["files"][0]["reason"] == "backup_missing"


def test_backup_that_does_not_match_the_pre_hash_is_flagged(tmp_path):
    target, backup, record = write(tmp_path, b"old", b"etch-write")
    backup.write_bytes(b"tampered")
    result = run(tmp_path, [record])
    assert result["status"] == "needs_attention"
    assert target.read_bytes() == b"etch-write"
    assert result["files"][0]["reason"] == "backup_mismatch"


def test_two_writes_to_one_file_roll_back_newest_first(tmp_path):
    target, _, first = write(tmp_path, b"v0", b"v1", "p.PrjPcb.1.bak")
    second_backup = tmp_path / "p.PrjPcb.2.bak"
    second_backup.write_bytes(b"v1")
    target.write_bytes(b"v2")
    second = {"path": str(target), "backup": str(second_backup), "pre_sha256": sha(second_backup), "post_sha256": sha(target)}
    result = run(tmp_path, [first, second])
    assert result["status"] == "restored"
    assert target.read_bytes() == b"v0"
    assert [item["status"] for item in result["files"]] == ["restored", "restored"]


def test_no_ledger_entries_means_nothing_to_do(tmp_path):
    assert run(tmp_path, [])["status"] == "none"


def test_host_wiring_records_clears_and_restores():
    recovery = (PLUGIN / "JobRecovery.cs").read_text(encoding="utf-8")
    assert "RestartRollbackCore.Restore(" in recovery and "restart_rollback" in recovery
    assert "JOB_RESTART_ROLLBACK_NEEDS_ATTENTION" in recovery
    dispatcher = (PLUGIN / "MainThreadDispatcher.cs").read_text(encoding="utf-8")
    assert "JobJournal.AttachRollback(" in dispatcher and "JobJournal.ClearRollback(" in dispatcher
    assert "RestartRollbackCore.Record(" in (PLUGIN / "OutJobActions.cs").read_text(encoding="utf-8")
    assert "AttachRollback" in (PLUGIN.parent / "Etch.Worker/WorkerEntry.cs").read_text(encoding="utf-8")
