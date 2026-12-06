import copy
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_design, etch_views
from etch_for_altium.etch_views import Filters, ViewError, render

FIXTURES = Path(__file__).parent / "fixtures"
EXPORT = FIXTURES / "design-export-views.json"


@pytest.fixture()
def document() -> dict:
    return json.loads(EXPORT.read_text())


def test_netlist_text_one_line_per_net(document):
    assert render(document, "netlist").splitlines() == [
        "GND (3): C1-2 J1-2 U1-2",
        "I2C_SDA (4): J1-3 R1-1 R2-1 U1-3",
        "VCC (4): C1-1 J1-1 R1-2 U1-1",
    ]


def test_netlist_filters(document):
    assert render(document, "netlist", filters=Filters(net="i2c*")).splitlines() == ["I2C_SDA (4): J1-3 R1-1 R2-1 U1-3"]
    assert render(document, "netlist", filters=Filters(fitted_only=True, net="I2C_SDA")) == "I2C_SDA (3): J1-3 R1-1 U1-3"
    assert [line.split(" ")[0] for line in render(document, "netlist", filters=Filters(part="C*")).splitlines()] == ["GND", "VCC"]
    assert [line.split(" ")[0] for line in render(document, "netlist", filters=Filters(sheet="mcu*")).splitlines()] == ["GND", "I2C_SDA", "VCC"]
    rows = json.loads(render(document, "netlist", fmt="json"))
    assert rows[0] == {"net": "GND", "pin_count": 3, "pins": ["C1-2", "J1-2", "U1-2"]}


def test_parts_table_resolves_value_and_part_number(document):
    rows = {row["designator"]: row for row in json.loads(render(document, "parts", fmt="json"))}
    assert rows["U1"] == {"designator": "U1", "value": "STM32G0", "part_number": "STM32G030F6P6", "fitted": True,
                          "footprint": "TSSOP20", "sheet": "MCU.SchDoc"}
    assert rows["R2"]["value"] == "0R" and rows["R2"]["fitted"] is False          # "=Value" resolved
    assert rows["R1"]["part_number"] == "RC0402FR-0710KL"
    assert rows["J1"]["part_number"] == ""
    text = render(document, "parts").splitlines()
    assert text[0].split() == ["designator", "value", "part_number", "fitted", "sheet", "footprint"]
    assert text[1].split() == ["C1", "100nF", "GRM155R71C104KA88D", "yes", "Power.SchDoc", "C0402"]
    tsv = render(document, "parts", fmt="tsv", filters=Filters(fitted_only=True, sheet="MCU.SchDoc")).splitlines()
    assert tsv == ["designator\tvalue\tpart_number\tfitted\tsheet\tfootprint",
                   "R1\t10k\tRC0402FR-0710KL\tyes\tMCU.SchDoc\tR0402",
                   "U1\tSTM32G0\tSTM32G030F6P6\tyes\tMCU.SchDoc\tTSSOP20"]
    assert [row["designator"] for row in json.loads(render(document, "parts", fmt="json", filters=Filters(net="GND")))] == ["C1", "J1", "U1"]


def test_parts_without_sheet_data_omit_the_column(document):
    for component in document["components"].values():
        component.pop("sheet")
    assert "sheet" not in render(document, "parts").splitlines()[0].split()
    with pytest.raises(ViewError, match="no sheet"):
        render(document, "parts", filters=Filters(sheet="MCU*"))


def test_placement_and_stackup(document):
    assert render(document, "placement", fmt="tsv").splitlines() == [
        "designator\tx_mm\ty_mm\trotation_deg\tside",
        "C1\t10\t13\t0\tbottom", "J1\t40\t10\t180\ttop", "R1\t12\t10\t90\ttop", "U1\t10\t10\t0\ttop"]   # R2 is not placed
    assert render(document, "stackup", fmt="tsv").splitlines() == [
        "layer\tcopper_thickness_mm\tdielectric\tthickness_mm\tdielectric_constant", "Top Layer\t0.035\tFR-4\t1.5\t4.2", "Bottom Layer\t0.035\t-\t-\t-"]


def test_part_card(document):
    card = json.loads(render(document, "part", target="u1", fmt="json"))
    assert card["designator"] == "U1" and card["datasheet"] == "https://example.com/stm32g030.pdf"
    # an export without coordinate_frame (before 1.2.0) is absolute; without pin_names every name is ""
    assert card["placement"] == {"x_mm": 10.0, "y_mm": 10.0, "rotation_deg": 0, "side": "top", "frame": "absolute"}
    assert card["pins"] == [{"pin": "1", "name": "", "net": "VCC"}, {"pin": "2", "name": "", "net": "GND"},
                            {"pin": "3", "name": "", "net": "I2C_SDA"}]
    assert "sheet_position" not in card
    text = render(document, "part", target="U1")
    assert text.splitlines()[0] == "U1  STM32G0"
    assert "part number: STM32G030F6P6" in text and "sheet: MCU.SchDoc" in text
    assert "board: x 10 mm, y 10 mm, rot 0 deg, top" in text
    assert "pins: 3 on nets of 4" in text and "  3  -  I2C_SDA" in text
    assert "coordinates: absolute" in text and "sheet position" not in text
    assert "not placed" in render(document, "part", target="R2")
    with pytest.raises(ViewError, match="no component"):
        render(document, "part", target="U99")


