"""pcb.initialize: vertices_nm is required and refused before any file is touched.

Without vertices_nm the handler used to create the PcbDoc, clear it and then fail on
JsonElement.GetProperty with a bare KeyNotFoundException ("The given key was not present in the
dictionary."), reported as PCB_INITIALIZE_ROLLED_BACK, while the schema called the field optional.
"""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PCB_ACTIONS = ROOT / "native/managed-plugin/src/Etch.Plugin/PcbActions.cs"


def _initialize_body() -> str:
    source = PCB_ACTIONS.read_text(encoding="utf-8")
    start = source.index("internal static object Initialize(IClient client, JsonElement parameters)")
    end = source.index("private static bool IsInheritedDesignContent", start)
    return source[start:end]


def test_vertices_nm_is_required_in_the_generated_schema():
    hints = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]["pcb.initialize"]
    assert hints["params"]["vertices_nm"].get("required") is True
    assert hints["params"]["vertices_nm"].get("type") == "array"
    assert hints["errors"].get("FIELD_REQUIRED") == 400
    assert hints["errors"].get("VERTICES_REQUIRED") == 400


def test_missing_vertices_are_refused_before_any_file_write():
    body = _initialize_body()
    check = re.search(r'JsonFields\.Require\(\s*parameters\s*,[^;]*"vertices_nm"', body)
    assert check, "pcb.initialize must require vertices_nm up front"
    kind = body.index('"VERTICES_REQUIRED"')
    for write in ("Directory.CreateDirectory(", "File.Copy(", "CreateNativeDocument(", "ClosePcbPath("):
        assert max(check.start(), kind) < body.index(write), f"vertices_nm checked after {write}"


def test_no_bare_get_property_on_parameters():
    # GetProperty throws KeyNotFoundException; every parameter read must go through a checked path.
    assert 'parameters.GetProperty("' not in _initialize_body()
