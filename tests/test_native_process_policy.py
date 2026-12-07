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
    assert "(GovernedCandidateRoots ?? DefaultGovernedCandidateRoots).Any(root => EtchPaths.HasRootSegment(normalized, root))" in config
    assert "|| EtchPaths.IsOwnInstanceCanary(normalized, InstanceConfiguration.WorkRoot, LinkAttributes)) && !IsProtectedPath(normalized)" in config
    assert '"goal:standing-autonomy-2026-08-26"' in governed
    assert '!GovernedRouterProcesses.Contains(process) && !process.StartsWith("PinSwapper:"' in governed
    routers = source[source.index("GovernedRouterProcesses = new("):source.index("GovernedInputRouterProcesses = new(")]
    for process in ("PCB:ManualRoute", "PCB:Fanout", "ActiveRouteOptions:ActiveRouteCmd", "PCB:Gloss", "PCB:Retrace"):
        assert f'"{process}"' in routers
    assert "PCB:Autoroute" not in routers and "AutorouteEx" not in routers and "AdvancedRoute" not in routers
    inputs = source[source.index("GovernedInputRouterProcesses = new("):source.index("private static readonly HashSet<string> ExcludedActions")]
    assert "Autoroute" not in inputs and "if (!CanvasInput.SessionActive)" in governed
