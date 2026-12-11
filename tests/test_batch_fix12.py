"""BATCH-FIX12: project lookup without Free Documents (S1), schema.inspect on non-JSON input (S2), DSL pad index
order, and an order-independent copper summary hash."""
from __future__ import annotations

import json
from pathlib import Path
import subprocess

import pytest

from etch_for_altium.copper_ir import net_resource, normalize, summary
from etch_for_altium.design.route import Placement
from etch_for_altium.design.core import DesignError

ROOT = Path(__file__).parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
NM = 1_000_000


def _resolve_body() -> str:
    text = (PLUGIN / "WorkspaceActions.cs").read_text()
    start = text.index("internal static IProject ResolveProject(")
    return text[start:text.index("internal static object Inspect()", start)]


def test_resolve_project_refuses_free_documents_and_misnamed_field():
    body = _resolve_body()
    assert "ProjectLookupCore.MisnamedProjectField(parameters)" in body
    assert "FocusedProject(workspace)" in body and "IWorkspaceHelper.DM_FocusedProject(workspace)\n" not in body
    helper = (PLUGIN / "WorkspaceActions.cs").read_text()
    focused = helper[helper.index("internal static IProject? FocusedProject("):]
    assert "ProjectLookupCore.IsProjectFile(" in focused.split("\n    }\n", 1)[0]


def test_compile_fallback_uses_the_same_focused_project_rule():
    text = (PLUGIN / "WorkspaceActions.cs").read_text()
    assert "project ??= IWorkspaceHelper.DM_FocusedProject(workspace);" not in text
    assert "project ??= FocusedProject(workspace);" in text


def test_schema_inspect_maps_non_json_input_to_a_validation_error():
    actions = (PLUGIN / "SchemaMigrationActions.cs").read_text()
    assert "SchemaMigrationCore.ReadDocument(" in actions
    assert "ProviderDocuments.Read(" not in actions
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/SchemaMigrationCore.cs").read_text()
    read = core[core.index("public static JsonObject ReadDocument("):]
    assert '"SCHEMA_INPUT_NOT_JSON"' in read.split("\n    }\n", 1)[0]
    # Guard maps every SchemaMigrationException (except the 409 codes) to 400.
    assert "catch (SchemaMigrationException error) { throw new ApiException(" in actions


def test_schema_inspect_cli_refuses_project_file_with_named_code(tmp_path: Path):
    if not CLI.exists():
        pytest.skip("release ProviderDataCli is not built")
    source = tmp_path / "Bench1R.PrjPcb"
    source.write_text("[Design]\nVersion=1.0\n")
    run = subprocess.run(["dotnet", str(CLI), "schema-inspect", "--input", str(source)], capture_output=True, text=True,
                         env={**__import__("os").environ, "DOTNET_ROLL_FORWARD": "Major"})
    assert run.returncode == 3, run.stderr
    error = json.loads(run.stderr.strip().splitlines()[-1])["error"]
    assert error["code"] == "SCHEMA_INPUT_NOT_JSON" and "Bench1R.PrjPcb" in error["message"]
    empty = subprocess.run(["dotnet", str(CLI), "schema-inspect", "--input", str(tmp_path / "missing.json")],
                           capture_output=True, text=True, env={**__import__("os").environ, "DOTNET_ROLL_FORWARD": "Major"})
    assert empty.returncode != 0


def test_scaffold_plan_refuses_desired_without_project_or_documents():
    # READONLY-SWEEP4 S3 (job bf9b7f9d): desired {} reached desired.GetProperty("documents") -> KeyNotFound -> 500.
    text = (PLUGIN / "ProjectScaffoldActions.cs").read_text()
    desired = text[text.index("private static JsonElement Desired("):text.index("private static string? FirstString(")]
    assert desired.count("RequireDesiredShape(") >= 3
    assert '"SCAFFOLD_DESIRED_INVALID"' in desired and 'TryGetProperty("documents"' in desired
    assert 'TryGetProperty("project"' in desired


