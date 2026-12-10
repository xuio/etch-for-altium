"""Routing feedback for a caller that routes itself: one-read context for several components, the DRC delta and the
quality rows in `etch pcb route apply`, and the read-only quality report (PcbRoutingQualityActions.cs)."""
from __future__ import annotations

import argparse
from pathlib import Path

import pytest

from etch_for_altium import etch_routing_paths as rp

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _row(rule, text):
    return {"rule": {"name": rule}, "short_descriptor": text}


def test_drc_delta_keys_rows_by_rule_and_descriptor_and_counts_unrouted_per_net():
    before = {"violations": [_row("UnRoutedNet", "Un-Routed Net Constraint: Net SPI_SCK Between Pad U1-5 And Pad U2-8"),
                             _row("UnRoutedNet", "Un-Routed Net Constraint: Net SPI_SCK Between Pad U1-5 And Pad R3-1"),
                             _row("UnRoutedNet", "Un-Routed Net Constraint: Net LED Between Pad D1-1 And Pad R1-2"),
                             _row("Silk", "Silk To Silk (Clearance=0mm) Text R1 And Text R2")]}
    after = {"violations": [_row("UnRoutedNet", "Un-Routed Net Constraint: Net SPI_SCK Between Pad U1-5 And Track (1mm,2mm)"),
                            _row("UnRoutedNet", "Un-Routed Net Constraint: Net LED Between Pad D1-1 And Pad R1-2"),
                            _row("Silk", "Silk To Silk (Clearance=0mm) Text R1 And Text R2"),
                            _row("Clearance", "Clearance Constraint: (0.1mm < 0.15mm) Between Track SPI_SCK And Pad U2-7")]}
    d = rp.drc_delta(before, after)
    assert (d["before"], d["after"], d["added_count"], d["removed_count"]) == (4, 4, 1, 1)
    assert d["added"] == [{"rule": "Clearance", "descriptor": after["violations"][3]["short_descriptor"]}]
    assert d["unrouted_by_net"] == {"SPI_SCK": [2, 1]} and d["unrouted_total"] == [3, 2]


def test_the_violation_key_matches_the_host_delta():
    source = (PLUGIN / "PcbInteractiveRouteActions.cs").read_text(encoding="utf-8")
    assert '"Un-Routed Net Constraint: Net "' in source and '" Between "' in source
    assert rp.violation_key(_row("R", "Un-Routed Net Constraint: Net A Between x")) == "R|unrouted|A"
    assert rp.violation_key(_row("R", "Other")) == "R|Other"


class _Bridge:
    def __init__(self):
        self.calls = []

    def call(self, action, params):
        self.calls.append((action, params))
        if action == "pcb.routing.context":
            pads = [["U1.1", "A", 0, 0, "Top Layer", 0.3, 0.3]] if "components" in params else [["U1.1", "A", 0, 0, "Top Layer", 0.3, 0.3]]
            return {"result": {"path": params["path"], "sha256": "ab" * 32, "board_origin_nm": [0, 0], "pads": {"columns": ["pad"], "rows": pads},
                               "layers": {"rows": [["Top Layer", "signal"], ["Bottom Layer", "signal"]]},
                               "rules": {"width": {"rows": [["A", "*", 0.1, 0.1, 0.5, "W"]]}, "via": {"rows": [["A", 0.4, 0.45, 0.6, 0.2, 0.25, 0.3, "V"]]}}}}
        if action == "pcb.routing.topology.inspect":
            return {"result": {"routes": []}}
        return {"result": {"sha256": "ab" * 32, "violations": []}}


