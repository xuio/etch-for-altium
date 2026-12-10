"""The short, readable library-bundle form and its exact expansion to the host's full form."""

from __future__ import annotations

import hashlib
import json
import random
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium import etch_daily, library_form, library_state

ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "fixtures" / "library-form"


def _real_bundles() -> list[Path]:
    return sorted(FIXTURES.glob("*.observed.json"))  # larger real libraries: the site suite


def _full(name: str) -> dict:
    return json.loads((FIXTURES / name).read_text(encoding="utf-8"))


def _without_transport(document: dict) -> dict:
    result = deepcopy(document)
    for asset in result.get("assets") or []:
        for key in library_form.ASSET_TRANSPORT:
            asset.pop(key, None)
    for resource in result["resources"]:
        for primitive in resource["spec"]["primitives"]:
            if primitive["kind"] == "component-body":
                for key in library_form.BODY_TRANSPORT:
                    primitive.pop(key, None)
    return result


def _plan(desired: dict, observed: dict) -> dict:
    """library_state.plan on two full-form bundles (it needs an assembly layer role; the host ones are empty)."""
    desired, observed = deepcopy(desired), deepcopy(observed)
    for document in (desired, observed):
        document["layer_profile"]["roles"] = {"assembly.top": "Mechanical13"}
        document["content_hash"] = library_state.content_hash(document)
    return library_state.plan(desired, observed)


def _pad(document: dict, designator: str) -> dict:
    return next(p for r in document["resources"] for p in r["spec"]["primitives"]
                if p["kind"] == "pad" and p.get("designator") == designator)


@pytest.mark.parametrize("path", _real_bundles(), ids=lambda path: path.name)
def test_every_real_primitive_round_trips_exactly(path):
    full = json.loads(path.read_text(encoding="utf-8-sig"))
    if not str(full.get("schema", "")).startswith("org.etch."):
        # monorepo data written before the rename; 1.8.1 reads only org.etch.* (one-time private migration script)
        pytest.skip(f"{path.name}: pre-rename schema id; migrate it before etch reads it")
    short = library_form.compact(full, transport=True)
    # Through JSON text, as a pulled file is read back.
    assert library_form.expand(json.loads(library_state.dump_text(short))) == full
    readable = library_form.compact(full)
    assert library_form.expand(json.loads(library_state.dump_text(readable))) == _without_transport(full)
    assert library_state.content_hash(readable) == library_state.content_hash(full)
    if path.parent == FIXTURES:
        assert full["content_hash"] == library_state.content_hash(full)    # the host's hash, reproduced


def test_pull_form_is_short_and_readable():
    short = library_form.compact(_full("relay.observed.json"))
    pad = _pad(short, "1")
    assert pad == {"designator": "1", "kind": "pad", "layer": "Top Layer", "plated": False, "shape": "rectangular",
                   "unique_id": pad["unique_id"], "x": "-3.8mm", "y": "3.175mm", "x_size": "0.8mm", "y_size": "2.15mm"}
    body = next(p for p in short["resources"][0]["spec"]["primitives"] if p["kind"] == "component-body")
    assert "model_path" not in body and "model_checksum" not in body and body["color_3d"] == "#808080"
    assert body["model_rotation"] == ["0", "0", "270"] and body["model_origin"] == ["-4.65mm", "2.9mm"]
    assert not {"coordinate_system", "layer_profile", "loss_report", "generator_sources"} & set(short)
    assert short["schema"] == library_form.BUNDLE_SCHEMA and "native_path" not in short["assets"][0]
    text = library_state.dump_text(short)
    assert len(text.splitlines()) * 2 < len(library_state.dump_text(_full("relay.observed.json")).splitlines())

    symbol = library_form.compact(_full("rj45.observed.json"))["resources"][0]["spec"]
    pins = {p["designator"]: p for p in symbol["primitives"] if p["kind"] == "pin"}
    assert pins["1"]["orientation"] == "180 Degrees" and "orientation" not in pins["7"]   # default: 0 Degrees
    assert "electrical" not in pins["1"]                                            # default: Passive
    assert pins["1"]["at"] == ["0mil", "-100mil"] and pins["1"]["length"] == "200mil"   # mil on the schematic side
    rectangle = next(p for p in symbol["primitives"] if p["kind"] == "rectangle")
    assert rectangle["color"] == "#800000" and rectangle["area_color"] == "#FFFFB0" and rectangle["line_width"] == "Smallest"
    manufacturer = next(p for p in symbol["primitives"] if p.get("name") == "Manufacturer")
    assert set(manufacturer) == {"kind", "name", "value", "hidden", "unique_id"}
    assert symbol["implementations"] == [{"map_as_string": "(1:1),(2:2),(3:3),(4:4),(5:5),(6:6),(7:7),(8:8),(SH:SH)",
                                          "model_name": "RJ45_615008140621_THT"}]