def _ctx_x14() -> dict:
    # BENCH1R-4T flag 3: X1.4 has two GND pads; ctx obstacle row 16 is the pad at x 37.7, row 17 the pad at x 31.3.
    return {"units": "mm", "pads": {"columns": ["pad", "net", "x", "y"], "rows": [["U1.1", "VCC", 1.0, 2.0]]},
            "obstacles": {"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"], "rows": [
                ["pad", "GND", "Top Layer", 37.4, 21.83, 38.0, 22.97, "X1.4"],
                ["pad", "GND", "Top Layer", 31.0, 21.83, 31.6, 22.97, "X1.4"]]}}


def test_pad_index_follows_ctx_row_order():
    placement = Placement.from_context(_ctx_x14())
    assert placement.pad("X1.4#0") == (37_700_000, 22_400_000)
    assert placement.pad("X1.4#1") == (31_300_000, 22_400_000)
    assert placement.pad("U1.1") == (1 * NM, 2 * NM)
    assert placement.pad("U1.1#0") == (1 * NM, 2 * NM)


def test_bare_name_of_multi_pad_designator_is_refused_with_candidates():
    placement = Placement.from_context(_ctx_x14())
    with pytest.raises(DesignError) as caught:
        placement.pad("X1.4")
    assert caught.value.code == "ROUTE_ANCHOR_AMBIGUOUS"
    assert "X1.4#0 (37.7, 22.4)" in str(caught.value) and "X1.4#1 (31.3, 22.4)" in str(caught.value)
    with pytest.raises(DesignError) as unknown:
        placement.pad("X1.4#2")
    assert unknown.value.code == "ROUTE_ANCHOR_UNKNOWN"
    with pytest.raises(DesignError) as bad:
        placement.pad("X1.4#x")
    assert bad.value.code == "ROUTE_ANCHOR_SYNTAX"


def test_pad_index_order_survives_moved():
    placement = Placement.from_context(_ctx_x14()).moved("X1", "1mm", "0mm")
    assert placement.pad("X1.4#0") == (38_700_000, 22_400_000)


def _track(x1, y1, x2, y2, width=400_000):
    return {"kind": "track", "layer": "Top Layer", "width_nm": width, "start_nm": [x1, y1], "end_nm": [x2, y2]}


def test_summary_hash_ignores_member_order():
    members, _ = normalize([_track(0, 0, 1 * NM, 0), _track(0, 2 * NM, 0, 3 * NM),
                            {"kind": "via", "layer": "Multi Layer", "at_nm": [5 * NM, 5 * NM], "diameter_nm": 600_000,
                             "hole_diameter_nm": 300_000, "start_layer": "Top Layer", "stop_layer": "Bottom Layer"}])
    assert summary(members)["hash"] == summary(list(reversed(members)))["hash"]
    assert summary(members[1:] + members[:1])["hash"] == summary(members)["hash"]


def test_net_resource_hash_equals_summary_of_kept_first_order():
    # design.route keeps input copper first, then new legs; merge re-normalizes: same members -> same summary hash.
    kept = [_track(0, 2 * NM, 0, 3 * NM)]
    new = [_track(4 * NM, 0, 5 * NM, 0)]
    merged = net_resource("GND", kept + new)
    assert summary(kept + new)["hash"] == merged["summary"]["hash"] == summary(new + kept)["hash"]


def test_collinear_join_is_documented_and_ignores_pads():
    # BENCH1R-4U flag 2: a via stub 18.7-19.5 and a new stub 19.5-20.8 meeting at a pad centre are one track.
    members, _ = normalize([_track(18_700_000, 0, 19_500_000, 0), _track(19_500_000, 0, 20_800_000, 0)])
    assert [(m["start_nm"], m["end_nm"]) for m in members] == [([18_700_000, 0], [20_800_000, 0])]
    from etch_for_altium import copper_ir
    doc = " ".join((copper_ir.normalize.__doc__ or "").split())
    assert "pads do not block" in doc