def test_plan_reads_all_escape_components_in_one_call():
    spec = {"batch": "b", "paths": [{"id": f"e{i}", "net": "A", "escape": {"pad": f"U{i}.1", "to": [1, 1]}, "layer": "Top Layer"} for i in (1, 2, 3)]}
    bridge = _Bridge()
    try:
        rp.host_plan(bridge, "C:\\w\\b.PcbDoc", spec)
    except rp.RouteError:
        pass   # the fake has no U2/U3 pads; only the read pattern matters here
    reads = [p for a, p in bridge.calls if a == "pcb.routing.context"]
    assert len(reads) == 2
    assert reads[1]["components"] == ["U1", "U2", "U3"] and reads[1]["include"] == ["pads"]


def test_quality_and_apply_lines_are_compact():
    q = {"path": "p", "sha256": "ab" * 32, "nets": {"columns": ["net", "length"], "rows": [["A", 1.5]]},
         "classes": {"columns": ["class"], "rows": [["(selection)"]]}, "pairs": {"columns": ["pair"], "rows": []},
         "not_computed": ["return_path_plane_gap_crossings"]}
    text = "\n".join(rp.quality_lines(q))
    assert "nets (1): net\tlength" in text and "  A\t1.5" in text and "not computed: return_path_plane_gap_crossings" in text
    applied = {"batch": "b", "changes": {"create": 3}, "output_sha256": "cd" * 32,
               "drc": {"before": 2, "after": 2, "added_count": 1, "removed_count": 1, "added": [{"rule": "Clearance", "descriptor": "x"}],
                       "removed": [], "unrouted_by_net": {"A": [1, 0]}, "unrouted_total": [1, 0]},
               "quality": {"nets": {"columns": ["net"], "rows": [["A"]]}}}
    lines = rp.apply_lines(applied)
    assert lines[1] == "drc 2 -> 2 rows: +1 -1; unrouted 1 -> 0" and "  + Clearance: x" in lines and "  unrouted A: 1 -> 0" in lines


def test_cli_quality_mode_passes_pairs_and_area():
    bridge = _Bridge()
    args = argparse.Namespace(route_mode="quality", pcb="C:\\w\\b.PcbDoc", nets="A,B", net_class=None, area_nm=[0, 0, 10_000_000, 10_000_000],
                              pairs="USB_DP/USB_DM", max_rows=50, out=None, json=False)
    assert rp.run(args, lambda: bridge) == 0
    action, params = bridge.calls[0]
    assert action == "pcb.routing.quality" and params["pairs"] == [["USB_DP", "USB_DM"]] and params["area_mm"] == [0.0, 0.0, 10.0, 10.0]