def test_one_line_pad_shape_edit_plans_like_the_four_line_edit():
    observed = _full("relay.observed.json")
    verbose = deepcopy(observed)
    for field in library_form.SHAPE_FIELDS:
        _pad(verbose, "1")[field] = "rounded"
    short = library_form.compact(observed)
    _pad(short, "1")["shape"] = "rounded"                       # the one-line edit
    old_style = deepcopy(observed)
    _pad(old_style, "1")["shape"] = "round"                     # only `shape` edited in a long-form file
    synonyms = deepcopy(verbose)
    _pad(synonyms, "1").update(top_shape="ROUND", mid_shape="round", bottom_shape="e_rounded")
    expected = library_state.content_hash(verbose)
    for desired in (short, old_style, synonyms):
        expanded = library_form.expand(desired)
        assert _without_transport(expanded) == _without_transport(library_form.expand(verbose))
        assert library_state.content_hash(desired) == expected != observed["content_hash"]
        plan = _plan(expanded, observed)
        changed = [row["address"] for row in plan["operations"] if row["action"] == "update"]
        assert changed == ["pcblib.footprint.relay_hfd4_smt"]
    assert all(row["action"] == "no-op" for row in _plan(library_form.expand(library_form.compact(observed)),
                                                                        observed)["operations"])


def test_round_reads_back_as_rounded_without_drift():
    observed = _full("relay.observed.json")
    for field in library_form.SHAPE_FIELDS:
        _pad(observed, "1")[field] = "rounded"
    observed["content_hash"] = library_state.content_hash(observed)
    desired = library_form.compact(observed)
    _pad(desired, "1")["shape"] = "round"
    assert _pad(library_form.expand(desired), "1")["top_shape"] == "rounded"
    assert library_state.content_hash(desired) == observed["content_hash"]
    assert all(row["action"] == "no-op" for row in _plan(library_form.expand(desired), observed)["operations"])
    assert _pad(library_form.compact(library_form.expand(desired)), "1")["shape"] == "rounded"


def test_a_real_per_layer_stack_stays_per_layer():
    full = _full("relay.observed.json")
    pad = _pad(full, "2")
    pad.update(pad_mode=1, mid_shape="rounded", bottom_x_size_internal=pad["x_size_internal"] + 10000)
    short = _pad(library_form.compact(full), "2")
    assert short["pad_mode"] == "Top-Middle-Bottom" and "shape" not in short
    assert short["top_shape"] == "rectangular" and short["mid_shape"] == "rounded"
    assert short["bottom_x_size"] == "0.8254mm" and short["mid_x_size"] == "0.8mm"
    assert _pad(library_form.expand(library_form.compact(full)), "2") == pad


def test_conflicting_pad_shapes_are_refused():
    full = _full("relay.observed.json")
    _pad(full, "1")["top_shape"] = "rounded"                    # top edited alone on a simple pad
    with pytest.raises(library_form.FormError) as caught:
        library_form.expand(full)
    assert caught.value.code == "PAD_SHAPE_CONFLICT"
    stack = _full("relay.observed.json")
    _pad(stack, "1").update(pad_mode=1, shape="rounded")        # stack pad: which layer was meant?
    with pytest.raises(library_form.FormError, match="per-layer"):
        library_form.expand(stack)


