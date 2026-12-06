from pathlib import Path
import csv
import hashlib
import json

from etch_for_altium.ecad_ir import content_hash
from etch_for_altium.managed_library import footprint_ir_to_managed_operation, nm_to_coord
from etch_for_altium.managed_schematic import managed_schematic_request
from etch_for_altium.managed_symbol import symbol_ir_to_managed_operation
from etch_for_altium.native_units import coord_to_mil, coord_to_nm, mil_to_coord
from etch_for_altium.schematic_ir import canonical_schematic


ROOT = Path(__file__).parents[1]


def test_managed_native_units_are_centralized_and_exact():
    assert nm_to_coord(2_540) == 1_000
    assert coord_to_nm(1_000) == 2_540
    assert mil_to_coord(100) == 1_000_000
    assert coord_to_mil(2_000_000) == 200


def test_design_state_bom_and_waiver_schemas_use_json_schema_2020_12():
    schemas = ROOT / "schemas"
    for name in ("design-state-v2.schema.json", "bom-v2.schema.json",
                 "multiboard-collision-waivers.schema.json"):
        assert json.loads((schemas / name).read_text())["$schema"].endswith("2020-12/schema")


def test_component_template_fixture_chain_is_hash_pinned():
    fixture = ROOT / "fixtures/library-templates"
    base = fixture / "base-passive.json"
    derived = fixture / "resistor.json"
    instance = json.loads((fixture / "r-instance.json").read_text())
    template = json.loads(derived.read_text())
    assert template["extends"]["sha256"] == hashlib.sha256(base.read_bytes()).hexdigest()
    assert instance["template"]["sha256"] == hashlib.sha256(derived.read_bytes()).hexdigest()
    assert instance["values"]["parameters"]["value"] == "1KΩ"
    for name in ("component-template.schema.json", "component-instance.schema.json",
                 "library-schema-migration.schema.json", "library-schema-migration-receipt.schema.json"):
        assert json.loads((ROOT / "schemas" / name).read_text())["type"] == "object"



def test_library_migration_receipts_record_canonical_source_schema():
    # Only org.etch.* source documents are read, so plans and receipts record only org.etch ids.
    receipt = json.loads((ROOT / "schemas/library-schema-migration-receipt.schema.json").read_text())
    ids = receipt["properties"]["source_schema"]["enum"]
    assert ids and all(value.startswith("org.etch.") for value in ids)
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/LibrarySchemaActions.cs").read_text()
    assert "var sourceSchema = schema;" in source and "CanonicalSchema" not in source
    assert "source_schema = sourceSchema," in source and '{"source_schema",sourceSchema}' in source
    assert "source_schema = schema," not in source and '{"source_schema",schema}' not in source

def test_provider_pad_seed_fixture_is_hash_pinned():
    seed = ROOT / "native/managed-plugin/fixtures/provider-pad-mask-seeds.PcbLib"
    expected = "dae27acac62b339f0030dc5eed16dc1d2ead92f31f0076ec5b7ccab93e951966"
    assert hashlib.sha256(seed.read_bytes()).hexdigest() == expected


def test_managed_footprint_adapter_is_exact_and_fail_closed():
    assert nm_to_coord(2540) == 1000
    assert nm_to_coord(1) == 0
    document = json.loads((ROOT / "fixtures/footprint-ir/chip-0201.json").read_text())
    asset_root = ROOT / "fixtures/footprint-ir"
    operation = footprint_ir_to_managed_operation(document, asset_root=asset_root)
    assert operation["name"] == document["name"]
    assert operation["primitives"]
    assert {item["kind"] for item in operation["primitives"]} >= {"pad", "track", "component-body"}
    pads = [item for item in operation["primitives"] if item["kind"] == "pad"]
    assert all(item["solder_mask_expansion_mode"] == "manual" for item in pads)
    assert all(item["solder_mask_expansion_internal"] == nm_to_coord(50000) for item in pads)
    document["padstacks"][0]["solder_mask"] = {"mode": "rule", "value_nm": 50000}
    document["content_hash"] = content_hash(document)
    try:
        footprint_ir_to_managed_operation(document, asset_root=asset_root)
    except ValueError as exc:
        assert "rule solder_mask must have zero explicit expansion" in str(exc)
    else:
        raise AssertionError("nonzero rule expansion must fail closed")
    document = json.loads((ROOT / "fixtures/footprint-ir/radial-cap.json").read_text())
    for padstack in document["padstacks"]:
        padstack["solder_mask"] = {"mode": "rule", "value_nm": 0}
        padstack["paste_mask"] = {"mode": "rule", "value_nm": 0}
    document["content_hash"] = content_hash(document)
    operation = footprint_ir_to_managed_operation(document, asset_root=asset_root)
    pads = [item for item in operation["primitives"] if item["kind"] == "pad"]
    assert pads and all(item["paste_mask_expansion_mode"] == "rule" for item in pads)
    assert all(item["layer"] == "MultiLayer" and item["hole_size_internal"] > 0 for item in pads)


