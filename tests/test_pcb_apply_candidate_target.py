"""design.pcb.apply candidate-target exception: a board below <work root>\\canaries\\ or below the daily work root
(never below a release root) applies without the sealed approval; everything else keeps the sealed route."""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

from test_output_folders import CLI, needs_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
DAILY = r"C:\Etch\instances\lane\work"


def _candidate(path: str, *, daily: str = DAILY, release: tuple[str, ...] = ()) -> bool:
    args = ["dotnet", str(CLI), "etch-path-check", "--path", path, "--daily-work-root", daily]
    for root in release:
        args += ["--release-root", root]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)["candidate_target"]


@needs_cli
def test_canaries_and_daily_work_root_targets_are_candidates():
    assert _candidate(r"C:\Etch\canaries\demo\board.PcbDoc")
    assert _candidate(DAILY + r"\demo\board.PcbDoc")
    assert _candidate("c:/Etch/instances/lane/work/demo/board.PcbDoc")


@needs_cli
def test_release_roots_are_never_candidates():
    assert not _candidate(r"C:\Etch\release\demo\board.PcbDoc")
    assert not _candidate(r"C:\Etch\release\canaries\board.PcbDoc")
    # A release root configured inside the daily work root still wins.
    assert not _candidate(DAILY + r"\rel\board.PcbDoc", release=(DAILY + r"\rel",))
    assert not _candidate(r"C:\Etch\work\board.PcbDoc", daily=r"C:\Etch\work", release=(r"C:\Etch\work",))


@needs_cli
def test_paths_that_only_look_like_a_work_root_are_refused():
    for path in (DAILY + r"\..\..\..\release\board.PcbDoc",   # climbs out
                 DAILY + r"\.\board.PcbDoc",
                 DAILY + r"2\board.PcbDoc",                     # sibling sharing the prefix
                 DAILY + r".bak\board.PcbDoc",
                 DAILY + r"\board.PcbDoc::$DATA",               # stream
                 DAILY + r"\demo.\board.PcbDoc",                 # dot tail
                 r"\\?\C:\Etch\instances\lane\work\board.PcbDoc",
                 r"\\server\share\Etch\instances\lane\work\board.PcbDoc",
                 r"Etch\instances\lane\work\board.PcbDoc",
                 r"D:\src\etch\canaries\board.PcbDoc",           # a clone's canaries folder is not anchored
                 r"C:\Etch\canaries2\board.PcbDoc",
                 DAILY):
        assert not _candidate(path), path


def test_design_pcb_apply_uses_the_anchored_rule_and_keeps_the_sealed_route_elsewhere():
    source = (PLUGIN / "DesignPcbStateActions.cs").read_text(encoding="utf-8")
    apply = source[source.index("internal static object Apply("):source.index("private static (JsonObject Plan, JsonObject Request) Build(")]
    assert ('var candidateTarget = !selfTestCanary && !ApprovalAttributionActions.InComposite '
            '&& !parameters.TryGetProperty("approval_path", out _) && ServerConfig.IsCandidateOrDaily(input.Path);') in apply
    # Outside a candidate target the approval ledger and the sealed approval stay required, before any lock.
    ledger = apply.index('"APPROVAL_LEDGER_REQUIRED"')
    assert ledger < apply.index("ProviderStateLock.Acquire(")
    assert "var attribution = selfTestCanary || candidateTarget ? null : ApprovalAttributionActions.Require(parameters, freshPlan);" in apply
    assert 'receipt["approval"] = candidateTarget ? "candidate-target" : "self-test canary exemption";' in apply
    build = source[source.index("private static (JsonObject Plan, JsonObject Request) Build("):]
    # The plan grants its own tuples only for a re-checked candidate target with no ledger.
    assert "candidateTarget && input.ApprovalLedgerPath is null && ServerConfig.IsCandidateOrDaily(input.Path)" in build[:1500]
    assert "IsReleasePath" not in apply
