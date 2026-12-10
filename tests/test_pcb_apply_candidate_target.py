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


def _reparse(path: str, *, links: tuple[str, ...] = (), unreadable: tuple[str, ...] = ()) -> bool:
    args = ["dotnet", str(CLI), "etch-path-check", "--path", path]
    for link in links:
        args += ["--reparse-at", link]
    for segment in unreadable:
        args += ["--unreadable-at", segment]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)["reparse_segment"]


@needs_cli
def test_a_reparse_point_anywhere_on_the_way_refuses_the_candidate():
    target = DAILY + r"\demo\board.PcbDoc"
    assert not _reparse(target)
    # A junction at the target, at any folder between the drive root and the target, or at the drive root refuses.
    for link in (target, DAILY + r"\demo", DAILY, r"C:\Etch\instances", r"C:\Etch", "C:\\"):
        assert _reparse(target, links=(link,)), link
    assert _reparse(r"C:\Etch\canaries\x\board.PcbDoc", links=(r"C:\Etch\canaries\x",))
    # A link next to the path (not on it) does not count.
    assert not _reparse(target, links=(DAILY + r"\other", DAILY + r"\demo\board.PcbDoc.bak"))


@needs_cli
def test_the_no_follow_check_fails_closed():
    target = DAILY + r"\demo\board.PcbDoc"
    assert _reparse(target, unreadable=(DAILY + r"\demo",))
    assert _reparse(target, unreadable=(target,))
    for odd in (DAILY + r"\..\x.PcbDoc", r"\\server\share\x.PcbDoc", "x.PcbDoc"):
        assert _reparse(odd), odd


def test_the_runtime_wrapper_adds_no_follow_and_fails_closed():
    config = (PLUGIN / "ServerConfig.cs").read_text(encoding="utf-8")
    body = config[config.index("internal static bool IsCandidateOrDaily("):]
    body = body[:body.index("internal string RequireAllowedPath(")]
    assert "EtchPaths.IsCandidateTarget(full, DailyWorkRoot, Load().ReleaseRoots)" in body
    assert "&& !EtchPaths.HasReparseSegment(full, LinkAttributes);" in body
    # Only "does not exist" maps to null; every other read failure propagates and refuses.
    assert "catch (FileNotFoundException) { return null; }" in body and "catch (DirectoryNotFoundException) { return null; }" in body
    assert "catch (Exception" not in body and "catch {" not in body
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/EtchPaths.cs").read_text(encoding="utf-8")
    helper = core[core.index("public static bool HasReparseSegment("):]
    assert "catch { return true; }" in helper[:900]
    # Apply checks and then uses the same path string (no re-resolution between check and use).
    pcb = (PLUGIN / "DesignPcbStateActions.cs").read_text(encoding="utf-8")
    assert "ServerConfig.IsCandidateOrDaily(input.Path)" in pcb and "ServerConfig.IsCandidateOrDaily(Path." not in pcb


def test_annotation_swap_apply_takes_the_same_candidate_rule_for_every_resource():
    source = (PLUGIN / "AnnotationSwapActions.cs").read_text(encoding="utf-8")
    apply = source[source.index("internal static object Apply("):source.index("internal static object Trial(")]
    assert ('var candidateTarget = !testOnly && !ApprovalAttributionActions.InComposite '
            '&& !parameters.TryGetProperty("approval_path", out _)\n'
            '            && ServerConfig.IsCandidateOrDaily(projectPath) && ServerConfig.IsCandidateOrDaily(pcbPath);') in apply
    # The sealed route stays for everything else; a supplied approval is always checked.
    assert ("var attribution = candidateTarget ? null : testOnly ? TestHostApproval.Require(parameters, saved) "
            ": ApprovalAttributionActions.Require(parameters, saved);") in apply
    # Every derived resource (schematics, .Annotation) must itself be a candidate, before the clean checks
    # (unsaved user edits, etch's own compile effect) and the backup.
    assert (apply.index("RequireCandidateResources(resources);") < apply.index("RequireUserClean(initial);")
            < apply.index('RequireCompileUnchanged(initial, "initial-compile");') < apply.index("var backups = Backup(resources);"))
    helper = source[source.index("private static void RequireCandidateResources("):]
    helper = helper[:helper.index("private static BackupEntry[] Backup(")]
    assert "!ServerConfig.IsCandidateOrDaily(path)" in helper and '"ANNOTATION_SWAP_APPROVAL_REQUIRED"' in helper
    # The receipt names the exception; attribution is attached and committed only on the sealed route.
    assert 'receipt["approval"] = "candidate-target";' in apply
    assert "if (attribution is not null)\n                ApprovalAttributionActions.Commit(" in apply


def test_project_options_apply_takes_the_design_pcb_candidate_rule():
    # The candidate-target exception extends to project.options.apply, same check code
    # as design.pcb.apply; RequireCandidate (canary folder only) still runs first, approvals elsewhere stay sealed.
    source = (PLUGIN / "ProjectOptionsActions.cs").read_text(encoding="utf-8")
    apply = source[source.index("internal static object Apply("):source.index("private static void Rollback(")]
    assert ('var candidateTarget = !ApprovalAttributionActions.InComposite '
            '&& !parameters.TryGetProperty("approval_path", out _) && ServerConfig.IsCandidateOrDaily(projectPath);') in apply
    assert apply.index("RequireCandidate(projectPath);") < apply.index("var candidateTarget =") < apply.index("ProviderStateLock.Acquire(")
    # Not a candidate (release root, reparse segment) or an approval supplied -> the sealed Require refuses before the backup.
    assert "var attribution = candidateTarget ? null : ApprovalAttributionActions.Require(parameters, fresh);" in apply
    assert apply.index("ApprovalAttributionActions.Require(") < apply.index("File.Copy(projectPath, backup, true);")
    assert 'receipt["approval"] = "candidate-target";' in apply
    assert apply.count("if (attribution is not null)\n") >= 2
    assert "IsReleasePath" not in apply