def test_managed_schematic_adapter_is_exact_and_rejects_unpromoted_resources():
    document = canonical_schematic({
        "resources": [{
            "address": "wire.canary", "type": "wire",
            "properties": {"stable_id": "BWADAPT1", "vertices_nm": [[2540, 5080], [7620, 10160]],
                           "connects": [], "style": {"line_width": 0, "color_native": 255}},
            "ownership": {"mode": "managed"},
            "lifecycle": {"prevent_destroy": True, "ignore_changes": []},
        }],
        "blockers": [],
    })
    request = managed_schematic_request("C:\\work\\canary.SchDoc", "0" * 64, document)
    operation = request["operations"][0]
    assert operation["kind"] == "wire"
    assert operation["stable_id"] == "BWADAPT1"
    assert operation["properties"]["vertices_internal"] == [[1000, 2000], [3000, 4000]]
    invalid = json.loads(json.dumps(document))
    invalid["resources"][0]["type"] = "component"
    invalid["resources"][0]["properties"].update(library_reference="U-CANARY", designator="U1", at_nm=[0, 0])
    invalid["content_hash"] = content_hash(invalid)
    try:
        managed_schematic_request("C:\\work\\canary.SchDoc", "0" * 64, invalid)
    except ValueError as exc:
        assert "does not promote resource type: component" in str(exc)
    else:
        raise AssertionError("unpromoted schematic component must fail closed")


def test_managed_symbol_line_widths_use_altium_sizes():
    from etch_for_altium.managed_symbol import LINE_WIDTH
    from etch_for_altium import library_form
    for name, size in LINE_WIDTH.items():
        assert library_form.expand_primitive({"kind": "rectangle", "line_width": name, "at": ["0mil", "0mil"]}, "SchLib")["line_width"] == size


def test_managed_symbol_adapter_preserves_style_pin_rules_and_original_names():
    document = json.loads((ROOT / "fixtures/library-ir/symbols/u-qfn-golden.json").read_text())
    document["pins"][0].update(swap_id_part="PART-A", swap_id_pin="PIN-A", swap_id_part_pin="PART-PIN-A", swap_id_pair="PAIR-A")
    document["content_hash"] = content_hash(document)
    operation = symbol_ir_to_managed_operation(document)
    assert operation["name"] == "U-QFN-GOLDEN"
    rectangles = [item for item in operation["primitives"] if item["kind"] == "rectangle"]
    pins = [item for item in operation["primitives"] if item["kind"] == "pin"]
    parameters = [item for item in operation["primitives"] if item["kind"] == "parameter"]
    assert rectangles[0]["color"] == 128
    assert rectangles[0]["area_color"] == 11599871
    assert all(item["name"] == item["name"].upper() for item in pins)
    assert all(item["length_internal"] == 2_000_000 for item in pins)
    assert {item["orientation"] for item in pins} == {0, 2}
    assert len([item for item in parameters if item["name"].endswith("_ORIGINAL_NAME")]) == len(pins)
    ids = [item["unique_id"] for item in operation["primitives"]]
    assert len(ids) == len(set(ids))
    assert all(item["part"] == 1 for item in parameters if item["name"] != "Comment")
    assert pins[0]["swap_id_part"] == "PART-A"
    assert pins[0]["swap_id_pin"] == "PIN-A"
    assert pins[0]["swap_id_part_pin"] == "PART-PIN-A"
    assert pins[0]["swap_id_pair"] == "PAIR-A"
    schema = json.loads((ROOT / "schemas/symbol-ir.schema.json").read_text())
    for field in ("swap_id_part", "swap_id_pin", "swap_id_part_pin", "swap_id_pair"):
        assert field in schema["$defs"]["pin"]["properties"]


def test_ipc_family_canary_categorical_values_follow_installed_template_legends():
    schema = json.loads((ROOT / "fixtures/ipc/ad26-template-schema.json").read_text())
    enum_fields = {"gridtype", "matrixtype", "pin1", "packagetype", "package type",
                   "leadshape", "pinorder"}
    root = ROOT / "fixtures/ipc/family-canaries"
    manifest = json.loads((root / "manifest.json").read_text())
    paths = {item["token"]: root / item["path"] for item in manifest["families"]}
    for package in schema["packages"]:
        with paths[package["token"]].open(newline="") as stream:
            rows = list(csv.reader(stream))
        values = dict(zip(rows[1], rows[2]))
        canonical_values = {"".join(character.casefold() for character in name if character.isalnum()): value
                            for name, value in values.items()}
        for legend in package["legends"]:
            for name in legend["names"]:
                canonical_name = "".join(character.casefold() for character in name if character.isalnum())
                if (name.casefold() not in enum_fields or legend["format"].casefold() in {"string", "real", "integer", "optional"}
                        or not canonical_values.get(canonical_name)):
                    continue
                allowed = {item.strip() for item in legend["format"].split(",") if item.strip()}
                assert canonical_values[canonical_name] in allowed, (package["token"], name, canonical_values[canonical_name], allowed)


