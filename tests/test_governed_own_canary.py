"""Governed interactive/process candidates (security gate, H82): besides the existing roots (C:\\Etch\\canaries,
C:\\Etch\\candidates), a board below the calling instance's OWN <work root>\\canaries\\ is accepted; everything else is
refused exactly as before."""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

from test_output_folders import CLI, needs_cli

ROOT = Path(__file__).resolve().parents[1]
OWN = r"C:\Etch\instances\par5\work"


def _check(path: str, *, own: str | None = OWN, reparse: tuple[str, ...] = ()) -> dict:
    args = ["dotnet", str(CLI), "etch-path-check", "--path", path]
    if own is not None:
        args += ["--own-work-root", own]
    for segment in reparse:
        args += ["--reparse-at", segment]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)


@needs_cli
def test_own_instance_canaries_are_accepted():
    assert _check(OWN + r"\canaries\route\board.PcbDoc")["own_instance_canary"]
    assert _check("c:/Etch/instances/par5/work/canaries/route/board.PcbDoc")["own_instance_canary"]


@needs_cli
def test_other_instance_and_non_canary_paths_are_refused():
    assert not _check(r"C:\Etch\instances\par6\work\canaries\route\board.PcbDoc")["own_instance_canary"]
    assert not _check(OWN + r"\route\board.PcbDoc")["own_instance_canary"]
    assert not _check(OWN + r"\canaries2\board.PcbDoc")["own_instance_canary"]
    assert not _check(OWN + r"\canaries")["own_instance_canary"]
    assert not _check(OWN + r"\canaries\route\board.PcbDoc", own=None)["own_instance_canary"]


@needs_cli
def test_dot_dot_escapes_and_odd_forms_are_refused():
    assert not _check(OWN + r"\canaries\..\..\..\par6\work\canaries\b.PcbDoc")["own_instance_canary"]
    assert not _check(OWN + r"\canaries\.\b.PcbDoc")["own_instance_canary"]
    assert not _check(r"\\server\share\canaries\b.PcbDoc")["own_instance_canary"]
    assert not _check(OWN + r"\canaries\b.PcbDoc:stream")["own_instance_canary"]


@needs_cli
def test_junction_or_reparse_segment_is_refused():
    path = OWN + r"\canaries\route\board.PcbDoc"
    assert not _check(path, reparse=(OWN + r"\canaries\route",))["own_instance_canary"]
    assert not _check(path, reparse=(OWN + r"\canaries",))["own_instance_canary"]


@needs_cli
def test_existing_roots_are_unchanged():
    facts = _check(r"C:\Etch\canaries\demo\board.PcbDoc")
    assert facts["canaries"] and not facts["own_instance_canary"]
    assert _check(r"C:\Etch\candidates\demo\board.PcbDoc")["candidates"]


def test_gate_wiring_keeps_the_existing_roots_and_protected_fragments():
    config = (ROOT / "native/managed-plugin/src/Etch.Plugin/ServerConfig.cs").read_text()
    gate = config[config.index("internal bool IsGovernedCandidatePath("):config.index("/// <summary>Contains a configured protected fragment")]
    assert "(GovernedCandidateRoots ?? DefaultGovernedCandidateRoots).Any(root => EtchPaths.HasRootSegment(normalized, root))" in gate
    assert "EtchPaths.IsOwnInstanceCanary(normalized, InstanceConfiguration.WorkRoot, LinkAttributes)" in gate
    assert gate.rstrip().endswith("&& !IsProtectedPath(normalized);")
    policy = (ROOT / "native/managed-plugin/src/Etch.Plugin/NativeProcessPolicy.cs").read_text()
    assert '"GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED"' in policy
