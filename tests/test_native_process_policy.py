"""Source assertions for the governed interactive-candidate dispatcher's root and directive guards."""
from pathlib import Path

POLICY = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/NativeProcessPolicy.cs"


def test_governed_candidates_run_only_under_host_scratch_roots_and_never_on_owner_designs():
    source = POLICY.read_text()
    governed = source[source.index("internal static void DispatchGovernedCandidate("):source.index("internal static void RequireProcessAllowed(")]
    # Roots and protected fragments are server.json keys (governedCandidateRoots, protectedPathFragments);
    # a private host restores its own (e.g. a research root) with windows/set-server-json-keys.ps1.
    assert "ServerConfig.Load().IsGovernedCandidatePath(normalized)" in governed
    assert "EtchPaths.HasRootSegment" not in governed and "codex-research" not in source and "bal" "dower" not in source
    config = (POLICY.parent / "ServerConfig.cs").read_text()
    assert 'DefaultGovernedCandidateRoots = ["canaries", "candidates"]' in config
    assert "(GovernedCandidateRoots ?? DefaultGovernedCandidateRoots).Any(root => EtchPaths.HasRootSegment(normalized, root)) && !IsProtectedPath(normalized)" in config
    assert '"goal:standing-autonomy-2026-08-26"' in governed
    assert 'process.Equals("PCB:ManualRoute", StringComparison.OrdinalIgnoreCase) && !process.StartsWith("PinSwapper:"' in governed
