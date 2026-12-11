"""Git branches, tags, fetch and fast-forward-only pull (Etch.Plugin VcsGitCore.cs, VcsActions.cs vcs.refs.plan/apply).

The C# test tool (native/managed-plugin/tools/VcsGitTests) compiles the plugin's exact core file and runs it against
temporary repositories whose remotes are local bare repositories only (plus one unreachable loopback URL that proves
fetch failures are fast, non-interactive and redacted). The static checks pin the host wiring: push stays on the
native guarded route, the ref core never pushes, merges or rebases, and every Git call is non-interactive."""
import os
from pathlib import Path
import re
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src/Etch.Plugin"
TOOL = ROOT / "native/managed-plugin/tools/VcsGitTests/VcsGitTests.csproj"
ENV = {**os.environ, "DOTNET_ROLL_FORWARD": "Major"}


@pytest.fixture(scope="module")
def cases() -> set[str]:
    if not shutil.which("dotnet") or not shutil.which("git"):
        pytest.skip("the Git ref cases require dotnet and git")
    with tool_lock(TOOL):
        result = subprocess.run(["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet"],
                                capture_output=True, text=True, timeout=900, env=ENV)
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout[-4000:] + result.stderr[-2000:]
    assert result.returncode == 0, result.stdout[-4000:] + result.stderr[-2000:]
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.mark.parametrize("case", [
    "refs: current branch, head and upstream",
    "refs: remotes listed with credentials redacted",
    "redact: user and password in any URL",
    "not a working copy: typed refusal",
    "branch name starting with a dash refused",
    "apply with a wrong hash: stale",
    "branch.create: readback lists the branch at HEAD",
    "branch.create: existing branch is refused in the plan",
    "tag.create: blank message refused",
    "tag.create: message plans an annotated tag",
    "tag.create: annotated tag on HEAD",
    "tag.create: existing tag never moved",
    "tag.delete: tag gone",
    "tag.create: annotated tag without identity refused in plan",
    "tag.create: lightweight tag planned without identity",
    "tag.create: lightweight tag on HEAD",
    "switch: dirty tree refused with the files",
    "switch: unsaved open document refused",
    "switch: only the changed open document was closed and reopened",
    "switch: changing the open project file refused (would raise a reload dialog)",
    "switch: HEAD moved after review is stale",
    "branch.delete: current branch refused",
    "branch.delete: unmerged branch refused",
    "fetch: upstream remote fetched, working copy untouched",
    "pull: fast-forwarded to the upstream",
    "pull: non-fast-forward refused, nothing merged",
    "pull: branch without upstream refused",
    "fetch failure: typed, fast, no prompt, credentials redacted",
])
def test_git_ref_core(cases, case):
    assert case in cases


def test_ref_core_never_pushes_merges_or_rebases():
    core = (SRC / "VcsGitCore.cs").read_text(encoding="utf-8")
    verbs = set(re.findall(r'Must\("[A-Z_]+", "([a-z-]+)"', core)) | set(re.findall(r'(?:Try|Run)\("([a-z-]+)"', core))
    assert verbs == {"for-each-ref", "status", "diff", "branch", "tag", "fetch", "switch", "merge", "rev-parse",
                     "symbolic-ref", "rev-list", "config", "merge-base", "show-ref", "check-ref-format"}, verbs
    assert '"merge", "--ff-only"' in core  # the only merge is a fast-forward
    launcher = (SRC / "GitProcess.cs").read_text(encoding="utf-8")
    allowed = set(re.findall(r'"([a-z-]+)"', launcher[launcher.index("Subcommands = new"):launcher.index("};", launcher.index("Subcommands = new"))]))
    assert allowed == verbs, allowed ^ verbs  # the launcher's allow-list is exactly what the core runs


def test_every_git_call_is_non_interactive():
    core = (SRC / "VcsGitCore.cs").read_text(encoding="utf-8")
    assert "GitProcess.Run(" in core and "ProcessStartInfo" not in core  # the only launcher is GitProcess
    core = (SRC / "GitProcess.cs").read_text(encoding="utf-8")
    for needle in ('"GIT_TERMINAL_PROMPT"] = "0"', '"GCM_INTERACTIVE"] = "never"', "credential.interactive=never",
                   "BatchMode=yes", "UseShellExecute = false", "ArgumentList.Add"):
        assert needle in core


def test_push_stays_on_the_guarded_native_route():
    actions = (SRC / "VcsActions.cs").read_text(encoding="utf-8")
    push = actions[actions.index("internal static object Push("):actions.index("internal static object RefsPlan(")]
    assert 'RequireRemote(vcs, "push")' in push and "git.Push()" in push and "VcsGitCore" not in push
    dispatch = (SRC / "ManagedActions.cs").read_text(encoding="utf-8")
    assert '"vcs.refs.plan" => VcsActions.RefsPlan' in dispatch and '"vcs.refs.apply" => VcsActions.RefsApply' in dispatch
