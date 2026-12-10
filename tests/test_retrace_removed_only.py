"""Source assertions for R10-RETRACE-FIX1: a gloss/retrace that only removes etch-owned copper on the requested nets
is applied (created 0), a router command that changes nothing is ROUTER_NO_EFFECT, removed copper that is not owned
or off-net is still refused, the result reports split ownership indices, and pcb.maintenance.run gloss-selected
takes managed_prefix + nets (or refuses an id-less selection with a hint to pcb.routing.process.apply)."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
ROUTE = (PLUGIN / "PcbInteractiveRouteActions.cs").read_text()
ADVANCED = (PLUGIN / "PcbAdvancedActions.cs").read_text()


def _body(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


RUN = _body(ROUTE, "internal static object Run(", "catch (Exception error)")
MAINTAIN = _body(ADVANCED, "internal static object Maintain(", "var root = Path.Combine(")


def test_no_change_at_all_is_router_no_effect():
    assert 'throw new ApiException(422, "ROUTER_NO_EFFECT"' in RUN
    assert "created.Count == 0 && removed.Count == 0" in RUN
    # checked before the created-only guard
    assert RUN.index('"ROUTER_NO_EFFECT"') < RUN.index('"ROUTER_CREATED_NO_COPPER"')


def test_removed_only_gloss_or_retrace_is_applied_when_every_removed_item_is_owned_on_requested_nets():
    assert 'operation is "gloss" or "retrace"' in RUN
    assert "removedOnly" in RUN
    owned = _body(RUN, "var removedOnly", ";")
    assert "removed.All(" in owned
    assert "routedNets.Contains(r.Net" in owned
    assert "PcbTopologyActions.OwnershipNamespace(prefix)" in owned and "r.Union != 0" in owned
    # the created-only guard still refuses everything else (activeroute/fanout, foreign or off-net removals)
    assert "if (created.Count == 0 && !removedOnly)" in RUN
    assert 'status = "applied"' in ROUTE


def test_result_reports_split_indices_from_the_readback():
    assert "split_indices" in RUN
    split = _body(RUN, "var splitIndices", ";")
    assert "readback.Values" in split and "previouslyOwned" in split


def test_router_no_effect_is_registered():
    errors = (ROOT / "src/etch_for_altium/etch_errors.py").read_text()
    assert '"ROUTER_NO_EFFECT"' in errors
    assert "`ROUTER_NO_EFFECT`" in (ROOT / "docs/ERROR-CODES.md").read_text()
    params = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]
    assert params["pcb.routing.process.apply"]["errors"]["ROUTER_NO_EFFECT"] == 422


def test_gloss_selected_takes_managed_prefix_and_nets():
    for field in ('"managed_prefix"', '"nets"', '"id"'):
        assert field in _body(MAINTAIN, "JsonFields.Only(", ");")
    assert "PcbInteractiveRouteActions.Run(client" in MAINTAIN
    assert MAINTAIN.index("PcbInteractiveRouteActions.Run(client") < MAINTAIN.index("MaintenanceSelection.Needed(")
    params = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]["pcb.maintenance.run"]["params"]
    assert {"managed_prefix", "nets", "id"} <= set(params)


def test_id_less_gloss_selection_is_refused_with_a_hint():
    assert MAINTAIN.count("GlossHint") >= 2  # used for SELECTION_REQUIRED and PCB_PRIMITIVE_NOT_FOUND
    hint = _body(ADVANCED, "GlossHint =", ";")
    assert "pcb.routing.process.apply" in hint and "managed_prefix" in hint and "UniqueId" in hint
