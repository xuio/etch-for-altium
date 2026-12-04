from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path


def test_generated_capability_matrix_matches_registry():
    root = Path(__file__).parents[1]
    path = root / "scripts/generate_capability_docs.py"
    spec = spec_from_file_location("capability_docs", path)
    assert spec and spec.loader
    module = module_from_spec(spec); spec.loader.exec_module(module)
    source = root / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs"
    assert (root / "docs/CAPABILITY-MATRIX.md").read_text() == module.render(source)
