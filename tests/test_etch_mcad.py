import copy
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_board, etch_mcad

SAMPLE = Path(__file__).parent / "fixtures" / "mcad-native-sample.json"


@pytest.fixture()
def native() -> dict:
    return json.loads(SAMPLE.read_text())


def test_exchange_frame_and_sections(native):
    exchange = etch_mcad.to_exchange(native, "B.PcbDoc")
    assert exchange["schema"] == etch_mcad.SCHEMA and exchange["units"] == "mm"
    outline = exchange["board"]["outline"]
    assert [segment["type"] for segment in outline] == ["line", "arc"] * 4
    arc = outline[1]
    assert arc["radius"] == pytest.approx(2.0, abs=1e-5)
    assert arc["end"] == pytest.approx([15.35, -32.9], abs=1e-5)      # the other arc endpoint, for chaining
    assert {(row["id"], row["owner"]) for row in exchange["holes"] if row["owner"] == "mcad"} == {("MH1", "mcad")}
    assert [row["id"] for row in exchange["cutouts"]] == ["SLOT1"]
    lid = next(row for row in exchange["keepouts"] if row["owner"] == "mcad")
    assert lid["id"] == "LID" and len(lid["polygon"]) == 4
    assert {"arc", "line"} <= {key for row in exchange["keepouts"] for key in row}
    r15 = next(row for row in exchange["components"] if row["designator"] == "R15")
    assert r15["bounds"][3] - r15["bounds"][1] < 1.0                 # footprint extent, not designator text


def test_round_trip_is_a_no_op(native):
    exchange = etch_mcad.to_exchange(native, "B.PcbDoc")
    params = etch_mcad.to_native(exchange, native["origin_nm"])
    current = etch_mcad.to_native(etch_mcad.to_exchange(native, ""), native["origin_nm"], ("cutouts", "holes", "keepouts"))
    for section in ("cutouts", "holes", "keepouts"):
        assert etch_board.same(etch_mcad._by_id(params[section]), etch_mcad._by_id(current[section]))
    assert etch_mcad._same_outline(params["outline"], native["outline"])
    # ECAD-owned rows never come back as writes
    assert all(row["id"] != "" for row in params["cutouts"] + params["holes"] + params["keepouts"])
    assert [row["id"] for row in params["holes"]] == ["MH1"]


def test_import_frame_offsets_by_origin(native):
    exchange = {"schema": etch_mcad.SCHEMA, "units": "mm",
                "holes": [{"id": "M3", "at": [1.5, -2.0], "diameter": 3.2, "plated": True, "pad_diameter": 6.0}]}
    params = etch_mcad.to_native(exchange, [1_000_000, 2_000_000])
    assert params == {"holes": [{"id": "M3", "at_nm": [2_500_000, 0], "hole_nm": 3_200_000, "pad_nm": 6_000_000, "plated": True}]}


def test_absent_sections_are_left_alone():
    params = etch_mcad.to_native({"schema": etch_mcad.SCHEMA, "cutouts": []}, [0, 0])
    assert params == {"cutouts": []}                                   # present but empty: remove mcad cutouts


def test_rejects_other_files():
    with pytest.raises(ValueError):
        etch_mcad.to_native({"schema": "something-else"}, [0, 0])
    bad = {"schema": etch_mcad.SCHEMA, "board": {"outline": [{"type": "spline", "start": [0, 0]}]}}
    with pytest.raises(ValueError, match="line or arc"):
        etch_mcad.to_native(copy.deepcopy(bad), [0, 0])


def test_height_zones_round_trip(native):
    native = copy.deepcopy(native)
    ox, oy = native["origin_nm"]
    native["height_zones"] = [
        {"room": "MCAD_H_LID", "owner": "mcad", "rule": "MCAD_H_LID_Height", "side": "top",
         "points_nm": [[ox, oy], [ox + 10_000_000, oy], [ox + 10_000_000, oy + 5_000_000]],
         "max_height_nm": 1_500_000, "min_height_nm": 0},
        {"room": "USB", "owner": "ecad", "rule": "USB_H", "side": "bottom", "points_nm": [[ox, oy]] * 3,
         "max_height_nm": 3_000_000, "min_height_nm": 0}]
    exchange = etch_mcad.to_exchange(native, "B.PcbDoc")
    assert exchange["height_zones"][0] == {"id": "LID", "owner": "mcad", "side": "top",
                                           "polygon": [[0.0, 0.0], [10.0, 0.0], [10.0, 5.0]], "max_height": 1.5, "min_height": 0.0}
    assert exchange["height_zones"][1]["id"] == "USB"
    params = etch_mcad.to_native(exchange, native["origin_nm"], ("height_zones",))
    assert params == {"height_zones": [{"id": "LID", "points_nm": native["height_zones"][0]["points_nm"], "side": "top",
                                        "max_height_nm": 1_500_000, "min_height_nm": 0}]}
