"""STACKUP-EMIT1: the board-setup emitter writes every field pcb.stackup.apply needs, from the source only."""
from __future__ import annotations

import copy

import pytest

from etch_for_altium import etch_board
from etch_for_altium.design import Copper, DesignError, Dielectric, Stackup
from etch_for_altium.design.compiler import board_setup
from etch_for_altium.design.header import compile_header


def _stackup():
    return Stackup(
        Copper("Top Layer", "35um"), Dielectric("0.2mm", er="4.4", loss_tangent="0.02", type="prepreg"),
        Copper("GND1", "15.2um", plane_net="GND"), Dielectric("1.065mm", er="4.6", loss_tangent="0.02", type="core"),
        Copper("GND2", "15.2um", plane_net="GND"), Dielectric("0.2mm", er="4.4", loss_tangent="0", type="none"),
        Copper("Bottom Layer", "35um"))


def _emitted(stackup):
    class B:
        unit = "mm"

    B.stackup = stackup
    header = compile_header(B())
    return board_setup({"board": "B", "header": header})["stackup"]


def test_rows_carry_the_writer_form_and_plane_kinds():
    rows = _emitted(_stackup())
    assert [r["layer_kind"] for r in rows] == ["eV6_TopLayer", "eV6_InternalPlane1", "eV6_InternalPlane2",
                                               "eV6_BottomLayer"]
    assert rows[0]["dielectric"] == {"material": "FR-4", "height_nm": 200000, "dielectric_constant": 4.4,
                                     "loss_tangent": 0.02, "type": 2}
    assert rows[1]["dielectric"]["type"] == 1 and rows[2]["dielectric"]["type"] == 0
    assert rows[3]["dielectric"] is None
    assert all("plane_net" not in r and "dielectric_constant_ppm" not in (r["dielectric"] or {}) for r in rows)


def test_signal_mid_layers_are_numbered():
    rows = _emitted(Stackup(Copper("Top", "35um"), Dielectric("0.2mm", er="4.4", loss_tangent="0", type="core"),
                            Copper("Mid", "17um"), Dielectric("0.2mm", er="4.4", loss_tangent="0", type="core"),
                            Copper("Bottom", "35um")))
    assert [r["layer_kind"] for r in rows] == ["eV6_TopLayer", "eV6_MidLayer1", "eV6_BottomLayer"]


@pytest.mark.parametrize("missing", ["loss_tangent", "type"])
def test_a_value_the_source_does_not_give_is_a_design_error_with_the_source_line(missing):
    kwargs = {"er": "4.4", "loss_tangent": "0.02", "type": "core"}
    del kwargs[missing]
    with pytest.raises(DesignError) as e:
        Dielectric("0.2mm", **kwargs)  # the line the error must name
    assert e.value.code == "HEADER_STACKUP_VALUE_MISSING"
    assert missing in str(e.value)
    assert "test_design_stackup_emit.py:" in e.value.findings[0]["source"]


def test_source_line_is_the_dielectric_call():
    import inspect
    line = inspect.currentframe().f_lineno + 2
    with pytest.raises(DesignError) as e:
        Dielectric("0.2mm", er="4.4", type="core")
    assert e.value.findings[0]["source"].endswith(f"test_design_stackup_emit.py:{line}")


def test_bad_type_and_loss_tangent_are_refused():
    with pytest.raises(DesignError) as e:
        Dielectric("0.2mm", er="4.4", loss_tangent="0", type="laminate")
    assert e.value.code == "HEADER_ITEM_INVALID"
    with pytest.raises(DesignError) as e:
        Dielectric("0.2mm", er="4.4", loss_tangent="1.5", type="core")
    assert e.value.code == "HEADER_ITEM_INVALID"
    with pytest.raises(DesignError) as e:
        Dielectric("0.2mm", er="4.4", loss_tangent=0.02, type="core")
    assert e.value.code == "FLOAT_QUANTITY"


def test_a_plane_cannot_be_an_outer_layer():
    with pytest.raises(DesignError) as e:
        Stackup(Copper("Top", "35um", plane_net="GND"), Dielectric("1mm", er="4.4", loss_tangent="0", type="core"),
                Copper("Bottom", "35um"))
    assert e.value.code == "HEADER_ITEM_INVALID"


NATIVE = [  # pcb.board_setup.inspect shape of a 4-layer board (stitch7 readback form)
    {"name": "Top Layer", "layer_kind": "eV6_TopLayer", "layer_id": 1, "copper_thickness_nm": 35001,
     "dielectric": {"material": "FR-4", "height_nm": 210401, "dielectric_constant": 4.4, "loss_tangent": 0,
                    "type": 0, "is_stiffener": False}},
    {"name": "GND1", "layer_kind": "eV6_InternalPlane1", "layer_id": 39, "copper_thickness_nm": 15199,
     "dielectric": {"material": "FR-4", "height_nm": 1064999, "dielectric_constant": 4.6, "loss_tangent": 0,
                    "type": 0, "is_stiffener": False}},
    {"name": "GND2", "layer_kind": "eV6_InternalPlane2", "layer_id": 40, "copper_thickness_nm": 15199,
     "dielectric": {"material": "FR-4", "height_nm": 210401, "dielectric_constant": 4.4, "loss_tangent": 0,
                    "type": 0, "is_stiffener": False}},
    {"name": "Bottom Layer", "layer_kind": "eV6_BottomLayer", "layer_id": 32, "copper_thickness_nm": 35001,
     "dielectric": None},
]


def test_emitted_stackup_plans_offline_against_a_4_layer_board():
    rows = _emitted(_stackup())
    changes = etch_board.plan({"schema": etch_board.SCHEMA, "stackup": copy.deepcopy(NATIVE)},
                              {"schema": etch_board.SCHEMA, "stackup": rows})
    sent = changes["stackup"]
    assert [r["layer_kind"] for r in sent] == [r["layer_kind"] for r in NATIVE]
    for row in sent:
        d = row["dielectric"]
        if d is not None:
            assert set(d) >= {"material", "height_nm", "dielectric_constant", "loss_tangent", "type"}