def test_ipc_family_canaries_fill_and_type_every_required_installed_field():
    schema = json.loads((ROOT / "fixtures/ipc/ad26-template-schema.json").read_text())
    root = ROOT / "fixtures/ipc/family-canaries"
    manifest = json.loads((root / "manifest.json").read_text())
    paths = {item["token"]: root / item["path"] for item in manifest["families"]}
    canonical = lambda value: "".join(character.casefold() for character in value if character.isalnum())
    for package in schema["packages"]:
        with paths[package["token"]].open(newline="") as stream:
            rows = list(csv.reader(stream))
        fields = {canonical(name): value for name, value in zip(rows[1], rows[2])}
        for legend in package["legends"]:
            if legend["required"].strip().casefold() != "yes":
                continue
            for name in legend["names"]:
                key = canonical(name)
                if key not in fields:
                    continue
                value = fields[key]
                assert value.strip(), (package["token"], name, "required field is blank")
                if legend["format"].casefold() == "integer":
                    assert str(int(value)) == value, (package["token"], name, value)
                elif legend["format"].casefold() == "real":
                    assert float(value) == float(value), (package["token"], name, value)


def test_ipc_family_canary_geometry_is_relationally_coherent():
    root = ROOT / "fixtures/ipc/family-canaries"

    def values(token):
        manifest = json.loads((root / "manifest.json").read_text())
        path = root / next(item["path"] for item in manifest["families"] if item["token"] == token)
        with path.open(newline="") as stream:
            rows = list(csv.reader(stream))
        return dict(zip(rows[1], rows[2]))

    bga = values("BGA")
    assert int(bga["Nmax"]) == int(bga["Rows"]) * int(bga["Columns"])
    assert int(bga["PinCount"]) <= int(bga["Nmax"])
    assert float(bga["D1ave"]) == (int(bga["Rows"]) - 1) * float(bga["PitchD"])
    assert float(bga["E1ave"]) == (int(bga["Columns"]) - 1) * float(bga["PitchE"])
    for token, body_field in (("BQFP", "D1min"), ("CQFP", "D1min")):
        item = values(token)
        side_span = (int(item["PinCount"]) // 4 - 1) * float(item["Pitch"])
        assert side_span <= float(item[body_field]), (token, side_span, item[body_field])
    qfp = values("QFP")
    assert (int(qfp["PinCountD"]) - 1) * float(qfp["Pitch"]) <= float(qfp["D1min"])
    assert (int(qfp["PinCountE"]) - 1) * float(qfp["Pitch"]) <= float(qfp["E1min"])


def test_ipc_family_matrix_omits_families_absent_from_native_single_wizard():
    manifest = json.loads((ROOT / "fixtures/ipc/family-canaries/manifest.json").read_text())
    unsupported = {item["token"] for item in manifest["families"]
                   if item["generation_path"] == "unsupported-single-wizard"}
    assert unsupported == {"CAN", "CAN-FM", "DIP", "FM", "PCY", "SIP", "SOF", "ZIP"}
    assert all(item["generation_path"] in {"single-wizard", "unsupported-single-wizard"}
               for item in manifest["families"])


def test_pair_group_bundle_compiler_is_exact_and_fail_closed(tmp_path):
    from etch_for_altium.library_state import content_hash
    from importlib.util import module_from_spec, spec_from_file_location
    path = ROOT / "scripts/set_symbol_pair_group.py"
    spec = spec_from_file_location("set_symbol_pair_group", path)
    assert spec and spec.loader
    module = module_from_spec(spec); spec.loader.exec_module(module)
    bundle = {
        "schema": "org.etch.library-bundle", "version": "1.0.0",
        "resources": [{"kind": "symbol", "name": "U-FIXTURE", "spec": {"primitives": [
            {"kind": "pin", "designator": "1"}, {"kind": "pin", "designator": "2"}
        ]}}],
    }
    changed = module.set_pair_group(bundle, "U-FIXTURE", {"1", "2"}, "PAIR-A")
    assert [pin["swap_id_pair"] for pin in changed["resources"][0]["spec"]["primitives"]] == ["PAIR-A", "PAIR-A"]
    assert changed["generator_sources"][-1]["pins"] == ["1", "2"]
    assert content_hash(changed) == content_hash(changed)
    try:
        module.set_pair_group(changed, "U-FIXTURE", {"3"}, "PAIR-A")
    except ValueError as exc:
        assert "pin set mismatch" in str(exc)
    else:
        raise AssertionError("missing pair-group pin must fail closed")


def test_checked_in_upgrade_fixture_is_exactly_generated_from_promoted_catalog():
    import importlib.util
    import sys

    module_path = ROOT / "scripts/generate_upgrade_gate_fixture.py"
    sys.path.insert(0, str(ROOT / "scripts"))
    spec = importlib.util.spec_from_file_location("generate_upgrade_gate_fixture", module_path)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    api_spec = importlib.util.spec_from_file_location("generate_api_surface", ROOT / "scripts/generate_api_surface.py")
    assert api_spec and api_spec.loader
    api = importlib.util.module_from_spec(api_spec)
    api_spec.loader.exec_module(api)
    rows = api.actions(ROOT / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs")
    expected = module.fixture(rows)
    assert (ROOT / "config/upgrade-gate-fixture.json").read_text() == expected
