import importlib.util
import json
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("native_binding_upgrade", ROOT / "scripts/native_binding_upgrade.py")
assert SPEC and SPEC.loader
UPGRADE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(UPGRADE)


def test_module_hash_set_is_order_independent_and_case_normalized() -> None:
    expected = UPGRADE.module_set_hash(None, {"Advpcb.dll": "AA", "Support.dll": "BB"})
    assert UPGRADE.module_set_hash(None, {"support.DLL": "bb", "ADVPCB.DLL": "aa"}) == expected
    assert expected.startswith("sha256:") and len(expected) == 71


def test_api_diff_signature_retains_parameter_order_and_normalizes_aliases(tmp_path: Path) -> None:
    document = {"assemblies": [{"interesting_types": [{"full_name": "Fixture.IEngine", "methods": [
        {"name": "Read", "return_type": "Boolean", "parameters": [{"type": "String"}, {"type": "Int32"}]}
    ]}]}]}
    path = tmp_path / "api.json"
    path.write_text(json.dumps(document))
    assert UPGRADE.api_signature_set(path) == {"Fixture.IEngine.Read(System.String,System.Int32)->System.Boolean"}


def test_upgrade_analysis_never_promotes_entries_or_guesses_native_layouts() -> None:
    source = (ROOT / "scripts/native_binding_upgrade.py").read_text()
    assert "manual-rederivation-required" in source
    assert "live proof" in source
    assert "args.bindings.write" not in source


def test_iunknown_method_candidates_rederive_iid_without_invalid_null_dispid() -> None:
    type_row = {"full_name": "Fixture.IEngine", "custom_attributes": [
        {"type": "System.Runtime.InteropServices.GuidAttribute", "fixed_string": "FCBF4527-C49F-4E82-815C-FE4D45DB88E3"},
        {"type": "System.Runtime.InteropServices.InterfaceTypeAttribute", "fixed_int32": 1},
    ]}
    row = UPGRADE.method_row(type_row, {"name": "Address", "return_type": "IntPtr", "parameters": [], "custom_attributes": []})
    assert "disp_id" not in row
    assert row["returns"] == "System.IntPtr"
    assert row["interface_iid"] == type_row["custom_attributes"][0]["fixed_string"]


def test_upgrade_preserves_declared_result_fields_but_not_old_native_identity() -> None:
    row = UPGRADE.proposed_method({"result_field": "model_name", "interface_iid": "old"}, {"method": "Read", "interface_iid": "new"})
    assert row == {"method": "Read", "interface_iid": "new", "result_field": "model_name"}
