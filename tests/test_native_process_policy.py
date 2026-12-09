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
    routers = source[source.index("GovernedRouterProcesses = new("):source.index("private static readonly HashSet<string> ExcludedActions")]
    for process in ("PCB:ManualRoute", "PCB:Fanout", "ActiveRouteOptions:ActiveRouteCmd", "PCB:Gloss", "PCB:Retrace"):
        assert f'"{process}"' in routers
    assert "PCB:Autoroute" not in routers and "AutorouteEx" not in routers and "AdvancedRoute" not in routers


def test_dialog_bound_template_processes_are_never_dispatched():
    # Sch:RemoveTemplate raised its scope dialog even with Silent=True (live 1.8.7); Sch:UpdateCurrentTemplate opens a form.
    source = POLICY.read_text()
    bound = source[source.index("DialogBoundProcesses = new("):source.index("private static readonly HashSet<string> ExcludedActions")]
    assert '"Sch:RemoveTemplate", "Sch:UpdateCurrentTemplate"' in bound
    require = source[source.index("internal static void RequireProcessAllowed("):source.index("internal static string[] DeclaredInteractiveProcesses(")]
    assert require.index("DialogBoundProcesses.Contains(process)") < require.index("if (!InteractiveProcesses.Contains(process))")
    assert '"DIALOG_BOUND_PROCESS_EXCLUDED"' in require
    dispatch = source[source.index("internal static void Dispatch("):source.index("internal static void DispatchGovernedCandidate(")]
    assert dispatch.index("RequireProcessAllowed(process);") < dispatch.index("SendMessage(")
    for path in POLICY.parent.glob("*.cs"):
        if path != POLICY:
            text = path.read_text()
            assert '"Sch:RemoveTemplate' not in text and '"Sch:UpdateCurrentTemplate' not in text, path.name
    sheets = (POLICY.parent / "SchematicDocumentActions.cs").read_text()
    assert 'const string process = "Sch:ChangeCurrentTemplate";' in sheets
    assert 'AnnotateTransaction.FaultAfter(parameters, "template", "save")' in sheets