def test_default_values_are_left_out_and_read_back():
    full = _full("relay.observed.json")
    pad = _pad(full, "1")
    short = _pad(library_form.compact(full), "1")
    for field in ("keepout", "locked", "enabled", "union_index", "pad_mode", "jumper_id", "hole_size_internal",
                  "hole_positive_tolerance_internal", "paste_mask_expansion_mode", "rotation_deg", "corner_radius_internal"):
        assert field not in short and field.removesuffix("_internal") not in short
    assert short["plated"] is False                              # not the default (true): kept
    assert _pad(library_form.expand(library_form.compact(full)), "1") == pad
    pad["solder_mask_expansion_internal"] = 39370
    pad["locked"] = True
    short = _pad(library_form.compact(full), "1")
    assert short["solder_mask_expansion"] == "0.1mm" and short["locked"] is True


def test_pad_stack_offsets_and_bottom_solder_mask_take_short_length_names():
    # F05-PADS: plan accepted "solder_mask_bottom_expansion": "0.12mm" but the converge rolled back with
    # UNKNOWN_FIELD, because these pad lengths had no short (suffix-free) form.
    full = _full("relay.observed.json")
    short = library_form.compact(full)
    pad = _pad(short, "1")
    pad.update(pad_mode=1, solder_mask_expansion_mode="manual", solder_mask_bottom_expansion="0.12mm",
               offset_x="0.5mm", offset_y="-0.25mm", mid_offset_x="0.1mm", mid_offset_y="0mm",
               bottom_offset_x="-0.5mm", bottom_offset_y="0.25mm")
    expanded = _pad(library_form.expand(short), "1")
    assert expanded["solder_mask_bottom_expansion_internal"] == 47244
    assert (expanded["offset_x_internal"], expanded["offset_y_internal"]) == (196850, -98425)
    assert (expanded["mid_offset_x_internal"], expanded["mid_offset_y_internal"]) == (39370, 0)
    assert (expanded["bottom_offset_x_internal"], expanded["bottom_offset_y_internal"]) == (-196850, 98425)
    for name in ("solder_mask_bottom_expansion", "offset_x", "offset_y", "mid_offset_x", "bottom_offset_x"):
        assert name not in expanded
    back = _pad(library_form.compact(library_form.expand(short)), "1")
    assert back["solder_mask_bottom_expansion"] == "0.12mm" and back["bottom_offset_y"] == "0.25mm"
    assert "offset_x_internal" not in back


def test_lengths_take_units_or_coordinate_integers_and_write_the_shortest_exact_mm():
    rng = random.Random(23)
    values = [0, 1, -1, 2, 314961, 846457, 19685, 2147483647, -2147483648, 393701, 10000] + \
        [rng.randint(-50_000_000, 50_000_000) for _ in range(5000)]
    for value in values:
        text = library_form.coords_to_mm(value)
        assert text.endswith("mm") and library_form.length_to_coords(text, "x") == value
    assert library_form.coords_to_mm(314961) == "0.8mm" and library_form.coords_to_mm(-1496063) == "-3.8mm"
    assert library_form.length_to_coords("31.5mil", "x") == 315000
    assert library_form.length_to_coords("0.1 in", "x") == 1000000
    track = {"kind": "track", "layer": "TopOverlay", "x1": "0mm", "y1_coord": 0, "x2": "100mil", "y2_internal": 5,
             "width": "0.2mm"}
    full = library_form.expand_primitive(track, "PcbLib")
    assert (full["x1_internal"], full["y1_internal"], full["x2_internal"], full["y2_internal"]) == (0, 0, 1000000, 5)
    for extra in ({"x1_internal": 3}, {"x1_coord": 3}, {"y1": "0mm"}, {"y2": "0mm"}, {"y2_coord": 5}):
        with pytest.raises(library_form.FormError) as error:
            library_form.expand_primitive({**track, **extra}, "PcbLib")   # two spellings of one length
        assert error.value.code == "FIELD_DUPLICATE"
    with pytest.raises(library_form.FormError):
        library_form.expand_primitive({**track, "width": "wide"}, "PcbLib")


