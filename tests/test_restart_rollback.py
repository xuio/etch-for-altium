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


# JRNROLL2: every action that takes a byte backup before a save tracks it (pending), and each save seals it.

def track(tmp_path: Path, steps: list[dict]) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    request = tmp_path / "track.json"
    request.write_text(json.dumps({"ledger": str(tmp_path / "job.rollback.json"), "steps": steps}), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "restart-rollback-track", "--input", str(request)], text=True))


def test_tracked_then_saved_file_is_restored(tmp_path):
    target = tmp_path / "b.PcbDoc"
    target.write_bytes(b"before")
    backup = tmp_path / "b.PcbDoc.1.bak"
    result = track(tmp_path, [{"op": "track", "path": str(target), "backup": str(backup)},
                              {"op": "write", "path": str(target), "text": "after"}, {"op": "seal"}])
    assert result["status"] == "restored", result
    assert target.read_bytes() == b"before"
    assert len(result["files"]) == 1          # the pending record of the same backup is superseded


def test_two_saves_after_one_backup_restore_to_the_backup(tmp_path):
    target = tmp_path / "b.SchDoc"
    target.write_bytes(b"v0")
    backup = tmp_path / "b.SchDoc.1.bak"
    result = track(tmp_path, [{"op": "track", "path": str(target), "backup": str(backup)},
                              {"op": "write", "path": str(target), "text": "v1"}, {"op": "seal"},
                              {"op": "write", "path": str(target), "text": "v2"}, {"op": "seal"}])
    assert result["status"] == "restored", result
    assert target.read_bytes() == b"v0"


def test_tracked_but_not_saved_unchanged_is_nothing_to_do(tmp_path):
    target = tmp_path / "b.PrjPcb"
    target.write_bytes(b"same")
    result = track(tmp_path, [{"op": "track", "path": str(target), "backup": str(tmp_path / "b.PrjPcb.1.bak")}])
    assert result["status"] == "none", result
    assert result["files"][0]["status"] == "unchanged"


def test_tracked_change_without_a_sealed_save_is_flagged_not_restored(tmp_path):
    target = tmp_path / "b.PrjPcb"
    target.write_bytes(b"same")
    result = track(tmp_path, [{"op": "track", "path": str(target), "backup": str(tmp_path / "b.PrjPcb.1.bak")},
                              {"op": "write", "path": str(target), "text": "changed, never sealed"}])
    assert result["status"] == "needs_attention", result
    assert result["files"][0]["reason"] == "save_unconfirmed"
    assert target.read_text() == "changed, never sealed"


def test_sealed_file_changed_by_someone_else_after_the_save_is_flagged(tmp_path):
    target = tmp_path / "b.PcbLib"
    target.write_bytes(b"v0")
    result = track(tmp_path, [{"op": "track", "path": str(target), "backup": str(tmp_path / "b.PcbLib.1.bak")},
                              {"op": "write", "path": str(target), "text": "ours"}, {"op": "seal"}])
    assert result["status"] == "restored"
    # Same sequence, but a foreign edit lands after the job's last seal: never overwritten.
    other = tmp_path / "c.PcbLib"
    other.write_bytes(b"v0")
    sub = tmp_path / "second"
    sub.mkdir()
    result = track(sub, [{"op": "track", "path": str(other), "backup": str(sub / "c.PcbLib.1.bak")},
                         {"op": "write", "path": str(other), "text": "ours"}, {"op": "seal"},
                         {"op": "write", "path": str(other), "text": "theirs"}])
    assert result["status"] == "needs_attention", result
    assert result["files"][0]["reason"] == "changed_since_write"
    assert other.read_text() == "theirs"


# Every byte-backup site in the plugin (file, backup copy expression). LibraryModelPreview's preview copy,
# ProjectConvergence's tree clone and WorkspaceState's candidate-saved copy are not backups and are excluded.
BACKUP_SITES = [
    ("ActiveBomActions.cs", "bomPath, backup"), ("BomActions.cs", "path, target"), ("AnnotateTransaction.cs", "path, backup"),
    ("AnnotationSwapActions.cs", "path, backup"), ("ChangeSetActions.cs", "resource.path, backup"),
    ("DraftsmanStateActions.cs", "input.Path, backup"), ("HarnessWiringActions.cs", "path, backup"),
    ("ConnectivityActions.cs", "path, backup"), ("DesignPcbStateActions.cs", "input.Path, backup"),
    ("LibraryReleaseActions.cs", "entry.Target, backup"), ("LibraryTransferActions.cs", "path, backup"),
    ("LibraryMutationActions.cs", "path, backup"), ("LibraryMutationActions.cs", "request.Path, backup"),
    ("DraftsmanDrawingActions.cs", "input.Path, backup"), ("DraftsmanDrawingActions.cs", "input.ProjectPath!, projectBackup"),
    ("McadActions.cs", "path, backup"),
    ("LibraryUpdateActions.cs", "path, backup"), ("MultiBoardAssemblyActions.cs", "path, target"),
    ("PcbAdvancedActions.cs", "path, backup"), ("OutJobOutputsActions.cs", "projectPath, projectBackup"),
    ("OutJobOutputsActions.cs", "path, outjobBackup"), ("PcbConstructionActions.cs", "path, backup"),
    ("PcbEcoStateActions.cs", "path, backup"), ("PcbGridActions.cs", "path, result"), ("PcbExchangeActions.cs", "path, backup"),
    ("PcbRuleActions.cs", "path, backup"), ("LibraryStateActions.cs", "path, backup"), ("PcbTopologyActions.cs", "path, backup"),
    ("MultiBoardActions.cs", "path, backup"), ("MultiBoardSystemActions.cs", "state.MbsPath, backup"),
    ("ProjectOptionsActions.cs", "projectPath, backup"), ("LibraryModelActions.cs", "path, backup"),
    ("LibraryModelActions.cs", "boardPath, backup"), ("LibrarySchemaActions.cs", "path, backup"),
    ("OutJobActions.cs", "projectPath, backup"), ("OutJobActions.cs", "path, backup"),
    ("LogicalConnectivityActions.cs", "path, backup"), ("RoomActions.cs", "path, backup"),
    ("SchLibMutationActions.cs", "request.Path, backup"), ("MultiBoardProjectActions.cs", "mbsPath, backup"),
    ("PcbActions.cs", "path, backup"), ("SchematicActions.cs", "request.Path, backup"),
    ("SchematicDocumentActions.cs", "path, backup"), ("SchematicDocumentActions.cs", "sheet, backups[sheet]"),
    ("SchematicDocumentActions.cs", "row.Sheet, backups[row.Sheet]"), ("OutJobStateActions.cs", "input.Path, backup"),
    ("PcbEcoActions.cs", "path, backup"), ("PcbDrillActions.cs", "path, backup"), ("WorkspaceActions.cs", "path, backup"),
    ("PcbStackupActions.cs", "path, backup"), ("ProjectConvergenceActions.cs", "path, backup"),
    ("ProjectParameterActions.cs", "path, result"), ("SwapOptimizerActions.cs", "source, backup"),
    ("ReusableBlockActions.cs", "path, backup"), ("VariantActions.cs", "path, backup"),
    ("SchematicPinSwapGroupActions.cs", "path, backup"), ("SchematicComponentLinkActions.cs", "path, backup"),
    ("SheetDrawingBookActions.cs", "statePath, backup"), ("SnippetActions.cs", "path, backup"),
    ("SheetDrawingPlanActions.cs", "path, copy"), ("VariantStateActions.cs", "input.ProjectPath, backup"),
    ("WorkspaceStateActions.cs", "input.Path, backup"),
]


