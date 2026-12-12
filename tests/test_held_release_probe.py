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
from test_prior_document_focus import PLUGIN

def _cli(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout.strip().splitlines()[-1])


# DIRTYFIX6E (ruling 10:06) replaced the probe/drop rule: see test_held_release_unconditional.py.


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
