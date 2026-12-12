"""DIRTYFIX6D (ruling 09:37 B, DIRTYFIXLIVE8/8B): before a job the held sheet is usually not loaded, so the pre-job
walk's direct check was blind and skipped its ledger entry; the job then loaded it modified and the end check refused.
Every entry whose on-disk sha256 still equals the entry's now has its sheet loaded the way the job would and its flag
read: modified -> force close -> project close -> reopen -> entry removed; not modified -> entry dropped; sha differs ->
never discarded, entry kept (refused only while the sheet is modified). The rollback job id now travels in the params
JSON the worker already gets (AttachJobId stays the fallback for an older host)."""
from __future__ import annotations

import json
import subprocess

from providerdata_cli import ensure_cli
from test_prior_document_focus import PLUGIN, WORKSPACE, _body

SHA = "95c23d3f" + "0" * 56
OTHER = "1" * 64
SHEET = "/w/p/S.SchDoc"


def _cli(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout.strip().splitlines()[-1])


def _step(*args: str) -> dict:
    return _cli("held-release-entry-step", "--entry-sha", SHA, *args)


def test_unloaded_held_sheet_with_a_matching_entry_is_probed_and_becomes_a_candidate():
    assert _step("--disk-sha", SHA, "--looked", "false", "--probe", "true") == {"probe": True, "step": "candidate"}
    assert _cli("held-release-candidates", "--entry", f"{SHEET}|true")["candidates"] == [SHEET]


def test_probe_says_not_modified_drops_the_entry_and_unreadable_keeps_it():
    assert _step("--disk-sha", SHA, "--looked", "false", "--probe", "false") == {"probe": True, "step": "drop"}
    assert _step("--disk-sha", SHA, "--looked", "false") == {"probe": True, "step": "keep"}
    assert _step("--disk-sha", SHA, "--looked", "true") == {"probe": False, "step": "candidate"}


def test_a_changed_or_unreadable_file_is_never_probed_or_discarded():
    assert _step("--disk-sha", OTHER, "--looked", "false", "--probe", "true") == {"probe": False, "step": "keep"}
    assert _step("--disk-sha", OTHER, "--looked", "true") == {"probe": False, "step": "refuse"}
    assert _step("--looked", "false", "--probe", "true") == {"probe": False, "step": "keep"}


def test_the_pre_job_walk_probes_every_entry_before_the_release():
    body = _body(WORKSPACE, "internal static (List<string> Completed, List<object> Results, List<string> Deferred) ConsumeHeldReleases(")
    probe = body.index("LifecycleRecovery.HeldReleaseNeedsProbe(item.Sha256, diskSha, looked) ? HeldSheetProbe(client, item.SheetPath) : looked")
    step = body.index("LifecycleRecovery.HeldReleaseEntryStep(item.Sha256, diskSha, modified)")
    candidates = body.index("LifecycleRecovery.HeldReleaseCandidates(modifiedList, entryStates)")
    force = body.index("ForceModifiedClose(client, sheet, path)")
    assert probe < step < candidates < force
    sweep = body[body.index("foreach (var stale in"):]
    assert "TryFileSha256(stale.SheetPath), stale.Sha256" in sweep   # changed file: entry kept
    helper = _body(WORKSPACE, "private static bool? HeldSheetProbe(IClient client, string path)")
    assert 'IClientHelper.GetDocumentByPath(client, path)' in helper and 'IClientHelper.OpenDocument(client, "SCH", path)' in helper
    assert "if (!modified && existing is null)" in helper and "Save" not in helper
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert "if (heldRelease.Completed.Count > 0 || heldRelease.Results.Count > 0)" in lifecycle


def test_the_job_id_travels_in_the_worker_params():
    out = _cli("held-release-job-id", "--params", '{"path":"x"}', "--job", "8927a84b")
    assert out["job_id"] == "8927a84b" and json.loads(out["params"]) == {"path": "x"}
    assert json.loads(out["sent"])["etch_held_release_job_id"] == "8927a84b"
    bare = _cli("held-release-job-id", "--params", '{"path":"x"}')
    assert bare["job_id"] is None and json.loads(bare["sent"]) == {"path": "x"}


def test_host_sends_the_job_id_and_the_worker_reads_it_before_parsing():
    dispatcher = (PLUGIN / "MainThreadDispatcher.cs").read_text(encoding="utf-8")
    assert "ReloadableWorkerHost.Execute(job.Action, SelfTestCanary.WithGrant(job.Action, job.Params, job.SelfTest), job.Id)" in dispatcher
    host = (PLUGIN / "ReloadableWorkerHost.cs").read_text(encoding="utf-8")
    assert "HeldReleaseLedger.WithJobId(parameters.GetRawText(), jobId ?? DocumentLifecycleSession.CurrentJobId)" in host
    assert 'worker.Invoke("AttachJobId", (object?)DocumentLifecycleSession.CurrentJobId)' in host   # fallback kept
    worker = (PLUGIN.parent / "Etch.Worker" / "WorkerEntry.cs").read_text(encoding="utf-8")
    split = worker.index("HeldReleaseLedger.SplitJobId(cleanJson)")
    assert split < worker.index("var parameters = Parse(jobJson);")
    assert "Etch.ProviderData.HeldReleaseLedger.CurrentJobId = () => jobId;" in worker