@needs_cli
def test_project_options_canary_is_a_candidate_and_other_roots_take_the_sealed_route():
    canary = r"C:\Etch\canaries\instances\inst1\work\SL1opt\SL1.PrjPcb"
    assert _candidate(canary)
    # A release-root project is no candidate (and RequireCandidate already refuses it: no canaries root segment).
    assert not _candidate(r"C:\Etch\release\canaries\SL1.PrjPcb")
    source = (PLUGIN / "ProjectOptionsActions.cs").read_text(encoding="utf-8")
    assert 'if (!EtchPaths.HasRootSegment(full, "canaries"))' in source
    # A canary reached through a junction fails the no-follow half of IsCandidateOrDaily -> sealed approval required.
    assert _reparse(canary, links=(r"C:\Etch\canaries\instances",))


def test_pin_swap_option_set_takes_the_design_pcb_candidate_rule():
    # PINSWAP13 ruling: readout AND setter share design.pcb.apply's candidate-target predicate (per-instance work root).
    source = (PLUGIN / "SwapOptimizerActions.cs").read_text(encoding="utf-8")
    start = source.index("internal static object PinSwapOption(")
    body = source[start:source.index("if (readOnly)\n", start)]
    assert "if (!ServerConfig.IsCandidateOrDaily(pcbPath))" in body
    assert 'HasRootSegment(pcbPath, "canaries")' not in body
    assert body.index("config.RequireAllowedPath(") < body.index("IsCandidateOrDaily(pcbPath)")
    assert '"PIN_SWAP_OPTION_CANDIDATE_ONLY"' in body


@needs_cli
def test_pin_swap_option_set_accepts_instance_canaries_and_refuses_release_roots():
    daily = r"C:\Etch\instances\par3\work"
    assert _candidate(daily + r"\canaries\pinswap\mb12\board.PcbDoc", daily=daily)
    assert _candidate(r"C:\Etch\canaries\pinswap12\board.PcbDoc", daily=daily)
    assert not _candidate(r"C:\Etch\release\mb\board.PcbDoc", daily=daily, release=(r"C:\Etch\release",))
    assert not _candidate(daily + r"\rel\board.PcbDoc", daily=daily, release=(daily + r"\rel",))
    assert not _candidate(r"C:\Etch\examples\Mini PC\board.PcbDoc", daily=daily)   # an original outside every candidate root
    assert not _candidate(r"C:\Etch\instances\par4\work\canaries\board.PcbDoc", daily=daily)   # another instance


def _workspace_apply() -> str:
    source = (PLUGIN / "WorkspaceStateActions.cs").read_text(encoding="utf-8")
    return source[source.index("internal static object Apply("):source.index("private static ", source.index("internal static object Apply("))]


def test_workspace_apply_takes_the_design_pcb_candidate_rule_for_the_workspace_and_every_member():
    # P10 ruling (b): design.workspace.apply gets design.pcb.apply's candidate-target exception. A DsnWrk whose own path
    # and every desired member project path are candidates applies without approval_path; anything else stays sealed.
    apply = _workspace_apply()
    assert ('var candidateTarget = !ApprovalAttributionActions.InComposite '
            '&& !parameters.TryGetProperty("approval_path", out _) && ServerConfig.IsCandidateOrDaily(input.Path) '
            '&& MemberPaths(desired).All(CandidateMember);') in apply
    assert apply.index("ProviderStateLock.Acquire(") < apply.index("var candidateTarget =")
    # Not a candidate, or an approval supplied -> the sealed Require refuses before the backup and any native call.
    assert "var attribution = candidateTarget ? null : ApprovalAttributionActions.Require(parameters, fresh);" in apply
    assert apply.index("ApprovalAttributionActions.Require(") < apply.index("File.Copy(input.Path, backup, true);")
    assert apply.index("ApprovalAttributionActions.Require(") < apply.index("active.Export_ToFile(operatorBackup);")
    assert 'receipt["approval"] = "candidate-target";' in apply
    assert apply.count("if (attribution is not null)\n") >= 2
    source = (PLUGIN / "WorkspaceStateActions.cs").read_text(encoding="utf-8")
    # Members: every spec.project_path, existing or not; a relative or empty one is no candidate (fails closed).
    assert "private static IEnumerable<string> MemberPaths(JsonObject collections)" in source
    assert ("private static bool CandidateMember(string path) => Path.IsPathRooted(path) "
            "&& ServerConfig.IsCandidateOrDaily(path);") in source


@needs_cli
def test_workspace_canary_is_a_candidate_and_outside_targets_take_the_sealed_route():
    daily = r"C:\Etch\instances\par6\work"
    assert _candidate(daily + r"\canaries\p10\ws.DsnWrk", daily=daily)
    assert _candidate(daily + r"\canaries\p10\a\a.PrjPcb", daily=daily)
    # A workspace or member outside every candidate root (release root, an original, another instance) -> sealed route.
    assert not _candidate(r"C:\Etch\release\ws\ws.DsnWrk", daily=daily, release=(r"C:\Etch\release",))
    assert not _candidate(r"C:\Etch\examples\Mini PC\Mini PC.PrjPcb", daily=daily)
    assert not _candidate(r"C:\Etch\instances\par4\work\canaries\ws.DsnWrk", daily=daily)
