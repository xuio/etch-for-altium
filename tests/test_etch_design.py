import copy
import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_design

SAMPLE = Path(__file__).parent / "fixtures" / "design-state-sample.json"


@pytest.fixture()
def state() -> dict:
    return json.loads(SAMPLE.read_text())


def _values(state: dict) -> dict:
    return state["state"]["scope_values"]


def _geometry(state: dict) -> dict:
    return next(value for key, value in _values(state).items() if key.startswith("pcb-geometry-placement"))


def test_normalize_components_nets_board(state):
    document = etch_design.normalize(state)
    assert document["schema"] == etch_design.SCHEMA
    assert document["project"]["name"] == "NODEMCU_ESP12.PrjPCB"
    assert document["project"]["parameters"] == {"Revision": "A"}
    c1 = document["components"]["C1"]
    assert c1["comment"] == "100uF TAJB107M006RNJ"
    assert c1["footprint"] == "SMT_C_Tantalum_B"
    assert "Comment" not in c1["parameters"]                      # standard fields are not user parameters
    assert c1["placement"] == {"x_mm": 70.611, "y_mm": 73.7445, "rotation_deg": 270, "side": "top", "locked": True,
                               "height_mm": 2.1}
    assert document["nets"]["XO"] == ["C4.1", "U2.8", "X1.1"]
    board = document["board"]
    assert board["file"] == "B.PcbDoc"                            # host slot paths are dropped
    assert board["stackup"][0]["name"] == "Top Layer" and board["stackup"][0]["dielectric"]["material"] == "FR-4"
    assert [list(segment) for segment in board["outline"]] == [["line"], ["line"], ["arc"]]
    assert board["drill_pairs"] == [{"start": "Top Layer", "stop": "Bottom Layer", "kind": "regular", "backdrill": False}]
    assert sum(line["quantity"] for line in document["bom"]) == len(document["components"])
    assert etch_design.normalize(state)["content_sha256"] == document["content_sha256"]
    assert document["components"]["U2"]["pin_names"] == {"1": "GND", "8": "XO"}   # F4: pin names per component
    assert board["coordinate_frame"] == "absolute" and "origin_mm" not in board   # the sample reports no origin
    assert "sheet_position" not in c1


def test_normalize_board_origin_frame_and_sheet_position(state):
    absolute = etch_design.normalize(state)
    _geometry(state)["advanced"]["board_origin_nm"] = [10_000_000, 20_000_500]
    schematic = next(value for key, value in _values(state).items() if key.startswith("schematic-connectivity"))
    schematic["connectivity"]["parts"][0]["sheet_location"] = {"sheet": "C:\\W\\Power.SchDoc", "x_mils": 1200.04,
                                                               "y_mils": 799.96, "zone": "B3", "zone_reason": None}
    document = etch_design.normalize(state)
    board = document["board"]
    assert board["coordinate_frame"] == "board-origin" and board["origin_mm"] == [10.0, 20.0005]
    c1 = document["components"]["C1"]
    assert c1["placement"]["x_mm"] == round(absolute["components"]["C1"]["placement"]["x_mm"] - 10.0, 4)
    assert c1["placement"]["y_mm"] == round(absolute["components"]["C1"]["placement"]["y_mm"] - 20.0005, 4)
    (x, y), _end = board["outline"][0]["line"]
    (ax, ay), _ = absolute["board"]["outline"][0]["line"]
    assert (x, y) == (round(ax - 10.0, 4), round(ay - 20.0005, 4))   # outline in the same frame as placement
    assert c1["sheet_position"] == {"sheet": "Power.SchDoc", "x_mils": 1200.0, "y_mils": 800.0, "zone": "B3",
                                    "zone_reason": None}
    _geometry(state)["advanced"].pop("board_origin_nm")
    _geometry(state)["routing"] = {"board_origin_nm": [10_000_000, 20_000_500]}   # routing carries it too
    assert etch_design.normalize(state)["board"]["origin_mm"] == [10.0, 20.0005]


def test_diff_reports_parts_moves_nets_and_bom(state):
    before = etch_design.normalize(state)
    changed = copy.deepcopy(state)
    values = _values(changed)
    next(part for part in values["bom-variants"]["parts"] if part["designator"] == "C1")["parameters"]["Comment"] = "47uF"
    next(row for row in _geometry(changed)["rooms"]["components"] if row["designator"] == "R1")["x_nm"] += 2_500_000
    values["schematic-connectivity"]["connectivity"]["nets"][0]["pins"].pop()
    _geometry(changed)["board"]["rules"].pop()
    changes = etch_design.diff(before, etch_design.normalize(changed))
    assert not changes["identical"]
    assert changes["components_changed"][0]["designator"] == "C1"
    assert changes["components_changed"][0]["changes"]["comment"] == {"before": "100uF TAJB107M006RNJ", "after": "47uF"}
    assert [(row["designator"], row["distance_mm"]) for row in changes["components_moved"]] == [("R1", 2.5)]
    assert len(changes["nets_changed"]) == 1 and changes["nets_changed"][0]["pins_removed"]
    assert changes["board_changed"] == ["rules"]
    assert {row["comment"] for row in changes["bom_changed"]} == {"100uF TAJB107M006RNJ", "47uF"}
    text = "\n".join(etch_design.format_diff(changes))
    assert "C1: comment" in text and "R1: 2.5 mm" in text and "board changed: rules" in text


def test_diff_identical(state):
    document = etch_design.normalize(state)
    assert etch_design.format_diff(etch_design.diff(document, document)) == ["no design changes"]


def test_checkout_writes_project_at_revision(tmp_path):
    repo = tmp_path / "repo"
    board = repo / "altium" / "board"
    board.mkdir(parents=True)
    subprocess.run(["git", "init", "-q"], cwd=repo, check=True)
    (board / "B.PrjPcb").write_text("v1")
    (board / "B.SchDoc").write_text("sheet v1")
    git = ["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false"]
    subprocess.run(git + ["add", "."], cwd=repo, check=True)
    subprocess.run(git + ["commit", "-qm", "one"], cwd=repo, check=True)
    (board / "B.SchDoc").write_text("sheet v2")
    copy_path = etch_design.checkout(board / "B.PrjPcb", "HEAD", tmp_path / "cache")
    assert copy_path.name == "B.PrjPcb"
    assert (copy_path.parent / "B.SchDoc").read_text() == "sheet v1"
    assert etch_design.checkout(board / "B.PrjPcb", "HEAD", tmp_path / "cache") == copy_path
    with pytest.raises(subprocess.CalledProcessError):
        etch_design.checkout(board / "B.PrjPcb", "nope", tmp_path / "cache")
