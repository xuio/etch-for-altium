"""Static contract checks for the mechanical-layer actions (the live proof runs on an instance)."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
ACTIONS = ("pcb.mechanical_layers.inspect", "pcb.mechanical_layers.apply")
SOURCE = (PLUGIN / "PcbLayerActions.cs").read_text(encoding="utf-8")


def test_actions_are_registered_everywhere() -> None:
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    dispatch = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium.etch_mcp_capabilities import ACTIONS as caps  # noqa: PLC0415

    for action, method in zip(ACTIONS, ("Inspect", "Apply")):
        assert f'new("{action}", "pcb"' in catalog
        assert f'"{action}" => PcbLayerActions.{method}(client, parameters)' in dispatch
        assert action in caps
    assert caps["pcb.mechanical_layers.inspect"]["effect"] == "read"
    assert caps["pcb.mechanical_layers.apply"]["effect"] == "write-design"
    assert "PcbLayerActions.cs" in worker


def test_inspect_is_guarded_read_only() -> None:
    inspect = SOURCE[SOURCE.index("internal static object Inspect("):SOURCE.index("internal static object Apply(")]
    assert "ReadOnlyDocumentGuard.Begin" in inspect and "guard.Seal(" in inspect


def test_apply_plans_before_writing_and_replans_after_reopen() -> None:
    apply = SOURCE[SOURCE.index("internal static object Apply("):SOURCE.index("static List<JsonObject> Plan(")]
    assert apply.index("GuardHash(") < apply.index("Plan(context.Board") < apply.index("Backup(") < apply.index("Write(")
    assert apply.index("SaveReopen(") < apply.index("Plan(reopened") < apply.index('"MECHANICAL_LAYERS_READBACK_MISMATCH"')
    assert apply.index('"MECHANICAL_LAYERS_READBACK_MISMATCH"') < apply.index("PcbTopologyActions.Rollback(")
    assert 'dryRun || changes.Count == 0' in apply


def test_kind_names_are_build_time_constants() -> None:
    # The surface check refuses non-constant enum names; every kind maps through a constant switch arm.
    assert "AltiumEnum.Value<PCB.TMechanicalLayerKind>(kind)" not in SOURCE
    for name in ("mlAssemblyTop", "mlCourtyardBottom", "mlRouteToolPath"):
        assert f'"{name}" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("{name}")' in SOURCE
    for name in ("mlpAssembly", "mlpCourtyard", "mlpWirebonding"):
        assert f'"{name}" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("{name}")' in SOURCE


def test_pair_conflicts_are_refused_not_rewired() -> None:
    assert SOURCE.count('"MECHANICAL_PAIR_LAYER_IN_OTHER_PAIR"') == 2
    assert '"MECHANICAL_PAIR_SAME_LAYER"' in SOURCE


def _plan() -> str:
    return SOURCE[SOURCE.index("static List<JsonObject> Plan("):SOURCE.index("static void Write(")]


def test_converged_plan_reports_unchanged_with_a_change_count() -> None:
    apply = SOURCE[SOURCE.index("internal static object Apply("):SOURCE.index("static List<JsonObject> Plan(")]
    assert 'status = changes.Count == 0 ? "unchanged" : "planned"' in apply
    assert "change_count = changes.Count" in apply


def test_sided_kinds_on_unpaired_layers_are_refused_at_plan_time() -> None:
    plan = _plan()
    assert plan.index("RefuseUnpairedSidedKinds(layers, changes, pairs);") < plan.index("return changes;")
    refuse = plan[plan.index("static void RefuseUnpairedSidedKinds("):]
    assert '"MECHANICAL_LAYER_KIND_NEEDS_PAIR"' in refuse
    # A pair added by the same spec counts; a pair removed by the same spec does not.
    assert 'Action(c) == "add_pair"' in refuse and 'Action(c) == "remove_pair"' in refuse
    assert '["diff"]?["kind"]?["to"]' in refuse  # only a kind change is refused, never an already-converged layer
    kinds = SOURCE[SOURCE.index("static readonly string[] LayerKinds"):].split("];", 1)[0]
    import re
    names = re.findall(r'"(ml\w+)"', kinds)
    sided = {n for n in names if n.endswith(("Top", "Bottom"))}
    assert {"mlAssemblyTop", "mlAssemblyBottom", "ml3DBodyTop", "mlCourtyardBottom"} <= sided
    assert not sided & {"mlUndefined", "mlAssemblyNotes", "mlBoard", "mlDimensions", "mlFabNotes", "mlVCut", "mlRouteToolPath"}
    assert 'kind.EndsWith("Top", StringComparison.Ordinal) || kind.EndsWith("Bottom", StringComparison.Ordinal)' in SOURCE


def test_layer_resolve_checks_the_kind_by_layer_id_not_a_type_test() -> None:
    resolve = SOURCE[SOURCE.index("static (PCB.IPCB_MechanicalLayer? Layer, string Route, List<string> Attempts) Resolve("):SOURCE.index("internal static string Identity(")]
    assert "is PCB.I" not in resolve and "as PCB.I" not in resolve
    assert "AltiumCast.TryTyped(" in resolve and 'identity == "Mechanical " + n' in resolve


def test_remove_pairs_that_unpair_a_sided_kind_are_refused_at_plan_time() -> None:
    refuse = _plan()[_plan().index("static void RefuseUnpairedSidedKinds("):]
    loop = refuse[refuse.index("foreach (var id in removed.SelectMany("):]
    # the final kind counts: a kind changed in the same spec wins, else the layer keeps its current kind
    assert '?? layer.Kind;' in loop
    assert "IsSidedKind(kind) && !Paired(id)" in loop
    assert 'cause = "remove_pair"' in loop and '"MECHANICAL_LAYER_KIND_NEEDS_PAIR"' in loop


def test_a_kind_held_by_another_layer_is_refused_at_plan_time() -> None:
    plan = _plan()
    assert plan.index("RefuseDuplicateKinds(layers, changes);") < plan.index("return changes;")
    refuse = SOURCE[SOURCE.index("static void RefuseDuplicateKinds("):]
    refuse = refuse[: refuse.index("\n    }\n")]
    assert '"MECHANICAL_LAYER_KIND_DUPLICATE"' in refuse and "held_by = holders" in refuse
    # only a kind change is refused, mlUndefined may repeat, and the final kind of every layer counts
    assert 'r.Changed && r.Kind != "mlUndefined"' in refuse and "Changed(l) ?? l.Kind" in refuse