@pytest.mark.parametrize("name,args", BACKUP_SITES, ids=[f"{n}:{a}" for n, a in BACKUP_SITES])
def test_every_backup_copy_is_tracked(name, args):
    import re
    source = (PLUGIN / name).read_text(encoding="utf-8")
    copies = re.findall(r"File\.Copy\(" + re.escape(args) + r", (?:true|false)\);([^\n]*)", source)
    assert copies, f"{name}: no File.Copy({args}, ...) site"
    for tail in copies:
        assert f"RestartRollbackCore.Track({args});" in tail, f"{name}: File.Copy({args}) not tracked"


def test_saves_seal_and_the_worker_seals_at_action_end():
    import re
    untracked = []
    for path in sorted(PLUGIN.glob("*.cs")):
        for line in path.read_text(encoding="utf-8").splitlines():
            if re.match(r'^\s*(?:\{ )?[A-Za-z_][\w\.\(\)!?]*\.DoSafeFileSave\(""\);', line) and "SealSaved()" not in line:
                untracked.append(f"{path.name}: {line.strip()}")
    assert not untracked, untracked[:5]
    assert "RestartRollbackCore.SealSaved()" in (PLUGIN.parent / "Etch.Worker/WorkerEntry.cs").read_text(encoding="utf-8")


def test_sealed_file_already_back_at_the_backup_bytes_is_unchanged(tmp_path):
    target = tmp_path / "b.PcbDoc"
    target.write_bytes(b"v0")
    result = track(tmp_path, [{"op": "track", "path": str(target), "backup": str(tmp_path / "b.PcbDoc.1.bak")},
                              {"op": "write", "path": str(target), "text": "v1"}, {"op": "seal"},
                              {"op": "write", "path": str(target), "text": "v0"}])
    assert result["status"] == "none", result
    assert result["files"][0]["status"] == "unchanged"


# JRNROLL3: saves inside an if/expression seal at the call site through RestartRollbackCore.Sealed(<save>), not only at action end.

@pytest.mark.parametrize("saved,status", [(True, "restored"), (False, "needs_attention")])
def test_sealed_wrapper_seals_only_a_successful_save(tmp_path, saved, status):
    target = tmp_path / "b.PcbDoc"
    target.write_bytes(b"before")
    backup = tmp_path / "b.PcbDoc.1.bak"
    result = track(tmp_path, [{"op": "track", "path": str(target), "backup": str(backup)},
                              {"op": "write", "path": str(target), "text": "after"}, {"op": "sealed", "saved": saved}])
    assert result["status"] == status, result
    assert target.read_bytes() == (b"before" if saved else b"after")   # an unconfirmed save is flagged, never restored


# A code call DoSafeFileSave("") that is neither sealed on its own line nor wrapped in Sealed(...): file name -> reason.
UNSEALED_SAVE_ALLOWED: dict[str, str] = {}


def test_every_native_save_seals_at_its_call_site():
    import re
    call = re.compile(r'\.DoSafeFileSave\(""\)')
    wrapped = re.compile(r'RestartRollbackCore\.Sealed\([A-Za-z_][\w\.\(\)!?]*\.DoSafeFileSave\(""\)\)')
    unsealed = []
    for path in sorted(PLUGIN.rglob("*.cs")):
        for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            if line.lstrip().startswith("//") or not call.search(line):
                continue
            statement = re.match(r'^\s*(?:\{ )?[A-Za-z_][\w\.\(\)!?]*\.DoSafeFileSave\(""\);', line) and "RestartRollbackCore.SealSaved();" in line
            if statement or len(wrapped.findall(line)) == len(call.findall(line)):
                continue
            if path.name not in UNSEALED_SAVE_ALLOWED:
                unsealed.append(f"{path.name}:{number}: {line.strip()[:120]}")
    assert not unsealed, f"{len(unsealed)} unsealed: {unsealed[:6]}"
