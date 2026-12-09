import json

import pytest

from etch_for_altium.design_merkle import VERSION, build_bundle, read_collections, verify_bundle
from etch_for_altium.variant_edit import VariantEditError, apply_edit, build_desired, derived_unique_id, main, stable_id, variant_address

SHA = "sha256:" + "0" * 64


def correlation(designator, uid):
    return {"schema": "org.etch.project-variant-resource", "version": VERSION, "address": "component/" + stable_id(designator),
            "resource_type": "component-correlation", "ownership": "observe",
            "spec": {"physical_designator": designator, "logical_designator": designator, "footprint": "R0402",
                     "library_reference": "R", "source_library": "Lib.IntLib", "source_relative_path": "A.SchDoc"},
            "altium": {"object_kind": "IPart", "round_trip_required": True,
                       "properties": {"unique_id": "\\" + uid, "unique_id_path": "", "source_unique_id": "",
                                      "source_designator": "", "source_path": "C:\\p\\A.SchDoc", "source_sha256": SHA}}}


def observed_bundle(tmp_path, resources, complete=True):
    root = tmp_path / "observed"
    build_bundle({"document_kind": "project-variants", "document_id": "project-variants:P.PrjPCB",
                  "native": {"path": "C:\\p\\P.PrjPCB", "sha256": SHA, "provider_fingerprint": SHA}, "policy_hash": SHA,
                  "collections": {"resources": resources},
                  "loss_report": {"schema": "org.etch.design-loss-report", "version": VERSION, "complete": complete,
                                  "blockers": [] if complete else [{"code": "X", "detail": "y"}]}}, root)
    return root


EDIT = {"variant": "Lite", "not_fitted": ["R8"], "parameter_variations": {"R13": {"Comment": "22k"}}}


def test_create_variant_with_dnp_and_parameter_variation(tmp_path):
    base = [correlation("R8", "AAAAAAAA"), correlation("R13", "BBBBBBBB"), correlation("C1", "CCCCCCCC")]
    summary = build_desired(observed_bundle(tmp_path, base), EDIT, tmp_path / "desired")
    verify_bundle(tmp_path / "desired" / "manifest.json", tmp_path / "desired")
    rows = {r["address"]: r for r in read_collections(tmp_path / "desired" / "manifest.json", tmp_path / "desired")["resources"]}
    uid = derived_unique_id("Lite")
    address = variant_address(uid, "Lite")
    assert summary["created"] and summary["unique_id"] == uid and summary["variant_address"] == address
    assert len(uid) == 8 and uid.isupper() and address == "variant/" + stable_id("uid:" + uid)
    variant = rows[address]
    assert variant["ownership"] == "managed" and variant["spec"] == {"name": "Lite", "description": None, "parameters": {}}
    assert variant["altium"]["properties"]["internal_name"] == "Variant"
    dnp = rows[address + "/" + "component/" + stable_id("R8")]
    assert dnp["spec"]["fitted"] is False and dnp["altium"]["properties"]["kind"] == "not-fitted"
    assert dnp["altium"]["properties"]["unique_id"] == "\\AAAAAAAA"
    varied = rows[address + "/" + "component/" + stable_id("R13")]
    assert varied["spec"]["fitted"] is True and varied["spec"]["parameters"] == {"Comment": "22k"}
    assert varied["altium"]["properties"]["kind"] == "fitted"
    assert [r["ownership"] for r in rows.values()].count("managed") == 3
    assert summary["managed_addresses"][0] == address and len(summary["managed_addresses"]) == 3


def test_repeat_edit_on_the_read_back_changes_nothing(tmp_path):
    base = [correlation("R8", "AAAAAAAA"), correlation("R13", "BBBBBBBB")]
    first, _ = apply_edit(base, EDIT)
    read_back = [dict(r, ownership="observe") for r in first]  # what a pull of the applied project returns
    second, summary = apply_edit(read_back, EDIT)
    assert not summary["created"]
    strip = lambda rows: {r["address"]: (r["spec"], r["altium"]) for r in rows}
    assert strip(second) == strip(first)


def test_existing_variant_edit_keeps_identity_and_unmanaged_rows(tmp_path):
    base = [correlation("R8", "AAAAAAAA"), correlation("R13", "BBBBBBBB")]
    first, summary = apply_edit(base, {"variant": "Lite", "not_fitted": ["R8"]})
    observed = [dict(r, ownership="observe") for r in first]
    rows, again = apply_edit(observed, {"variant": "Lite", "fitted": ["R8"], "parameters": {"Assembly": "lite"}})
    by = {r["address"]: r for r in rows}
    assert again["unique_id"] == summary["unique_id"] and not again["created"]
    assert by[summary["variant_address"]]["spec"]["parameters"] == {"Assembly": "lite"}
    row = by[summary["variant_address"] + "/component/" + stable_id("R8")]
    assert row["spec"]["fitted"] is True and row["altium"]["properties"]["kind"] == "fitted"
    assert by["component/" + stable_id("R13")]["ownership"] == "observe"


@pytest.mark.parametrize("edit, message", [
    ({"variant": "Lite", "not_fitted": ["R99"]}, "not found"),
    ({"variant": "Lite", "not_fitted": ["R8"], "fitted": ["r8"]}, "more than once"),
    ({"variant": "Lite", "bogus": 1}, "unknown fields"),
    ({"variant": ""}, "required"),
    ({"variant": "Lite", "parameter_variations": {"R8": {"Comment": 5}}}, "map names to strings"),
])
def test_refusals(edit, message):
    with pytest.raises(VariantEditError, match=message):
        apply_edit([correlation("R8", "AAAAAAAA")], edit)


def test_ambiguous_designator_and_existing_variant_identity_refused():
    with pytest.raises(VariantEditError, match="ambiguous"):
        apply_edit([correlation("R8", "AAAAAAAA"), dict(correlation("R8", "DDDDDDDD"), address="component/other")],
                   {"variant": "Lite", "not_fitted": ["R8"]})
    rows, _ = apply_edit([correlation("R8", "AAAAAAAA")], {"variant": "Lite"})
    with pytest.raises(VariantEditError, match="new variants only"):
        apply_edit(rows, {"variant": "Lite", "unique_id": "ZZZZZZZZ"})


def test_observe_only_bundle_refused_and_cli(tmp_path, capsys):
    blocked = observed_bundle(tmp_path, [correlation("R8", "AAAAAAAA")], complete=False)
    with pytest.raises(VariantEditError, match="observe-only"):
        build_desired(blocked, EDIT, tmp_path / "out")
    ok_root = tmp_path / "ok"
    ok_root.mkdir()
    observed = observed_bundle(ok_root, [correlation("R8", "AAAAAAAA"), correlation("R13", "BBBBBBBB")])
    edit = tmp_path / "edit.json"
    edit.write_text(json.dumps(EDIT))
    assert main(["--observed", str(observed), "--edit", str(edit), "--output", str(tmp_path / "d")]) == 0
    assert json.loads(capsys.readouterr().out)["ok"] is True
    assert main(["--observed", str(observed), "--edit", str(edit), "--output", str(tmp_path / "d")]) == 2
    assert "not empty" in capsys.readouterr().err
