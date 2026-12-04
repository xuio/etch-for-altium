"""Target shorthand and file helpers of the live-editor verbs (etch find/show/selection/open)."""
import json

import pytest

from etch_for_altium import etch_live

PCB, SCH = "C:\\w\\b.PcbDoc", "C:\\w\\s.SchDoc"


def test_show_targets_follow_the_document_kind():
    assert etch_live.show_target(PCB, net="GND") == {"kind": "net", "name": "GND"}
    assert etch_live.show_target(PCB, designator="C1") == {"kind": "component", "designator": "C1"}
    assert etch_live.show_target(PCB, designator="U1", pad="3") == {"kind": "pad", "designator": "U1", "pad": "3"}
    assert etch_live.show_target(SCH, designator="U1") == {"kind": "schematic-component", "designator": "U1"}
    assert etch_live.show_target(SCH, pin="U1.A5") == {"kind": "schematic-pin", "designator": "U1", "pad": "A5"}
    assert etch_live.show_target(PCB, uid="ABC") == {"kind": "primitive", "unique_id": "ABC"}
    assert etch_live.show_target(PCB, uid="ABC", kind="component") == {"kind": "component", "unique_id": "ABC"}
    record = {"kind": "pad", "locator": {"identity": "unique_id"}}
    assert etch_live.show_target(SCH, record=record) == {"kind": "locator", "record": record}
    assert etch_live.show_target(SCH, record=record["locator"]) == {"kind": "locator", "locator": record["locator"]}


@pytest.mark.parametrize("kwargs", [{}, {"net": "GND", "designator": "C1"}, {"pad": "1", "uid": "X"}, {"pin": "U1"}])
def test_show_targets_need_exactly_one_well_formed_selector(kwargs):
    with pytest.raises(ValueError):
        etch_live.show_target(PCB, **kwargs)


def test_pcb_only_targets_and_document_kinds_are_refused():
    for kwargs in ({"net": "GND"}, {"violation": {}}):
        with pytest.raises(ValueError):
            etch_live.show_target(SCH, **kwargs)
    with pytest.raises(ValueError):
        etch_live.show_target("C:\\w\\p.PrjPcb", designator="U1")
    with pytest.raises(ValueError):
        etch_live.find(None, "C:\\w\\l.PcbLib", "IsPad")
    with pytest.raises(ValueError):
        etch_live.open_project(None, PCB)


def test_saved_results_feed_drc_navigation_and_validation(tmp_path):
    drc = tmp_path / "drc.json"
    drc.write_text(json.dumps({"id": "j", "result": {"violations": [{"rule": "a"}, {"rule": "b"}]}}))
    assert etch_live.drc_violation(drc, 1) == {"rule": "b"}
    with pytest.raises(ValueError):
        etch_live.drc_violation(drc, 2)
    found = tmp_path / "find.json"
    found.write_text(json.dumps({"matches": [{"kind": "pad"}]}))
    assert etch_live.selection_objects(found) == [{"kind": "pad"}]
    selected = tmp_path / "sel.json"
    selected.write_text(json.dumps({"result": {"objects": [{"kind": "component"}]}}))
    assert etch_live.selection_objects(selected) == [{"kind": "component"}]
