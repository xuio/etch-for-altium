"""Source contracts for pcb.via_types / pcb.counterholes / pcb.holes.inspect (live-proven on AD26, 2026-12-09)."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
HOLES = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbHoleActions.cs").read_text()


def test_point_selectors_use_board_origin_millimetres_like_copper_inspect():
    assert '"at"' not in HOLES and "x_nm, y_nm" not in HOLES
    assert HOLES.count('"at_mm"') == 3  # via assignment, counterhole target, AtMm reader
    at_mm = HOLES[HOLES.index("static long[]? AtMm("):]
    assert "RoomActions.BoardOriginNm(board)" in at_mm[:600]
    assert 'JsonFields.Numbers(spec, "at_mm", 2, 2, "POINT_INVALID")' in at_mm[:600]


def test_addresses_are_board_origin_millimetres():
    assert "static string BoardMm(PCB.IPCB_Board board, int x, int y)" in HOLES
    for name in ("ViaAddress", "PadAddress"):
        body = re.search(rf"static string {name}\(PCB\.IPCB_Board board, .*?;\n", HOLES, re.S).group(0)
        assert "BoardMm(board," in body and "CoordToNanometers" not in body


def test_counterhole_detail_is_snake_case():
    spec = re.search(r"sealed record HoleSpec\((.*?)\);", HOLES).group(1)
    names = re.findall(r'JsonPropertyName\("([a-z_]+)"\)', spec)
    assert names == ["type", "side", "diameter_nm", "depth_nm", "angle_degrees"]
    assert "diameterNm" not in json.dumps(names)


def test_counterhole_list_falls_back_to_the_factory_and_compares_within_storage_loss():
    assert "?? NewCounterholeList(context, pad, change.Target, sources)" in HOLES
    factory = HOLES[HOLES.index("static RT_PCB.IPCB_CounterHoleParamsList NewCounterholeList("):]
    assert "((RT_PCB.IPCB_CounterHoleFactory)host).CreateCounterHoleParamsList()" in factory[:1200]
    assert '"COUNTERHOLE_FACTORY_UNAVAILABLE"' in factory[:2000]
    assert "if (!SameHoles(current, desired))" in HOLES
    same = HOLES[HOLES.index("static bool SameHoles("):][:500]
    assert "<= 1000" in same and "<= 0.01" in same


COPPER = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbCopperActions.cs").read_text()


def test_hidden_counterhole_drills_follow_one_rule_everywhere():
    rule = HOLES[HOLES.index("internal sealed class CounterholeDrills"):]
    rule = rule[:rule.index("\n    }\n") + 6]
    # no net, back-drill flag, at the centre of a pad that has counterholes
    assert "NetName(via).Length == 0" in rule and "GetState_IsBackdrill()" in rule and "HasCounterholes(pad)" in rule
    vias = HOLES[HOLES.index("static PCB.IPCB_Via[] Vias(PCB.IPCB_Board board)"):][:300]
    assert "!drills.Is(via)" in vias  # via lists, via_types counts and from_used all go through Vias()
    report = HOLES[HOLES.index("static object HoleReport("):HOLES.index("static object BackdrillRow(")]
    assert "if (drills.Is(via))\n                    continue;\n                viaCount++;" in report
    assert "counterhole_drill = drills.At(pad)" in report
    assert "AllVias(board)" not in HOLES.replace("static IEnumerable<PCB.IPCB_Via> AllVias(", "").replace(
        "return AllVias(board).Where(via => !drills.Is(via))", "").replace("var candidates = AllVias(board)", "")
    assert "new PcbHoleActions.CounterholeDrills(board)" in COPPER and "counterholeDrills?.Is((PCB.IPCB_Via)value) != true" in COPPER


def test_counterhole_apply_guards_drc_repours_and_records_the_list_source():
    apply = HOLES[HOLES.index("internal static object CounterholesApply("):][:1200]
    assert "drcGuard: true, repourPours: true" in apply and "counterhole_list_from" in apply
    core = HOLES[HOLES.index("static object ApplyCore("):HOLES.index("static object Json(Change change)")]
    assert core.index("DrcCounts(client, context.Path, \"before\"") < core.index("PcbTopologyActions.Backup(context.Path)")
    assert core.index("RepourAllPolygons()") < core.index("SaveReopen(client, context)")
    assert '"_DRC_REGRESSION"' in core and "Rollback(client, context.Path, backup" in core
    write = HOLES[HOLES.index("static void WriteCounterholes("):HOLES.index("static object TargetReport(")]
    assert 'sources.Add("pad-list-replicate")' in write and 'sources.Add("factory:" + name)' in write


def test_hole_actions_use_casts_not_type_tests_on_altium_objects():
    body = re.sub(r"//[^\n]*", "", HOLES)
    assert not re.search(r"\b(is|as)\s+(not\s+)?RT_PCB\.I\w+", body)


def test_counterhole_guard_compares_against_a_repoured_baseline():
    core = HOLES[HOLES.index("static object ApplyCore("):HOLES.index("static object Json(Change change)")]
    repour = core.index("RepourAllPolygons()")
    assert repour < core.index('"repoured-baseline"') < core.index("write(context, plan)")
    assert core.index("PcbTopologyActions.Backup(context.Path)") < repour
    assert "PcbTuningActions.DrcDelta(drcRepoured ?? drcBefore, drcAfter)" in core
    assert "violations_repoured_baseline" in core and "repour_only_by_violation" in core and "compared_against" in core
    plugin = ROOT / "native/managed-plugin/src/Etch.Plugin"
    tuning = (plugin / "PcbTuningActions.cs").read_text(encoding="utf-8")
    topology = (plugin / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    assert "internal static (Dictionary<string, int> Added, bool Regressed) DrcDelta(DrcSummary baseline, DrcSummary after)" in tuning
    assert "DrcDelta(baseline ?? before, after)" in tuning and "PcbTuningActions.DrcDelta(baseline ?? before, after)" in topology


def test_teardrops_and_tuning_compare_against_a_plan_time_repoured_baseline():
    plugin = ROOT / "native/managed-plugin/src/Etch.Plugin"
    tuning = (plugin / "PcbTuningActions.cs").read_text(encoding="utf-8")
    topology = (plugin / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    # Tuning: touched layers from the plan; baseline repour + DRC before the first write.
    t = tuning[tuning.index("var touched = planned"):]
    assert t.index("RepourAllPolygons()") < t.index('DrcCounts(client, context.Path, "repoured-baseline")') < t.index("context.Server.PreProcess()")
    assert "if (repourPlanned ||" in tuning and '["compared_against"]' in tuning
    # Teardrops: touched layers filled before the write only; the same set repours the baseline and the written board.
    apply = topology[topology.index('"pcb.teardrops.apply params"'):topology.index("static List<PCB.IPCB_Primitive> TouchedPours(")]
    assert apply.count("touchedLayers.Add(") == 2
    assert apply.index("touchedLayers.Add(") < apply.index('"repoured-baseline", "teardrops"') < apply.index("context.Server.PreProcess()")
    assert apply.index("context.Server.PostProcess()") < apply.index("RepourTouched(context, repour, touchedLayers);\n") < apply.index("SaveReopen(client, context)")
    assert "violations_repoured_baseline" in apply and "Baseline = the unrepoured original" not in topology


def test_board_regions_use_the_object_api_and_the_shared_apply_core():
    plugin = ROOT / "native/managed-plugin/src/Etch.Plugin"
    regions = (plugin / "PcbBoardRegionActions.cs").read_text(encoding="utf-8")
    assert "internal static partial class PcbHoleActions" in regions and "internal static partial class PcbHoleActions" in HOLES
    assert 'ApplyCore(client, parameters, "BOARD_REGIONS", ComputeRegions' in regions
    write = regions[regions.index("static void WriteRegions("):regions.index("static (SplitSpec[]? Splits")]
    assert write.index("outline.BeginModify()") < write.index("DeleteSplitLine") < write.index("CreateSplitLine") < write.index("outline.EndModify()") < write.index("SPLIT_LINE_NOT_IN_MEMORY") < write.index("SetState_LayerStack(stack)")
    # The full region rebuild drops every other split line (live 2026-12-09): only a delete-all runs it, after the modify block.
    assert regions.count("board.RebuildSplitBoardRegions(true)") == 1 and "if (deleted > 0)" in write
    assert write.index("outline.Validate()") < write.index("board.RebuildSplitBoardRegions(true)") < write.index("SPLIT_LINE_NOT_IN_MEMORY")
    compute = regions[regions.index("static Plan ComputeRegions("):regions.index("static void WriteRegions(")]
    assert compute.index("apply split_lines first, then regions") < compute.index("RegionAt(board, spec.At)")
    assert '"delete-split-line"' in compute and "deletes.Count > 0 && splits.Length > 0" in compute and "delete all (split_lines: [])" in compute
    assert "reportOnMismatch: true" in regions and "in_memory = inMemory" in HOLES
    assert "SendMessage" not in regions and "RunProcess" not in regions
    csproj = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Link="PcbBoardRegionActions.cs"' in csproj


def test_board_region_layer_stacks_are_a_declarative_full_set_through_the_master_stack():
    regions = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbBoardRegionActions.cs").read_text(encoding="utf-8")
    assert regions.count('"layer_stacks"') >= 3  # plan + apply params, parsing
    plan = regions[regions.index("static void PlanStacks("):regions.index("static void WriteStacks(")]
    for op in ("create-layer-stack", "set-layer-stack-flex", "set-layer-stack-layers", "delete-layer-stack"):
        assert f'"{op}"' in plan
    # never removes the main sub-stack or one a region still uses; unknown layer names block
    assert "if (i == 0)" in plan and "RegionsUsing(board, stack)" in plan and "unknown layers" in plan
    write = regions[regions.index("static void WriteStacks("):regions.index("static PCB.IPCB_MasterLayerStack Master(")]
    assert write.index("RemoveSubstack(master, stack)") < write.index("CreateSubstack(master)") < write.index("SetState_Name(spec.Name)")
    assert "EnableLayer(master, stack, layer)" in write and "DisableLayer(master, stack, layer)" in write
    assert "LAYER_STACK_LAYERS_NOT_APPLIED" in write and "SetState_IsFlex(flex)" in write
    compute = regions[regions.index("static Plan ComputeRegions("):regions.index("static void WriteRegions(")]
    # a new sub-stack and a region assignment to it are two applies
    assert compute.index("PlanStacks(") < compute.index("is created in this request: apply layer_stacks first")
    writer = regions[regions.index("static void WriteRegions("):regions.index("static void PlanStacks(")]
    assert writer.index("WriteStacks(board, stackSpecs, plan)") < writer.index("SetState_LayerStack(stack)")
    assert 'AltiumEnum.Value<PCB.TLayerClassID>("eLayerClass_Physical")' in regions
