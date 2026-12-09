"""variant_edit builds a library alternate from a pull, and the readback checks the alternate's link.

A library alternate is an `alternate` variation whose alternate library link names the alternate's library
reference and library (IComponentVariation.DM_AlternateLibraryLink). variant_edit copies that identity from a
component in the pull that already uses the requested library reference; it never invents a library. After
apply, Altium fills the link's display string and validity; those are Altium-derived. The readback must show
the link's library reference equal to the requested alternate (the component's own library reference stays
the base part while [No Variations] is current).
"""

from __future__ import annotations

import copy
import json
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import read_collections
from etch_for_altium.variant_edit import VariantEditError, build_desired
from test_variant_comment_echo import CLI, EMPTY_LINK, _component, _snapshot
from test_variant_convergence_component import _bundle, _plan, _rebuild


LIB_PATH = "C:\\Libraries\\Basic.IntLib"
COMMENT = "1k 0603"  # the alternate's library Comment: Altium's AlternatePart (test_variant_alternate_name)


def _libraries() -> list[dict]:
    from test_variant_alternate_name import inspect_result
    return [inspect_result(LIB_PATH, "RES_0603", COMMENT)]


def _with_donor(snapshot: dict) -> dict:
    snapshot = copy.deepcopy(snapshot)
    donor = _component("R3", "CCCCCCCC")
    donor.update(library_reference="RES_0603", footprint="RES_0603")
    snapshot["components"].append(donor)
    snapshot["variants"][0]["variations"] = snapshot["variants"][0]["variations"][:1]
    return snapshot


def _applied(symbol_reference: str, valid: bool = True) -> dict:
    snapshot = _with_donor(_snapshot("22k"))
    link = dict(EMPTY_LINK, identifier_kind=3, library_identifier=LIB_PATH, symbol_reference=symbol_reference, design_item_id=symbol_reference,
                source_library="Basic.IntLib", footprint="RES_0603", same_footprint=False, display="Basic.IntLib - " + symbol_reference,
                valid=valid)
    snapshot["variants"][0]["variations"].append({
        "physical_designator": "R2", "unique_id": "\\BBBBBBBB", "kind": "alternate", "alternate_part": COMMENT,
        # Altium stores the alternate's name as the varied Comment too (corpus 66/66 Kind=2 lines, e20).
        "calculated_alternate_part": COMMENT, "reference_group_option": "", "parameters": {"Comment": COMMENT}, "alternate_link": link})
    return snapshot


def _row(bundle: Path, designator: str) -> dict:
    rows = read_collections(bundle / "manifest.json", bundle)["resources"]
    return next(r for r in rows if r["resource_type"] == "component-variation" and r["altium"]["properties"]["physical_designator"] == designator)


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_variant_edit_copies_the_alternate_link_from_a_component_in_the_pull(tmp_path):
    observed = _bundle(tmp_path, "observed", _with_donor(_snapshot("22k")))
    summary = build_desired(observed, {"variant": "Lite", "alternates": {"R2": "RES_0603"}}, tmp_path / "desired", libraries=_libraries())
    row = _row(tmp_path / "desired", "R2")
    assert row["address"] in summary["managed_addresses"]
    assert row["spec"]["fitted"] is True and row["spec"]["alternate_part"] == COMMENT
    link = row["altium"]["properties"]["alternate_link"]
    assert row["altium"]["properties"]["kind"] == "alternate" and link["valid"] is True
    assert (link["symbol_reference"], link["design_item_id"], link["library_identifier"], link["source_library"],
            link["footprint"], link["same_footprint"]) == ("RES_0603", "RES_0603", LIB_PATH, "Basic.IntLib", "RES_0603", False)
    plan = _plan(tmp_path / "desired", observed)
    assert [op["action"] for op in plan["operations"]] == ["create"]
    assert [b for b in plan["blockers"] if "alternate" in b["reason"]] == []


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize(("symbol_reference", "valid", "outcome"), [
    ("RES_0603", True, "converged"),       # Altium filled display/valid: derived, the repeat plan is empty
    ("RES_0603", False, "not-linked"),     # same link text but Altium reports it invalid: blocked, not converged
    ("RES_0402", True, "not-converged"),   # another library reference read back: the repeat plan is not empty
])
def test_readback_checks_the_alternate_links_library_reference(tmp_path, symbol_reference, valid, outcome):
    observed = _bundle(tmp_path, "observed", _with_donor(_snapshot("22k")))
    build_desired(observed, {"variant": "Lite", "alternates": {"R2": "RES_0603"}}, tmp_path / "desired", libraries=_libraries())
    snapshot = _applied(symbol_reference, valid)
    if not valid:
        snapshot["variants"][0]["variations"][-1]["alternate_link"]["valid"] = True
    applied = _bundle(tmp_path, "applied", snapshot)
    if not valid:  # the codec refuses an invalid alternate link on a pull, so model Altium's flag on the mirror row
        rows = read_collections(applied / "manifest.json", applied)["resources"]
        for row in rows:
            if row["resource_type"] == "component-variation" and row["altium"]["properties"]["physical_designator"] == "R2":
                row["altium"]["properties"]["alternate_link"]["valid"] = False
        applied = _rebuild(applied, tmp_path / "applied-invalid", rows)
    assert _row(applied, "R2")["altium"]["properties"]["component"]["library_reference"] == "RES_0402"
    plan = _plan(tmp_path / "desired", applied)
    reasons = [b["reason"] for b in plan["blockers"]]
    if outcome == "converged":
        assert plan["operations"] == [] and reasons == []
    elif outcome == "not-linked":
        assert plan["operations"] == [] and len(reasons) == 1 and reasons[0].startswith("alternate part not linked")
    else:
        assert plan["operations"] or plan["blockers"]


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize(("alternates", "message"), [
    ({"R2": "RES_9999"}, "no component in the pull uses library reference RES_9999"),
    ({"R2": "RES_0402"}, "already uses library reference RES_0402"),
    ({"R2": ""}, "alternates"),
])
def test_alternate_refusals(tmp_path, alternates, message):
    observed = _bundle(tmp_path, "observed", _with_donor(_snapshot("22k")))
    with pytest.raises(VariantEditError, match=message):
        build_desired(observed, {"variant": "Lite", "alternates": alternates}, tmp_path / "desired", libraries=_libraries())
