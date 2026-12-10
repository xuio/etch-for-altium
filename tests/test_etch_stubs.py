"""Typed stubs (generated/etch_api, preview): committed == generated, valid Python, canonical names only."""
import ast
import importlib.util
import json
from pathlib import Path

from etch_for_altium import etch_actions, etch_stubs
from etch_for_altium.etch_cli import main as etch_main
from etch_for_altium.etch_mcp_catalog import LEGACY_ACTIONS

ROOT = Path(__file__).parents[1]
STUBS = ROOT / "generated/etch_api"


def test_committed_stubs_are_the_generated_stubs():
    spec = importlib.util.spec_from_file_location("generate_api_surface", ROOT / "scripts/generate_api_surface.py")
    assert spec and spec.loader
    generator = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(generator)
    expected = generator.stub_files((ROOT / "generated/actions.json").read_text(encoding="utf-8"),
                                    (ROOT / "generated/action-params.json").read_text(encoding="utf-8"))
    committed = {path.name: path.read_text(encoding="utf-8") for path in STUBS.glob("*.pyi")}
    assert committed == expected, "generated/etch_api is stale: run scripts/generate_api_surface.py"
    assert etch_stubs.files() == expected      # the installed-package path renders the same text


def test_no_catalogue_param_name_is_a_python_keyword():
    """A keyword param (S14 `break`) makes the typed stub a SyntaxError and crashes etch_code; check both sources."""
    import keyword
    bad = {(row["action"], name) for row in etch_actions.catalogue() for name in (row.get("params") or {})
           if keyword.iskeyword(name)}
    hints = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    bad |= {(action, name) for action, hint in hints.items() if isinstance(hint.get("params"), dict)
            for name in hint["params"] if keyword.iskeyword(name)}
    assert not bad, sorted(bad)


def test_one_typed_function_per_canonical_action_with_a_short_docstring():
    names = {row["action"] for row in etch_actions.catalogue()} - set(LEGACY_ACTIONS)
    seen: set[str] = set()
    for path in STUBS.glob("*.pyi"):
        tree = ast.parse(path.read_text(encoding="utf-8"))
        for node in tree.body:
            if isinstance(node, ast.FunctionDef):
                doc = ast.get_docstring(node)
                assert doc and len(doc) <= etch_stubs.DOC_CHARS, node.name
                assert ast.unparse(node.returns) == "dict[str, Any]", node.name
                seen.add(node.name)
    assert seen == {etch_stubs.function_name(name) for name in names}
    assert not {etch_stubs.function_name(name) for name in LEGACY_ACTIONS} & seen


def test_stub_types_defaults_and_unknown_names():
    text = etch_stubs.stub("altium.selection.get")
    assert "def altium_selection_get(*, page: int = 0, page_size: int = 200, snapshot_id: str = ...)" in text
    assert etch_stubs.stub("outjob.apply") is None and etch_stubs.stub("zz.nope") is None
    row = {"action": "x.y-z", "family": "f", "effect": "write-design", "params": {"t": "test-only"},
           "description": "Does a thing. More words."}
    hint = {"closed": False, "params": {"mode": {"type": "string", "enum": ["a", "b"], "required": True},
                                        "n": {"type": "number"}, "t": {"type": "boolean"}}}
    out = etch_stubs.function(row, hint)
    assert out.startswith("# x.y-z  effect=write-design\ndef x_y_z(*, mode: Literal[\"a\", \"b\"], n: float = ..., "
                          "**extra: Any) -> dict[str, Any]:")
    assert etch_stubs.function(row, None).splitlines()[1] == "def x_y_z(**params: Any) -> dict[str, Any]:"


def test_api_stubs_writes_the_package_and_removes_a_vanished_family(tmp_path, capsys):
    (tmp_path / "etch_api").mkdir()
    (tmp_path / "etch_api/gone.pyi").write_text("")
    assert etch_main(["api", "stubs", "--out", str(tmp_path), "--json"]) == 0
    value = json.loads(capsys.readouterr().out)
    written = {path.name: path.read_text(encoding="utf-8") for path in (tmp_path / "etch_api").glob("*.pyi")}
    assert written == etch_stubs.files() and value["files"] == len(written)
    assert value["functions"] == len(etch_actions.catalogue()) - len(LEGACY_ACTIONS)