def test_quality_host_is_read_only_registered_and_measures_what_it_documents():
    source = (PLUGIN / "PcbRoutingQualityActions.cs").read_text(encoding="utf-8")
    assert "OpenReadOnly(client, parameters, \"pcb.routing.quality\")" in source and "guard.Seal(result)" in source
    assert ".AddPCBObject(" not in source and "SetState_" not in source
    for column in ("manhattan", "corners_90", "acute", "stubs", "neckdowns", "width_out_of_rule", "unrouted", "skew", "coupled", "gap_min"):
        assert f'"{column}"' in source
    assert "GetState_InPolygon()" in source and '"return_path_plane_gap_crossings"' in source
    assert '"pcb.routing.quality" => PcbRoutingPathActions.Quality' in (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    assert "PcbRoutingQualityActions.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def test_context_takes_several_components_and_skips_the_ratsnest_when_not_asked():
    source = (PLUGIN / "PcbRoutingPathActions.cs").read_text(encoding="utf-8")
    assert '"components"' in source and 'components.UnionWith(JsonFields.Strings(parameters, "components"))' in source
    assert 'if (include.Contains("connections") || area is not null)' in source


def test_router_process_never_touches_a_reference_after_the_command():
    source = (PLUGIN / "PcbInteractiveRouteActions.cs").read_text(encoding="utf-8")
    assert "PcbAdvancedActions.SetSelection(board, context.Path, new HashSet<string>(StringComparer.Ordinal), originallySelected)" in source
    assert "PcbAdvancedActions.SetSelection(fresh, context.Path, originallySelected, null)" in source
    assert "value.SetState_Selected(false)" not in source       # no reference is touched after the command
    assert 'case "gloss" or "retrace" when JsonFields.String(parameters, "route_id") is null:' in source


def test_batch_default_via_size_applies_to_via_markers():
    from test_routing_paths import CONTEXT
    pieces, _ = rp.expand({"batch": "v", "defaults": {"via": {"diameter_mm": 0.6, "hole_mm": 0.3}},
                           "paths": [{"id": "a", "net": "SIG", "layer": "Top Layer",
                                      "points": [[0, 0], {"via": [1, 0], "layer": "Bottom Layer"}, [2, 0]]}]}, rp.Rules(CONTEXT))
    via = next(p for p in pieces if p["kind"] == "via")
    assert (via["diameter"], via["hole"]) == (0.6, 0.3)
    pieces, _ = rp.expand({"batch": "v", "paths": [{"id": "a", "net": "SIG", "layer": "Top Layer",
                                                     "points": [[0, 0], {"via": [1, 0], "layer": "Bottom Layer"}, [2, 0]]}]}, rp.Rules(CONTEXT))
    assert next(p for p in pieces if p["kind"] == "via")["diameter"] == 0.45      # the net's routing via rule


def test_obstacles_and_check_leave_pours_out_and_keep_area_nets():
    source = (PLUGIN / "PcbRoutingPathActions.cs").read_text(encoding="utf-8")
    assert "var routing = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);" in source
    assert "!routing.Contains(c.Net)" in source
    assert "if (!includePours && p.GetState_InPolygon())" in source
    assert 'JsonFields.Bool(parameters, "include_pours", false)' in source


class _ApplyBridge:
    def __init__(self, fail=None):
        self.calls, self.fail = [], fail

    def call(self, action, params):
        self.calls.append((action, params))
        if action == self.fail:
            raise RuntimeError("host down")
        repour = {"mode": params.get("repour"), "repoured_count": 1, "skipped": []} if params.get("repour") not in (None, "none") else None
        return {"result": {"output_sha256": "cd" * 32, "backup": "B", "changes": [{"op": "create"}], "violations": [], "nets": {"rows": []},
                           "repour": repour}}


def _plan(**extra):
    plan = {"schema": rp.PLAN_SCHEMA, "batch": "b", "managed_prefix": "route-b", "source": {"path": "C:\\w\\b.PcbDoc", "sha256": "ab" * 32},
            "counts": {"owned_before": 0}, "violation_count": 0, "include_pours": False, "pours_crossed": [],
            "routes": [{"id": "a/A/track1", "family": "track", "properties": {"net_name": "A"}}], **extra}
    plan["plan_sha256"] = rp.plan_hash(plan)
    return plan


@pytest.fixture
def same_hash(monkeypatch):
    from etch_for_altium import etch_daily

    class Stager:
        def __init__(self, *_):
            pass

        def remote_sha256(self, _path):
            return "ab" * 32
    monkeypatch.setattr(etch_daily, "Stager", Stager)
    monkeypatch.setattr(etch_daily, "load_settings", lambda: {})


def test_apply_repours_by_default_and_reads_rules_for_quality(same_hash):
    bridge = _ApplyBridge()
    out = rp.host_apply(bridge, _plan())
    actions = [a for a, _ in bridge.calls]
    # repour + DRC gate run inside the one native write (rollback on a regression); no whole-board repour-all
    assert actions == ["pcb.routing.topology.apply", "pcb.routing.quality"]
    write = bridge.calls[0][1]
    assert (write["repour"], write["drc"], write["drc_allowed_new"]) == ("touched", True, 0)
    assert bridge.calls[-1][1]["include_rules"] is True and out["repour"]["repoured_count"] == 1 and out["repoured"] is True


def test_apply_repour_modes_and_declared_violations(same_hash):
    for repour, mode in ((False, "none"), ("all", "all"), (True, "touched")):
        bridge = _ApplyBridge()
        rp.host_apply(bridge, _plan(include_pours=True), repour=repour)
        assert bridge.calls[0][1]["repour"] == mode
    with pytest.raises(rp.RouteError, match="touched, all or none"):
        rp.host_apply(_ApplyBridge(), _plan(), repour="some")
    bridge = _ApplyBridge()
    rp.host_apply(bridge, _plan(violation_count=2), allow_violations=True)
    assert bridge.calls[0][1]["drc_allowed_new"] == 2
    bridge = _ApplyBridge()
    rp.host_apply(bridge, _plan(), drc=False)
    assert bridge.calls[0][1]["drc"] is False


def test_apply_refusal_from_the_native_gate_propagates(same_hash):
    bridge = _ApplyBridge(fail="pcb.routing.topology.apply")
    with pytest.raises(RuntimeError):
        rp.host_apply(bridge, _plan())
    assert [a for a, _ in bridge.calls] == ["pcb.routing.topology.apply"]


def test_native_route_write_gates_drc_and_scopes_repour():
    source = (PLUGIN / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    assert '"repour", "drc", "drc_allowed_new"' in source and 'JsonFields.String(parameters, "repour", "none")' in source
    assert 'if (RouteApplyGuard.Refuses(delta, allowedNew))' in source and '"ROUTING_DRC_REGRESSION"' in source
    assert 'catch (Exception error) { Rollback(client, context.Path, backup, error, "PCB_ROUTING_TOPOLOGY_ROLLED_BACK"); throw; }' in source
    assert "RouteApplyGuard.PoursToRepour(" in source and "RepourPolygons(list)" in source


def test_native_route_drc_gate_compares_against_repoured_baseline():
    # A repour refreshes every pour it touches; a stale pour then shows rows the write did not cause (STITCH3: 2 vias,
    # 177 Clearance_Via_Inner rows on inner pours). The gate repours the predicted touched pours first, takes that DRC as
    # the baseline, and repours the same set again after the write.
    source = (PLUGIN / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    baseline = source.index('DrcRows(client, context.Path, "repoured-baseline")')
    assert source.index("TouchedPourIndexes(context, PlannedTouch(context, prefix, specs))") < baseline
    assert baseline < source.index("var nets = Nets(context.Board);", baseline)
    assert "RepourForRoutes(context, repourMode, written, baselinePours)" in source
    assert 'repourReceipt["baseline"] = baselineInfo' in source and '["stale_pour_rows"]' in source
    guard = (PLUGIN / "RouteApplyGuard.cs").read_text(encoding="utf-8")
    assert "internal static Copper? PlannedCopper(string? family, JsonElement props)" in guard


def test_apply_refuses_no_repour_with_no_drc_for_a_plan_checked_without_pours(same_hash):
    with pytest.raises(rp.RouteError, match="without poured copper"):
        rp.host_apply(_ApplyBridge(), _plan(), repour=False, drc=False)
    rp.host_apply(_ApplyBridge(), _plan(include_pours=True), repour=False, drc=False)


def test_apply_warns_about_crossed_polygons_that_do_not_repour(same_hash):
    crossed = [{"name": "GND_TOP", "net": "GND", "layer": "Top Layer", "poured": True, "shelved": False, "locked": True, "repours": False},
               {"name": "GND_BOT", "net": "GND", "layer": "Bottom Layer", "poured": True, "shelved": False, "locked": False, "repours": True}]
    out = rp.host_apply(_ApplyBridge(), _plan(pours_crossed=crossed))
    assert len(out["warnings"]) == 1 and "GND_TOP" in out["warnings"][0] and "locked" in out["warnings"][0]
    assert any(line.startswith("warning: polygon GND_TOP") for line in rp.apply_lines(out))


@pytest.mark.parametrize("step", ["pcb.routing.quality"])
def test_a_failure_after_the_write_keeps_backup_and_hash(same_hash, step):
    out = rp.host_apply(_ApplyBridge(fail=step), _plan())
    assert out["status"] == "applied" and out["backup"] == "B" and out["output_sha256"] == "cd" * 32
    assert out["post_write_errors"][0]["step"] == "quality"
    assert any("error after the write" in line for line in rp.apply_lines(out))


def test_drc_delta_tolerates_rows_without_a_rule():
    d = rp.drc_delta({"violations": []}, {"violations": [{"short_descriptor": "x"}, _row("A", "y")]})
    assert d["added_by_rule"] == {"": 1, "A": 1}


def test_via_size_needs_both_numbers():
    from test_routing_paths import CONTEXT
    spec = {"batch": "v", "paths": [{"id": "a", "net": "SIG", "layer": "Top Layer", "via": {"diameter_mm": 0.6},
                                     "points": [[0, 0], {"via": [1, 0], "layer": "Bottom Layer"}, [2, 0]]}]}
    _, notes = rp.expand(spec, rp.Rules(CONTEXT))
    assert any("only one of diameter_mm/hole_mm" in n for n in notes)
    spec["paths"][0]["via"] = {"diameter_mm": "0.6", "hole_mm": 0.3}
    with pytest.raises(rp.RouteError, match="numbers"):
        rp.expand(spec, rp.Rules(CONTEXT))


def test_review_fixes_in_the_host_sources():
    adv = (PLUGIN / "PcbAdvancedActions.cs").read_text(encoding="utf-8")
    assert "var want = hasId && choose.Contains(id);" in adv and "selectedNow && hasId" in adv
    topo = (PLUGIN / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    assert "if (owned.Length > 1)" in topo
    quality = (PLUGIN / "PcbRoutingQualityActions.cs").read_text(encoding="utf-8")
    assert "var segs = all.Where(s => s.Length > 0).ToList();" in quality and "area is null ? ManhattanTree(" in quality
    check = (PLUGIN / "PcbRoutingPathActions.cs").read_text(encoding="utf-8")
    assert "pours_crossed = poursCrossed" in check


def test_native_stale_pour_rows_refuse_unless_opted_in():
    # STITCH4 ruling: when the repoured baseline shows stale pour rows the apply refuses and rolls back with a coded error
    # naming the count, unless allow_stale_pour_rows=true; one shared helper for the route and the teardrop apply.
    guard = (PLUGIN / "RouteApplyGuard.cs").read_text(encoding="utf-8")
    assert "internal static string? StalePourRefusal(int staleRows, bool allowed)" in guard
    source = (PLUGIN / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    assert "static void RefuseStalePourRows(int staleRows, bool allowed, object detail)" in source and '"STALE_POUR_DRC_ROWS"' in source
    assert "RouteApplyGuard.StalePourRefusal(staleRows, allowed)" in source
    route = source[source.index('"pcb.routing.topology.apply params"'):source.index('"PCB_ROUTING_TOPOLOGY_ROLLED_BACK"')]
    assert '"allow_stale_pour_rows"' in route and 'JsonFields.Bool(parameters, "allow_stale_pour_rows", false)' in route
    assert route.index("RefuseStalePourRows(stale.Added.Count, allowStale,") > route.index('"repoured-baseline"')
    assert route.index("RefuseStalePourRows(") < route.index("var nets = Nets(context.Board);")   # inside the try, before any write


def test_route_apply_passes_the_stale_pour_opt_in_only_when_set(same_hash):
    bridge = _ApplyBridge()
    rp.host_apply(bridge, _plan(), allow_stale_pour_rows=True)
    assert bridge.calls[0][1]["allow_stale_pour_rows"] is True
    bridge = _ApplyBridge()
    rp.host_apply(bridge, _plan())
    assert "allow_stale_pour_rows" not in bridge.calls[0][1]