def test_net_card_follows_two_pin_parts(document):
    card = json.loads(render(document, "net", target="i2c_sda", fmt="json"))
    rows = {row["pin"]: row for row in card["pins"]}
    assert card["net"] == "I2C_SDA" and card["pin_count"] == 4
    assert rows["R1-1"]["other_pin"] == "R1-2" and rows["R1-1"]["other_net"] == "VCC"
    assert rows["R2-1"]["other_net"] is None                                        # other pin unconnected
    assert "other_net" not in rows["U1-3"] and "other_net" not in rows["J1-3"]
    text = render(document, "net", target="I2C_SDA")
    assert "  R1-1  10k  -> R1-2 on VCC" in text and "  R2-1  0R  -> other pin unconnected" in text
    with pytest.raises(ViewError, match="similar: I2C_SDA"):
        render(document, "net", target="SDA")


def test_near_uses_centre_distance(document):
    result = json.loads(render(document, "near", target="U1", within=5, fmt="json"))
    assert [(row["designator"], row["centre_distance_mm"]) for row in result["parts"]] == [("R1", 2.0), ("C1", 3.0)]
    text = render(document, "near", target="U1", within=5)
    assert "centre distance <= 5 mm" in text.splitlines()[0]
    assert render(document, "near", target="U1", within=50, filters=Filters(part="J*"), fmt="tsv").splitlines()[1].startswith("J1\t30")
    with pytest.raises(ViewError, match="--within"):
        render(document, "near", target="U1")
    with pytest.raises(ViewError, match="no board placement"):
        render(document, "near", target="R2", within=5)


def test_render_rejects_bad_requests(document):
    with pytest.raises(ViewError, match="unknown view"):
        render(document, "bom")
    with pytest.raises(ViewError, match="needs a designator"):
        render(document, "part")
    with pytest.raises(ViewError, match="not an etch export"):
        render({"state": {}}, "netlist")


def test_part_card_pin_names_sheet_position_and_board_frame(document):
    document["components"]["U1"]["pin_names"] = {"1": "VDD", "3": "PA12"}
    document["components"]["U1"]["sheet_position"] = {"sheet": "MCU.SchDoc", "x_mils": 1200.0, "y_mils": 800.0,
                                                      "zone": "B3", "zone_reason": None}
    document["board"]["coordinate_frame"] = "board-origin"
    document["board"]["origin_mm"] = [100.0, 50.5]
    card = json.loads(render(document, "part", target="U1", fmt="json"))
    assert card["pins"][0] == {"pin": "1", "name": "VDD", "net": "VCC"} and card["pins"][1]["name"] == ""
    assert card["sheet_position"]["zone"] == "B3"
    assert card["placement"]["frame"] == "board-origin" and card["placement"]["origin_mm"] == [100.0, 50.5]
    text = render(document, "part", target="U1")
    assert "sheet position: MCU.SchDoc x 1200 mil, y 800 mil, zone B3" in text
    assert "coordinates: board origin (abs origin 100, 50.5 mm)" in text
    assert "  1  VDD  VCC" in text and "  2  -  GND" in text
    assert render(document, "part", target="U1", fmt="tsv").splitlines()[:2] == ["pin\tnet\tname", "1\tVCC\tVDD"]
    placement = render(document, "placement").splitlines()
    assert placement[0] == "coordinates: board origin (abs origin 100, 50.5 mm)" and placement[1].startswith("designator")
    document["components"]["U1"]["sheet_position"] = {"sheet": "MCU.SchDoc", "x_mils": 10.5, "y_mils": 20.0,
                                                      "zone": None, "zone_reason": "sheet has no zones"}
    assert "x 10.5 mil, y 20 mil, no zone (sheet has no zones)" in render(document, "part", target="U1")


def test_no_bookkeeping_fields_in_views(document):
    for kind, target in (("netlist", None), ("parts", None), ("placement", None), ("stackup", None), ("part", "U1"), ("net", "VCC")):
        text = render(document, kind, target=target, fmt="json")
        assert "content_sha256" not in text and "elapsed" not in text and "locked" not in text


def test_split_operands_any_order():
    assert etch_views.split_operands(["a/b.PrjPcb", "U500"]) == ("a/b.PrjPcb", "U500")
    assert etch_views.split_operands(["U500", "x.json"]) == ("x.json", "U500")
    with pytest.raises(ViewError):
        etch_views.split_operands(["a.PrjPcb", "U1", "U2"])


def test_cli_view_from_saved_export(capsys):
    assert etch_cli.main(["view", "part", str(EXPORT), "R1"]) == 0
    assert capsys.readouterr().out.splitlines()[0] == "R1  10k"
    assert etch_cli.main(["view", "netlist", str(EXPORT), "--net", "GND", "--format", "tsv"]) == 0
    assert capsys.readouterr().out.splitlines() == ["net\tpin_count\tpins", "GND\t3\tC1-2 J1-2 U1-2"]
    assert etch_cli.main(["view", "net", str(EXPORT), "NOPE"]) == 2
    assert "VIEW_VIEWERROR" in capsys.readouterr().err


def test_normalize_records_owning_sheet():
    state = json.loads((FIXTURES / "design-state-sample.json").read_text())
    values = state["state"]["scope_values"]
    bom = next(value for key, value in values.items() if key.startswith("bom-variants"))
    without = etch_design.normalize(copy.deepcopy(state))
    assert all("sheet" not in component for component in without["components"].values())
    bom["parts"][0]["sourcePath"] = "C:\\Etch\\work\\slot\\Sheets\\Power.SchDoc"
    designator = bom["parts"][0]["designator"]
    assert etch_design.normalize(state)["components"][designator]["sheet"] == "Power.SchDoc"
