"""Netlist editing in pcb.connectivity: merge-nets, remove-net, remove-empty-nets and assign-copper-nets (netlist from
connected copper). The flood is CopperNetFloodCore, checked here on values through ProviderDataCli; the operation wiring
is checked on the source."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from test_copper_inspect import CLI

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/ConnectivityActions.cs").read_text(encoding="utf-8")


def flood(tmp_path: Path, shapes: list[dict], only: list[str] | None = None) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "flood.json"
    document: dict = {"shapes": shapes}
    if only is not None:
        document["only"] = only
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "copper-net-flood", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def track(id: str, x1, y1, x2, y2, layer=1, net=None, hw=5):
    return {"id": id, "kind": "track", "layer": layer, "net": net, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "hw": hw}


def pad(id: str, x1, y1, x2, y2, net, layer=1, multi=False):
    return {"id": id, "kind": "pad", "layer": layer, "multi": multi, "net": net, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "rect": True}


def via(id: str, x, y, net=None, size=20):
    return {"id": id, "kind": "via", "layer": 74, "multi": True, "net": net, "x1": x, "y1": y, "x2": x, "y2": y, "hw": size / 2}


def test_free_copper_takes_the_net_through_a_chain_across_layers(tmp_path: Path) -> None:
    shapes = [
        pad("P1", 0, 0, 20, 20, "GND"),
        track("T1", 10, 10, 100, 10),                   # starts inside the pad
        via("V1", 100, 10),                             # at the track end
        track("T2", 100, 10, 100, 200, layer=32),       # bottom layer, joined by the via
        track("T3", 500, 500, 600, 500),                # touches nothing
    ]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["T1", "GND"], ["T2", "GND"], ["V1", "GND"]]
    assert out["conflicts"] == [] and out["free_unreached"] == 1


def test_free_copper_between_two_nets_is_a_conflict_and_stays_free(tmp_path: Path) -> None:
    shapes = [pad("A", 0, 0, 20, 20, "N1"), pad("B", 200, 0, 220, 20, "N2"), track("T", 10, 10, 210, 10)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [] and out["conflicts"] == [{"ids": ["T"], "nets": ["N1", "N2"]}]


def test_touching_netted_copper_never_joins_two_nets(tmp_path: Path) -> None:
    shapes = [track("A", 0, 0, 100, 0, net="N1"), track("B", 50, -50, 50, 50, net="N2"), track("F", 100, 0, 200, 0)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["F", "N1"]] and out["conflicts"] == []


def test_other_layer_and_crossing_segments(tmp_path: Path) -> None:
    shapes = [track("A", 0, 0, 100, 100, net="N1"), track("X", 0, 100, 100, 0), track("Y", 0, 100, 100, 0, layer=2)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["X", "N1"]] and out["free_unreached"] == 1


def test_nets_filter_limits_the_assignments(tmp_path: Path) -> None:
    shapes = [pad("A", 0, 0, 20, 20, "N1"), track("T1", 10, 10, 50, 10), pad("B", 300, 0, 320, 20, "N2"), track("T2", 310, 10, 350, 10)]
    out = flood(tmp_path, shapes, only=["N2"])
    assert out["assignments"] == [["T2", "N2"]]


def test_arc_chords_share_one_id(tmp_path: Path) -> None:
    shapes = [pad("A", 0, 0, 20, 20, "N1"), track("ARC", 10, 10, 60, 10), track("ARC", 60, 10, 60, 60), track("T", 60, 60, 60, 100)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["ARC", "N1"], ["T", "N1"]]


@pytest.mark.parametrize("kind", ["merge-nets", "remove-net", "remove-empty-nets", "assign-copper-nets"])
def test_operation_is_validated_targeted_applied_and_read_back(kind: str) -> None:
    assert SOURCE.count(f'"{kind}"') >= 3, kind


def test_whole_board_operations_run_alone_and_bind_their_effects_into_the_plan() -> None:
    assert "CONNECTIVITY_OPERATION_MUST_RUN_ALONE" in SOURCE
    assert "operations = values,\n            effects\n" in SOURCE
    assert 'wrapper.GetProperty("plan").GetProperty("effects")' in SOURCE


def test_remove_net_refuses_a_net_with_members() -> None:
    assert '"NET_NOT_EMPTY"' in SOURCE


def test_merge_target_is_the_kept_net_not_the_from_list() -> None:
    # "from" is an array for merge-nets: reading it as a string failed the apply after the mutation (rolled back live).
    assert 'JsonFields.String(op, "into") ?? JsonFields.String(op, "from")' in SOURCE