def test_names_colours_and_numbers_are_accepted_on_input():
    pin = {"kind": "pin", "designator": "1", "name": "A", "at": ["0mil", "100mil"], "length": "200mil",
           "orientation": "left", "electrical": "bidirectional", "color": "#000000"}
    full = library_form.expand_primitive(pin, "SchLib")
    assert full["orientation"] == 2 and full["electrical"] == 1 and full["color"] == 0
    assert full["at_internal"] == [0, 1000000] and full["length_internal"] == 2000000
    for orientation, electrical in ((2, 1), (180, "I/O"), ("180 Degrees", "i/o"), ("180", "IO")):
        assert library_form.expand_primitive({**pin, "orientation": orientation, "electrical": electrical}, "SchLib") == full
    assert library_form.compact_primitive(full, "SchLib")["electrical"] == "I/O"
    rectangle = library_form.expand_primitive({"kind": "rectangle", "color": "#800000", "area_color": 11599871,
                                               "line_width": "small", "at": ["0mm", "0mm"]}, "SchLib")
    assert rectangle["color"] == 128 and rectangle["area_color"] == 11599871 and rectangle["line_width"] == 1
    fill = library_form.expand_primitive({"kind": "fill", "layer": "TopLayer", "rotation_deg": 90}, "PcbLib")
    assert fill["rotation_deg"] == "90"
    pad = library_form.expand_primitive({"kind": "pad", "designator": "1", "layer": "TopLayer", "shape": "rect",
                                         "x_size": "1mm", "y_size": "1mm", "paste_mask_expansion_mode": "no-mask"}, "PcbLib")
    assert pad["top_shape"] == pad["bottom_shape"] == "rectangular" and pad["paste_mask_expansion_mode"] == "none"
    with pytest.raises(library_form.FormError):
        library_form.expand_primitive({**pin, "electrical": "sideways"}, "SchLib")


def test_verbose_short_and_readable_inputs_give_the_same_hash_and_plan():
    for name in ("relay.observed.json", "rj45.observed.json"):
        full = _full(name)
        forms = [full, library_form.compact(full, transport=True), library_form.compact(full)]
        hashes = {library_state.content_hash(form) for form in forms}
        assert hashes == {full["content_hash"]}
        plans = [_plan(library_form.expand(form), full) for form in forms]
        assert plans[0] == plans[1] == plans[2]
        assert all(row["action"] == "no-op" for row in plans[0]["operations"])


def test_load_expands_a_short_file_and_restamp_hashes_the_full_form(tmp_path):
    full = _full("relay.observed.json")
    path = tmp_path / "conn.desired.json"
    library_state.write_text(path, library_form.compact(full))
    assert library_state.load(path) == _without_transport(full)
    assert library_state.content_hash(library_state.load(path)) == full["content_hash"]


def test_apply_finds_the_assets_etch_pull_wrote(tmp_path):
    work = tmp_path / "libs" / "work"
    (work / "conn.observed.assets").mkdir(parents=True)
    library = work / "conn.PcbLib"
    library.write_bytes(b"lib")
    bundle = library_form.compact(_full("relay.observed.json"))
    (work / "conn.observed.assets" / bundle["assets"][0]["path"]).write_bytes(b"ISO-10303-21;")
    # A desired copy beside the pulled one, and one in another folder: both find the pull folder.
    for desired in (work / "conn.desired.json", tmp_path / "edit" / "conn.desired.json"):
        desired.parent.mkdir(parents=True, exist_ok=True)
        desired.write_text(json.dumps(bundle), encoding="utf-8")
        assert etch_daily.find_asset_root(bundle, desired, library, None) == work / "conn.observed.assets"
    (work / "conn.observed.assets" / bundle["assets"][0]["path"]).unlink()
    with pytest.raises(etch_daily.InputError) as caught:
        etch_daily.find_asset_root(bundle, work / "conn.desired.json", library, None)
    assert caught.value.code == "ASSETS_NOT_FOUND" and str(work / "conn.observed.assets") in str(caught.value)
    assert "etch pull" in str(caught.value)


