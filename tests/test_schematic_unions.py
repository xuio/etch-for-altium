"""schematic.unions.inspect/plan/apply (gap S14): SchDoc union census, create and break.

Read route: the record field UnionIndex through ISch_BasicContainer.ExportToParameters. Write route: the SDK
iterator hands out COM RCWs (System.__ComObject on 26.12.2.9), so the setter is resolved by typed interface tests
in order: the COM-visible SCHInterfaces.IGraphicalObject.SetState_UnionIndex, then the engine class
Altium.Sch.DataModel.EngineObjects.SchGraphicalObject.SetState_UnionIndex; neither = 501 before any change. The
SDK SCH.ISch_* projection has no union member. No union manager, no process call, no reflection. The pure planner
(SchematicUnionPlanCore) is exercised through ProviderDataCli; the route resolver (SchUnionWriteRouteCore) through
tools/AltiumCastTests (tests/test_altium_type_tests.py, __ComObject-shaped fake).
"""
from __future__ import annotations

import json
import re
from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = PLUGIN / "SchematicUnionActions.cs"
SHA = "a" * 64


def _text(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def _members():
    return [
        {"unique_id": "AAAA", "object_id": 1, "union_index": 0, "locked": False},
        {"unique_id": "BBBB", "object_id": 2, "union_index": 0, "locked": False},
        {"unique_id": "CCCC", "object_id": 3, "union_index": 0, "locked": False},
        {"unique_id": "DDDD", "object_id": 4, "union_index": 2, "locked": False},
        {"unique_id": "EEEE", "object_id": 5, "union_index": 2, "locked": False},
        {"unique_id": "LLLL", "object_id": 6, "union_index": 0, "locked": True},
        {"unique_id": "DUPE", "object_id": 7, "union_index": 0, "locked": False},
        {"unique_id": "DUPE", "object_id": 8, "union_index": 0, "locked": False},
    ]


def _spec(request, members=None, source=SHA, **extra):
    return {"source_sha256": source, "members": members if members is not None else _members(), "request": request, **extra}


def test_catalogue_declares_inspect_plan_read_only_and_apply_mutating():
    catalogue = _text(PLUGIN / "CapabilityCatalog.cs")
    for name, mutating in (("inspect", "false"), ("plan", "false"), ("apply", "true")):
        row = re.search(rf'new\("schematic\.unions\.{name}", "schematic", "available", (true|false),', catalogue)
        assert row and row.group(1) == mutating, name


def test_dispatch_and_worker_compile():
    dispatch = _text(PLUGIN / "ManagedActions.cs")
    for name, method in (("inspect", "Inspect"), ("plan", "Plan"), ("apply", "Apply")):
        assert f'"schematic.unions.{name}" => SchematicUnionActions.{method}(client, parameters)' in dispatch
    worker = _text(ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj")
    assert 'Include="..\\Etch.Plugin\\SchematicUnionActions.cs"' in worker


def test_source_uses_typed_routes_only():
    source = _text(SOURCE)
    assert "ExportToParameters()" in source
    assert "ReadOnlyDocumentGuard.Begin(" in source
    assert "READ_ONLY_INSPECTION_MUTATED_FILE" in source
    # S14-UNION-COM1: the iterator objects are COM RCWs, so a class cast alone can never match live; the COM
    # interface route comes first, the engine class second, both as typed `is` tests through the resolver.
    assert "is not Altium.Sch.DataModel.EngineObjects.SchGraphicalObject" not in source
    assert "SchUnionWriteRouteCore.Resolve(" in source
    com = source.index("native is SCHInterfaces.IGraphicalObject graphical")
    engine = source.index("native is Altium.Sch.DataModel.EngineObjects.SchGraphicalObject engine")
    assert com < engine
    assert "runtime_type" in source and "routes = WriteRoutes.Select(" in source
    for forbidden in ("Edp.", "IUnionManager", "UnionManager.", "OptionalRe(", "RunProcess", "ManageUnions\""):
        assert forbidden not in source, forbidden
    # every write path is guarded: refuse before change, backup, rollback with a verified hash, fault hook after save
    for needle in ("SCH_UNION_WRITE_UNAVAILABLE", "SCH_UNION_APPLY_ROLLED_BACK", "ROLLBACK_FAILED",
                   "SCH_UNION_FAULT_INJECTED", "SCH_UNION_READBACK_MISMATCH", "SchematicUnionPlanCore.Verify("):
        assert needle in source, needle
    assert source.index("SCH_UNION_WRITE_UNAVAILABLE") < source.index("Backup(path)")


def test_params_schema_example_and_mcp_kind():
    flat = json.dumps(json.loads(_text(ROOT / "fixtures/action-schemas/params.json")))
    for name in ("inspect", "plan", "apply"):
        assert f'"schematic.unions.{name}"' in flat
    capabilities = _text(ROOT / "src/etch_for_altium/etch_mcp_capabilities.py")
    assert re.search(r"'schematic\.unions\.inspect': _d\('read',", capabilities)
    assert re.search(r"'schematic\.unions\.plan': _d\('read',", capabilities)
    assert re.search(r"'schematic\.unions\.apply': _d\('write-design',", capabilities)


def test_documented():
    api = _text(ROOT / "docs/MANAGED-API.md")
    for name in ("inspect", "plan", "apply"):
        assert f"schematic.unions.{name}" in api
    assert "SetState_UnionIndex" in api
    assert "no public schematic union write route" not in api
    changelog = _text(ROOT / "CHANGELOG.md")
    assert "schematic.unions.apply" in changelog
    assert "Create/break is not offered" not in changelog


def test_plan_create_assigns_next_index_and_hash_binds_snapshot():
    create = {"create": [["aaaa", "BBBB", "CCCC"]]}
    first, again, drift_source, drift_member = run_json("schematic-unions-plan", [
        _spec(create), _spec(create), _spec(create, source="b" * 64),
        _spec(create, members=[dict(m, union_index=0) if m["unique_id"] == "EEEE" else m for m in _members()]),
    ])
    assert first["created"] == [3] and first["broken"] == []
    assert [(a["unique_id"], a["object_id"], a["from"], a["to"]) for a in first["assignments"]] == [
        ("AAAA", 1, 0, 3), ("BBBB", 2, 0, 3), ("CCCC", 3, 0, 3)]
    after = {u["union_index"]: u["member_count"] for u in first["unions_after"]}
    assert after == {2: 2, 3: 3}
    assert re.fullmatch(r"[0-9a-f]{64}", first["if_hash"].removeprefix("sha256:"))
    assert again["if_hash"] == first["if_hash"]
    assert drift_source["if_hash"] != first["if_hash"]
    assert drift_member["if_hash"] != first["if_hash"]


def test_plan_break_then_create_reuses_members_not_index():
    (plan,) = run_json("schematic-unions-plan", [_spec({"break_indexes": [2], "create": [["DDDD", "AAAA"]]})])
    assert plan["broken"] == [2] and plan["created"] == [3]
    moves = {a["unique_id"]: (a["from"], a["to"]) for a in plan["assignments"]}
    assert moves == {"DDDD": (2, 3), "AAAA": (0, 3), "EEEE": (2, 0)}
    assert [u["union_index"] for u in plan["unions_after"]] == [3]


def test_plan_break_only():
    (plan,) = run_json("schematic-unions-plan", [_spec({"break_indexes": [2]})])
    assert plan["created"] == [] and plan["unions_after"] == []
    assert sorted(a["unique_id"] for a in plan["assignments"]) == ["DDDD", "EEEE"]


def test_plan_refusals():
    cases = [
        ({}, "UNION_REQUEST_EMPTY", 400),
        ({"create": [["AAAA"]]}, "UNION_CREATE_TOO_SMALL", 400),
        ({"create": [["AAAA", "aaaa"]]}, "UNION_MEMBER_REPEATED", 400),
        ({"create": [["AAAA", "ZZZZ"]]}, "UNION_MEMBER_NOT_FOUND", 404),
        ({"create": [["AAAA", "DUPE"]]}, "UNION_MEMBER_AMBIGUOUS", 422),
        ({"create": [["AAAA", "DDDD"]]}, "UNION_MEMBER_ALREADY_IN_UNION", 409),
        ({"create": [["AAAA", "LLLL"]]}, "UNION_MEMBER_LOCKED", 409),
        ({"create": [["AAAA", "BBBB"], ["BBBB", "CCCC"]]}, "UNION_MEMBER_REPEATED", 400),
        ({"create": "AAAA"}, "UNION_CREATE_INVALID", 400),
        ({"break_indexes": [0]}, "UNION_INDEX_INVALID", 400),
        ({"break_indexes": [2, 2]}, "UNION_BREAK_REPEATED", 400),
        ({"break_indexes": [9]}, "UNION_NOT_FOUND", 404),
        ({"break_indexes": "2"}, "UNION_INDEX_INVALID", 400),
    ]
    results = run_json("schematic-unions-plan", [_spec(request) for request, _, _ in cases])
    for (request, code, status), result in zip(cases, results):
        assert (result.get("code"), result.get("status")) == (code, status), (request, result)


def test_old_break_param_is_refused_with_new_name():
    """`break` is a Python keyword (it broke the generated etch_api stub); the param is `break_indexes`."""
    (result,) = run_json("schematic-unions-plan", [_spec({"break": [2]})])
    assert (result.get("code"), result.get("status")) == ("UNKNOWN_FIELD", 400), result
    assert "break_indexes" in result["error"]
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/SchematicUnionActions.cs").read_text(encoding="utf-8")
    assert source.count("RefuseRenamed(parameters);") == 2   # plan and apply, before JsonFields.Only


def test_plan_verify_reports_readback_mismatch():
    reopened_ok = [dict(m, union_index=3) if m["unique_id"] in ("AAAA", "BBBB", "CCCC") else m for m in _members()]
    reopened_bad = [dict(m, union_index=3) if m["unique_id"] in ("AAAA", "BBBB") else m for m in _members()]
    good, bad = run_json("schematic-unions-plan", [
        _spec({"create": [["AAAA", "BBBB", "CCCC"]]}, reopened=reopened_ok),
        _spec({"create": [["AAAA", "BBBB", "CCCC"]]}, reopened=reopened_bad),
    ])
    assert good["mismatches"] == []
    assert bad["mismatches"] and any("CCCC" in value for value in bad["mismatches"])
