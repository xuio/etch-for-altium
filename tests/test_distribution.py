import importlib.util
import hashlib
import json
from pathlib import Path


ROOT = Path(__file__).parents[1]


def load_generator():
    path = ROOT / "scripts/generate_api_surface.py"
    spec = importlib.util.spec_from_file_location("generate_api_surface", path)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def test_generated_api_surface_matches_registry():
    module = load_generator()
    rows = module.actions(ROOT / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs")
    assert (ROOT / "generated/actions.json").read_text() == module.manifest(rows)
    assert (ROOT / "generated/openapi.json").read_text() == module.openapi(rows)
    assert not (ROOT / "src/etch_for_altium/generated_client.py").exists()     # one Python client: ManagedBridge


def test_compatibility_contract_is_capability_based_and_has_no_patch_pin():
    compatibility = json.loads((ROOT / "distribution/compatibility.json").read_text())
    assert compatibility["host"]["major_family"] == 26
    assert compatibility["host"]["strategy"] == "runtime capability and protocol negotiation"
    assert len(compatibility["required_actions"]) >= 8
    raw = json.dumps(compatibility)
    assert "26.8" not in raw
    actions = {row["action"] for row in json.loads((ROOT / "generated/actions.json").read_text())["actions"]}
    assert set(compatibility["required_actions"]) <= actions


def test_release_contains_only_the_native_http_architecture():
    retired = [
        ROOT / "src/etch_for_altium/controller.py",
        ROOT / "src/etch_for_altium/bridge.py",
        ROOT / "src/etch_for_altium/bootstrap.py",
        ROOT / "windows/install-controller.ps1",
        ROOT / "windows/run-controller.py",
    ]
    assert not any(path.exists() for path in retired)
    assert not any((ROOT / "native/delphiscript").glob("*"))


def test_open_source_project_fixture_is_pinned_small_and_licensed():
    fixture = ROOT / "fixtures/open-source/nodemcu-devkit"
    expected = {
        "NODEMCU_ESP12.PrjPCB": "933e4c4cca539041148132a8d02ee6901b4c0c7e0d2093c6082161705737e957",
        "NODEMCU_ESP12.SchDoc": "cd415e8afcc7b47f2a0d7acf1e3a41d2304c4c4f02a70744d710ce24ba09707d",
        "NODEMCU_ESP12.PcbDoc": "5060fb6f0e80af09c8d5af376038a4e55044b28ae1d4dfa6a1fa354a6ea1e2f2",
    }
    for name, digest in expected.items():
        assert hashlib.sha256((fixture / name).read_bytes()).hexdigest() == digest
    assert sum((fixture / name).stat().st_size for name in expected) < 6_000_000
    assert "MIT License" in (fixture / "LICENSE.upstream").read_text()
    readme = (fixture / "README.md").read_text()
    assert "b0f19d6d1c49b6db4aef56ddba789a7f92f6ecce" in readme
    assert "github.com/nodemcu/nodemcu-devkit" in readme
