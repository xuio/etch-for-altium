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