def test_model_path_is_rebuilt_for_the_staged_assets():
    bundle = library_form.expand(library_form.compact(_full("relay.observed.json")))
    asset = bundle["assets"][0]
    assert etch_daily.fill_transport_hints(bundle, "C:\\Etch\\work\\_local\\x\\conn.assets") == 1
    body = next(p for p in bundle["resources"][0]["spec"]["primitives"] if p["kind"] == "component-body")
    assert body["model_path"] == "C:\\Etch\\work\\_local\\x\\conn.assets\\" + asset["path"]
    assert library_state.content_hash(bundle) == _full("relay.observed.json")["content_hash"]


def test_symbols_are_written_in_mil_and_read_in_any_unit():
    full = _full("rj45.observed.json")
    symbol = library_form.compact(full)["resources"][0]["spec"]
    lengths = [value for p in symbol["primitives"] for key, value in p.items()
               if key in library_form.LENGTH_FIELDS and isinstance(value, str)]
    assert lengths and all(value.endswith("mil") for value in lengths)
    assert library_form.coords_to_mil(2_000_000) == "200mil" and library_form.coords_to_mil(-50) == "-0.005mil"
    for odd in (-25, 1, 12345):   # not a whole nm in mil text: the shortest exact mm, which reads back exactly
        text = library_form.coords_to_mil(odd)
        assert text.endswith("mm") and library_form.expand_primitive({"kind": "pin", "length": text}, "SchLib")[
            "length_internal"] == odd
    pin = {"kind": "pin", "designator": "1", "at": ["0mil", "-100mil"], "length": "200mil"}
    as_mm = {**pin, "at": ["0mm", "-2.54mm"], "length": "5.08mm"}
    as_in = {**pin, "at": ["0in", "-0.1in"], "length": "0.2in"}
    expanded = library_form.expand_primitive(pin, "SchLib")
    assert expanded["length_internal"] == 2_000_000 and expanded["at_internal"] == [0, -1_000_000]
    assert library_form.expand_primitive(as_mm, "SchLib") == expanded == library_form.expand_primitive(as_in, "SchLib")
    footprint = library_form.compact(_full("relay.observed.json"))["resources"][0]["spec"]
    assert all(not str(p.get("x", "0mm")).endswith("mil") for p in footprint["primitives"])   # PCB side stays mm


def test_font_size_is_written_without_the_internal_suffix_and_both_names_read():
    font = {"name": "Arial", "size_internal": 8, "rotation": 0, "underline": False, "italic": False,
            "bold": True, "strikeout": False}
    label = {"kind": "label", "text": "X", "at_internal": [0, 0], "font_spec": font}
    short = library_form.compact_primitive(label, "SchLib")
    assert short["font_spec"]["size"] == 8 and "size_internal" not in short["font_spec"]
    assert library_form.expand_primitive(short, "SchLib") == library_form.expand_primitive(label, "SchLib")
    assert library_form.expand_primitive(short, "SchLib")["font_spec"] == font
    with pytest.raises(library_form.FormError):
        library_form.expand_primitive({**label, "font_spec": {**font, "size": 8}}, "SchLib")


