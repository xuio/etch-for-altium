"""DIRTYFIX6E (ruling main 10:06, DIRTYFIXLIVE9): load-then-check is not a reliable signal for a held sheet (the
inspect's pre-job probe saw the sheet clean, dropped the entry silently, the next load showed it modified). A ledger
entry whose sha256 equals the disk is now released UNCONDITIONALLY (force close sheet -> project close -> reopen) and
removed only after that release succeeded; a failed release keeps it and refuses with the held code. Only an entry
whose sheet file no longer exists is dropped. A changed file keeps its entry and nothing is discarded. Every job reply
that read or changed the ledger carries held_release (ledger files + per-entry outcome); the rollback reply names the
ledger file it wrote and fails loudly when the write did not land."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli
from test_prior_document_focus import PLUGIN, WORKSPACE, _body

SHA = "95c23d3f" + "0" * 56
OTHER = "1" * 64
CONSUME = "internal static HeldReleaseWalk ConsumeHeldReleases("


def _cli(*args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), *args], capture_output=True, text=True, check=True)
    return json.loads(run.stdout.strip().splitlines()[-1])


def _step(*args: str) -> str:
    return _cli("held-release-entry-step", "--entry-sha", SHA, *args)["step"]


def test_sha_matching_entry_on_a_sheet_that_loads_clean_is_still_released():
    assert _step("--disk-sha", SHA, "--looked", "false") == "candidate"
    assert _step("--disk-sha", SHA, "--looked", "false", "--probe", "false") == "candidate"
    assert _step("--disk-sha", SHA, "--looked", "true") == "candidate"


def test_only_a_missing_sheet_file_drops_the_entry():
    assert _step("--disk-sha", SHA, "--sheet-exists", "false") == "drop"
    assert _step("--sheet-exists", "false") == "drop"
    assert _step("--sheet-exists", "true") == "keep"   # unreadable but present: kept, nothing discarded


def test_a_changed_file_is_kept_and_never_discarded():
    assert _step("--disk-sha", OTHER, "--looked", "false") == "keep"
    assert _step("--disk-sha", OTHER, "--looked", "true") == "refuse"


def test_walk_never_drops_on_a_looks_unmodified_check():
    body = _body(WORKSPACE, CONSUME)
    assert "HeldSheetProbe(" not in body and "HeldReleaseNeedsProbe" not in body
    assert '"dropped-not-modified"' not in body and "foreach (var stale in" not in body
    assert '"dropped-sheet-missing"' in body
    # removed only after the release succeeded; a failure keeps the entry and refuses with the held code
    remove = body.index("HeldReleaseLedger.Shared.Remove(path, ledgerScope)")
    assert body.index("ForceModifiedClose(client, sheet, path)") < remove
    assert 'HeldCode = "HELD_SHEET_RELEASE_REFUSED"' in (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")


def test_every_job_reply_that_touched_the_ledger_carries_held_release():
    lifecycle = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert "job.HeldRelease = heldRelease.Reply();" in lifecycle
    host = (PLUGIN / "ManagedHttpHost.cs").read_text(encoding="utf-8")
    compact = host[host.index("private static object CompactJob(ManagedJob job)"):]
    assert "held_release = job.HeldRelease" in compact[:compact.index("};")]
    public = host[host.index("private static object PublicJob(ManagedJob job)"):]
    assert "held_release = job.HeldRelease" in public[:public.index("};")]
    close = _body(WORKSPACE, "internal static object CloseProject(")
    assert close.count("held_release = heldRelease.Reply()") == 3   # held-code refusal + unsaved refusal + closed


def test_rollback_reply_names_the_ledger_file_and_fails_loudly(tmp_path: Path):
    project = tmp_path / "p" / "P.PrjPcb"
    sheet = tmp_path / "p" / "S.SchDoc"
    out = _cli("held-release-ledger", "--file-backed", "true", "--entry", f"{sheet}|{SHA}|j1|{project}")
    assert out["written"] == [str(tmp_path / "p" / ".etch" / "held-releases.json")]
    assert Path(out["written"][0]).is_file()
    rollback = (PLUGIN / "WorkspaceActions.cs").read_text(encoding="utf-8")
    assert "ledger_file = ledgerFile" in rollback and '"HELD_RELEASE_LEDGER_WRITE_FAILED"' in rollback
