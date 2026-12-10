"""pcb.via_types plan create matching (VIA-TYPE-NAME-MATCH): a requested via type is compared with the board's
existing drill pairs by the board's own layer names, in either layer order. Before the fix a request for
TopLayer -> BottomLayer on a board that already had the regular "Top Layer" -> "Bottom Layer" type planned a create
keyed "BottomLayer~TopLayer" that could never read back. The decision is ViaTypePlanCore.Creates (driven through
ProviderDataCli, with the board's name lookup given as --layer alias=board-name); the wiring is a source assertion."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
HOLES = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbHoleActions.cs").read_text()
BOARD = ["TopLayer=Top Layer", "BottomLayer=Bottom Layer", "MidLayer1=Mid-Layer 1"]


def _creates(existing: list[str], requested: list[str], layers: list[str] = BOARD) -> list[dict]:
    args = ["dotnet", str(ensure_cli()), "via-type-creates"]
    for flag, values in (("--existing", existing), ("--requested", requested), ("--layer", layers)):
        for value in values:
            args += [flag, value]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)["creates"]


def test_an_existing_regular_type_given_by_its_short_names_plans_no_create():
    assert _creates(["Top Layer|Bottom Layer|regular"], ["TopLayer|BottomLayer|regular"]) == []


def test_the_span_matches_in_either_layer_order_and_case():
    assert _creates(["Top Layer|Bottom Layer|regular"], ["bottomlayer|TOPLAYER|regular", "Bottom Layer|top layer|Regular"]) == []


def test_a_new_kind_or_span_is_created_with_the_board_names_once():
    creates = _creates(["Top Layer|Bottom Layer|regular"],
                       ["TopLayer|BottomLayer|microvia", "BottomLayer|TopLayer|microvia", "TopLayer|MidLayer1|regular"])
    assert creates == [
        {"start_layer": "Top Layer", "stop_layer": "Bottom Layer", "kind": "microvia", "key": "Bottom Layer~Top Layer"},
        {"start_layer": "Top Layer", "stop_layer": "Mid-Layer 1", "kind": "regular", "key": "Mid-Layer 1~Top Layer"},
    ]


def test_compute_via_types_uses_the_core_with_the_board_layer_names():
    start = HOLES.index("static Plan ComputeViaTypes(")
    body = HOLES[start:HOLES.index("\n    }\n", start)]
    assert "ViaTypePlanCore.Creates(" in body
    assert "RoomActions.StackLayerName(board," in body
    assert "typeKeys" not in body