def test_layers_are_written_with_altium_ui_names_and_both_spellings_read():
    short = library_form.compact(_full("relay.observed.json"))
    layers = {p.get("layer") for r in short["resources"] for p in r["spec"]["primitives"] if p.get("layer")}
    assert layers and layers <= {"Top Layer", "Top Overlay", "Multi-Layer", "Mechanical 13", "Mechanical 15"}
    for spelling in ("Top Overlay", "TopOverlay", "top overlay", "TOP_OVERLAY"):
        track = library_form.expand_primitive({"kind": "track", "layer": spelling, "x1": "0mm", "y1": "0mm",
                                               "x2": "1mm", "y2": "0mm", "width": "0.2mm"}, "PcbLib")
        assert track["layer"] == "TopOverlay"
    assert library_form.layer_id_name("Mechanical 15") == "Mechanical15" == library_form.layer_id_name("Mechanical15")
    assert library_form.layer_id_name("Multi-Layer") == "MultiLayer" and library_form.layer_ui_name("MidLayer3") == "Mid-Layer 3"
    assert library_form.layer_id_name("Keep-Out Layer") == "KeepOutLayer" and library_form.layer_ui_name("Custom") == "Custom"
    full = _full("relay.observed.json")
    id_spelled = deepcopy(short)
    for r in id_spelled["resources"]:
        for p in r["spec"]["primitives"]:
            if p.get("layer"):
                p["layer"] = library_form.layer_id_name(p["layer"])
    assert library_state.content_hash(short) == library_state.content_hash(id_spelled) == library_state.content_hash(full)


def test_ieee_symbol_glyph_round_trips_with_ui_names_and_mil():
    full = {"kind": "ieee-symbol", "unique_id": "sch-000003", "part": 1, "display_mode": 0, "at_internal": [2800000, -2400000],
            "color": 8388608, "area_color": 12632256, "symbol": 3, "orientation": 1, "mirrored": False, "line_width": 1,
            "size_internal": 1000000}
    short = library_form.compact_primitive(full, "SchLib")
    assert short["symbol"] == "Clock" and short["orientation"] == "90 Degrees" and short["size"] == "100mil"
    assert "mirrored" not in short and "part" not in short
    assert library_form.expand_primitive(short, "SchLib") == full
    assert library_form.expand_primitive({**short, "symbol": "schmitt"}, "SchLib")["symbol"] == 13
    assert library_form.expand_primitive({**short, "symbol": 36}, "SchLib")["symbol"] == 36
    with pytest.raises(library_form.FormError):
        library_form.expand_primitive({**short, "symbol": "Spiral"}, "SchLib")


def test_symbol_aliases_are_carried_and_absent_when_empty():
    spec = {"description": "", "part_count": 1, "display_mode_count": 1, "show_hidden_pins": False, "implementations": [],
            "aliases": ["ALT-NAME"], "primitives": []}
    bundle = {"schema": "org.etch.library-bundle", "library_kind": "SchLib",
              "resources": [{"address": "schlib.symbol.a", "kind": "symbol", "name": "A", "ownership": "managed", "spec": spec}]}
    assert library_form.expand(library_form.compact(bundle))["resources"][0]["spec"]["aliases"] == ["ALT-NAME"]
    plain = deepcopy(bundle)
    del plain["resources"][0]["spec"]["aliases"]
    assert "aliases" not in library_form.expand(library_form.compact(plain))["resources"][0]["spec"]


CUSTOM_PAD = ROOT / "tests" / "fixtures" / "library_compare" / "custom_pad_resave.json"


def _with_custom_pad() -> dict:
    """relay.observed.json with pad 1 replaced by a custom-shape pad as the plugin pulled it."""
    full = _full("relay.observed.json")
    written = json.loads(CUSTOM_PAD.read_text(encoding="utf-8"))["written"]
    pad = _pad(full, "1")
    pad.clear()
    pad.update(deepcopy(written), designator="1")
    return full


def test_a_pulled_custom_shape_pad_expands_and_hashes_like_the_plugin():
    # A bundle with a custom pad used to fail PAD_SHAPE_INVALID in content_hash/expand. The plugin hashes the
    # pulled bundle's canonical bytes; Python must give the same hash and keep the pad (shape, sizes, outline).
    full = _with_custom_pad()
    expected = "sha256:" + hashlib.sha256(library_state.canonical_bytes(full)).hexdigest()
    assert library_state.content_hash(full) == expected
    short = library_form.compact(full)
    assert library_state.content_hash(short) == expected
    pad = _pad(library_form.expand(short), "1")
    written = json.loads(CUSTOM_PAD.read_text(encoding="utf-8"))["written"]
    assert pad["shape"] == pad["top_shape"] == "customshape"
    assert pad["custom_shapes"] == written["custom_shapes"]
    assert pad["x_size_internal"] == written["x_size_internal"]


