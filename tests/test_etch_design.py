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
    assert document["nets"]["XO"] == ["C4-1", "U2-8", "X1-1"]   # Altium's pin reference
    board = document["board"]
    assert board["file"] == "B.PcbDoc"                            # host slot paths are dropped
    assert board["stackup"][0]["name"] == "Top Layer" and board["stackup"][0]["dielectric"]["material"] == "FR-4"
    assert [list(segment) for segment in board["outline"]] == [["line"], ["line"], ["arc"]]
    assert board["drill_pairs"] == [{"start_layer": "Top Layer", "stop_layer": "Bottom Layer", "kind": "regular", "backdrill": False}]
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
    assert c1["sheet_position"] == {"sheet": "Power.SchDoc", "x_mil": 1200.0, "y_mil": 800.0, "zone": "B3",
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


def test_diff_identical_when_only_an_uncompared_field_differs(state):
    """A sheet zone depends on whether the sheet is open in Altium: the export hash moves, the design does not."""
    document = etch_design.normalize(state)
    other = copy.deepcopy(document)
    other["components"]["C1"]["sheet_position"] = {"sheet": "Power.SchDoc", "x_mil": 1200.0, "y_mil": 800.0,
                                                   "zone": None, "zone_reason": "sheet not open in Altium"}
    other["content_sha256"] = "0" * 64
    changes = etch_design.diff(document, other)
    assert changes["identical"] and changes["note"]
    assert etch_design.format_diff(changes) == ["no design changes"]
    assert "note" not in etch_design.diff(document, document)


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


def test_pins_use_altium_reference_and_older_exports_upgrade():
    assert etch_design.pin_ref("R1", "1") == "R1-1"
    assert etch_design.split_pin("R1-1") == etch_design.split_pin("R1.1") == ("R1", "1")
    assert etch_design.split_pin("U1--") == ("U1", "-") and etch_design.split_pin("J-USB1-3") == ("J-USB1", "3")
    old = {"schema": etch_design.SCHEMA, "version": "1.3.0", "project": {}, "nets": {"GND": ["C1.2", "U1.10"]},
           "components": {"U1": {"sheet_position": {"sheet": "A.SchDoc", "x_mils": 100.0, "y_mils": 200.0}}},
           "board": {"stackup": [{"name": "Top Layer", "copper_mm": 0.035,
                                  "dielectric": {"material": "FR-4", "height_mm": 1.5, "er": 4.2}}],
                     "rules": [{"name": "Clearance", "kind": 0}, {"name": "Odd", "kind": 99}],
                     "drill_pairs": [{"start": "Top Layer", "stop": "Bottom Layer", "kind": "regular", "backdrill": False}]},
           "bom": []}
    old["content_sha256"] = "x"
    new = etch_design.upgrade(old)
    assert new["version"] == etch_design.VERSION and new["nets"]["GND"] == ["C1-2", "U1-10"]
    assert new["components"]["U1"]["sheet_position"] == {"sheet": "A.SchDoc", "x_mil": 100.0, "y_mil": 200.0}
    assert new["board"]["stackup"][0] == {"name": "Top Layer", "copper_thickness_mm": 0.035,
                                          "dielectric": {"material": "FR-4", "thickness_mm": 1.5, "dielectric_constant": 4.2}}
    assert sorted(str(rule["kind"]) for rule in new["board"]["rules"]) == ["99", "Clearance"]
    assert new["board"]["drill_pairs"][0]["start_layer"] == "Top Layer" and new["content_sha256"] != "x"
    assert etch_design.upgrade(new) is new
    changes = etch_design.diff(old, new)            # the same design in two versions: nothing changed
    assert changes["identical"] and not changes["nets_changed"] and changes["board_changed"] == []


def test_pin_filters_accept_both_spellings():
    from etch_for_altium import etch_views
    document = json.loads((Path(__file__).parent / "fixtures" / "design-export-views.json").read_text(encoding="utf-8"))
    for spelling in ("R1-1", "R1.1"):
        by_net = etch_views.render(document, "netlist", filters=etch_views.Filters(net=spelling))
        assert by_net.startswith("I2C_SDA (4): ") and "R1-1" in by_net
        assert "R1" in etch_views.render(document, "parts", filters=etch_views.Filters(part=spelling))
