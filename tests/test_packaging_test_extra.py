"""`pip install -e .[test]` is enough to run the suite: every third-party module that tests/ or the package imports
is a runtime dependency or in the `test` extra."""
from __future__ import annotations

import ast
import re
import sys
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
#: import name -> distribution name, where they differ
DISTRIBUTION = {"PIL": "pillow", "yaml": "pyyaml", "resvg_py": "resvg-py"}


def _requirement_names(requirements: list[str]) -> set[str]:
    return {re.split(r"[\s<>=!~;\[]", item, maxsplit=1)[0].lower() for item in requirements}


def _third_party_imports() -> set[str]:
    local = {path.stem for folder in ("tests", "scripts") for path in (ROOT / folder).rglob("*.py")} | {
        "tests", "etch_for_altium", "altium_automation",
        "etch_lab"}  # etch_lab: optional private lab package (etch_cli imports it when present)
    found: set[str] = set()
    for folder in (ROOT / "tests", ROOT / "src" / "etch_for_altium"):
        for path in folder.rglob("*.py"):
            for node in ast.walk(ast.parse(path.read_text(encoding="utf-8"))):
                if isinstance(node, ast.Import):
                    names = [alias.name for alias in node.names]
                elif isinstance(node, ast.ImportFrom) and node.level == 0 and node.module:
                    names = [node.module]
                else:
                    continue
                found |= {name.split(".")[0] for name in names}
    return {name for name in found if name not in sys.stdlib_module_names and name not in local}


def test_the_test_extra_covers_every_third_party_import():
    project = tomllib.loads((ROOT / "pyproject.toml").read_text(encoding="utf-8"))["project"]
    declared = _requirement_names(project["dependencies"]) | _requirement_names(project["optional-dependencies"]["test"])
    assert {"pytest", "pyyaml"} <= declared
    missing = {name for name in _third_party_imports() if DISTRIBUTION.get(name, name).lower() not in declared}
    assert not missing, f"add to [project.optional-dependencies] test: {sorted(missing)}"


def test_contributing_names_the_test_extra():
    assert 'pip install -e ".[test]"' in (ROOT / "CONTRIBUTING.md").read_text(encoding="utf-8")