@pytest.mark.parametrize("spelling", ["customshape", "custom", "eCustomShape", "Custom-Shape", "custom_shape"])
def test_custom_shape_spellings_match_the_plugin(spelling):
    assert library_form.canonical_shape(spelling) == "customshape"


def test_an_unknown_pad_shape_is_still_refused():
    with pytest.raises(library_form.FormError) as caught:
        library_form.canonical_shape("triangle")
    assert caught.value.code == "PAD_SHAPE_INVALID" and "customshape" in str(caught.value)


def test_pin_ieee_symbols_use_glyph_names_and_drop_no_symbol():
    full = {"kind": "pin", "unique_id": "sch-000001", "part": 1, "display_mode": 0, "at_internal": [0, 0], "color": 0,
            "area_color": 12632256, "name": "CLK", "designator": "1", "orientation": 2, "electrical": 0,
            "length_internal": 2000000, "show_name": True, "show_designator": True, "hidden": False, "symbol_line_width": 0,
            "symbol_inner": 3, "symbol_outer_edge": 1}
    short = library_form.compact_primitive(full, "SchLib")
    assert short["symbol_inner"] == "Clock" and short["symbol_outer_edge"] == "Dot" and "symbol_outer" not in short
    assert library_form.expand_primitive(short, "SchLib") == full
    assert "symbol_outer" not in library_form.expand_primitive({**short, "symbol_outer": "No Symbol"}, "SchLib")
    assert library_form.expand_primitive({**short, "symbol_inner_edge": "active low input"}, "SchLib")["symbol_inner_edge"] == 4
    with pytest.raises(library_form.FormError):
        library_form.expand_primitive({**short, "symbol_inner": "Spiral"}, "SchLib")


_BARE = (0.8, 200, "0.8", " 7 ")


@pytest.mark.parametrize("lib", ["PcbLib", "SchLib"])
@pytest.mark.parametrize("field", sorted(library_form.LENGTH_FIELDS))
def test_a_bare_length_is_refused_with_its_field_path(lib, field):
    """H170: no implied unit on any length, footprint or symbol (a symbol's bare 200 was 200 mm before)."""
    for bare in _BARE:
        for value in (bare, [bare, "1mm"]):
            with pytest.raises(library_form.FormError) as error:
                library_form.expand_primitive({"kind": "track", field: value}, lib, "R.primitives[3]")
            assert error.value.code == "BARE_LENGTH" and f"R.primitives[3].{field}:" in str(error.value)
    assert library_form.expand_primitive({"kind": "track", field: "100mil"}, lib)[field + "_internal"] == 1_000_000
    assert library_form.expand_primitive({"kind": "track", field + "_coord": 7}, lib)[field + "_internal"] == 7


@pytest.mark.parametrize(("value", "code"), [
    ("31496", "LENGTH_SYNTAX"), ("0.8mm", "LENGTH_SYNTAX"), (0.5, "FLOAT_QUANTITY"), (True, "LENGTH_SYNTAX"),
    (2**31, "LENGTH_OUT_OF_RANGE")])
def test_coordinate_fields_take_integers_only(value, code):
    for suffix in ("_internal", "_coord"):
        with pytest.raises(library_form.FormError) as error:
            library_form.expand_primitive({"kind": "pad", "x_size" + suffix: value}, "PcbLib", "P")
        assert error.value.code == code and f"P.x_size{suffix}:" in str(error.value)


@pytest.mark.parametrize(("value", "code"), [
    ("0.8 cm", "LENGTH_UNIT_UNKNOWN"), ("wide", "LENGTH_SYNTAX"), ("0.0001mil", "QUANTITY_PRECISION"),
    (None, "LENGTH_SYNTAX"), ("2km", "LENGTH_UNIT_UNKNOWN")])
def test_length_text_is_exact_or_refused(value, code):
    with pytest.raises(library_form.FormError) as error:
        library_form.expand_primitive({"kind": "pad", "x_size": value}, "PcbLib")
    assert error.value.code == code
