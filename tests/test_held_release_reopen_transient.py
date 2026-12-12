"""DIRTYFIX6F (DIRTYFIXLIVE9B): a held release that completed (force close -> project close -> reopen) left the
untouched sheets it re-opened flagged modified (load-time flag; carried as operator-inherited modified) and the
read-only job's own open of the rolled-back sheet unrecorded, so the same job was refused
MODIFIED_JOB_DOCUMENT_NOT_CLOSED. Now a member that was clean before the release and still has its pre-close disk
sha256 counts clean (flag cleared, never saved), the preflight re-checks those members and rebuilds its snapshot from
scratch, and schematic.unions opens through the recorded open (SCH-REFRESH-TITLE rule at job end)."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli
from test_prior_document_focus import PLUGIN, WORKSPACE, _body

SHA = "160d7e5d" + "0" * 56
OTHER = "2" * 64
CONSUME = "internal static HeldReleaseWalk ConsumeHeldReleases("
LIFECYCLE = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
UNIONS = (PLUGIN / "SchematicUnionActions.cs").read_text(encoding="utf-8")


def _clear(*args: str) -> bool:
    run = subprocess.run(["dotnet", str(ensure_cli()), "held-release-reopen-transient", *args],
                         capture_output=True, text=True, check=True)
    return json.loads(run.stdout.strip().splitlines()[-1])["clear"]


def test_untouched_member_with_its_pre_close_sha_counts_clean_after_the_release():
    assert _clear("--modified", "true", "--sha-before", SHA, "--sha-now", SHA) is True
    assert _clear("--modified", "true", "--sha-before", SHA.upper(), "--sha-now", SHA) is True


def test_changed_unreadable_or_previously_modified_member_keeps_its_flag():
    assert _clear("--modified", "true", "--sha-before", SHA, "--sha-now", OTHER) is False
    assert _clear("--modified", "true", "--sha-before", SHA) is False
    assert _clear("--modified", "true", "--sha-now", SHA) is False
    assert _clear("--modified", "true", "--clean-before", "false", "--sha-before", SHA, "--sha-now", SHA) is False
    assert _clear("--modified", "false", "--sha-before", SHA, "--sha-now", SHA) is False


def test_release_clears_reopened_members_only_after_reading_their_sha_before_the_close():
    body = _body(WORKSPACE, CONSUME)
    sha = body.index("var memberShas = members.ToDictionary(")
    close = body.index("workspace.DM_CloseProject(projectPath);")
    reopen = body.index('steps.Add("project-reopen");')
    remember = body.index("HeldReleaseReopened.Remember(client, memberShas)")
    assert sha < close < reopen < remember < body.index("var stillModified")
    assert '"member-load-flag-cleared:"' in body
    clear = _body(WORKSPACE, "private static int Clear(IClient client, IReadOnlyDictionary<string, string?> shaBeforeClose)")
    assert "LifecycleRecovery.HeldReleaseReopenTransient(" in clear and "SetModified(false)" in clear
    assert "DoFileSave" not in clear and "Save" not in clear.replace("SetModified", "")


def test_same_preflight_rebuilds_its_snapshot_after_a_completed_release():
    begin = _body(LIFECYCLE, "internal static DocumentLifecycleSession Begin(ManagedJob job, IClient client)")
    consume = begin.index("WorkspaceActions.ConsumeHeldReleases(")
    settle = begin.index("HeldReleaseReopened.Settle(client)")
    reread = begin.index("initial = NativeDocuments(client);", settle)
    assert consume < settle < reread
    assert "heldRelease.Completed.Count > 0" in begin[settle:reread]


def test_unions_inspect_open_is_recorded_for_the_job_end_rule():
    opener = UNIONS[UNIONS.index("private static IServerDocument Open(IClient client, string path)"):]
    opener = opener[:opener.index(";") + 1]
    assert 'OpenedModifiedDocuments.Open(client, "SCH", path)' in opener
    assert "IClientHelper.OpenDocument(" not in opener
