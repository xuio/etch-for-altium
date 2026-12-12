"""One pagination shape (limit, page -> paging {limit, page, truncated, next_page, hint}) on every native read that
pages, the old native names accepted as aliases for one release, on MCP and `etch call` alike."""
from __future__ import annotations

import pytest

from etch_for_altium import etch_daily, etch_mcp_catalog, etch_ops, etch_paging


@pytest.mark.parametrize("action,params,native", [
    ("altium.selection.get", {"limit": 50, "page": 2}, {"page_size": 50, "page": 2}),
    ("schematic.inspect", {"path": "a.SchDoc", "limit": 100, "page": 3}, {"path": "a.SchDoc", "page_limit": 100, "page_offset": 300}),
    ("project.compile_diagnostics", {"limit": 10}, {"page_limit": 10}),
    ("pcb.routing.context", {"path": "b.PcbDoc", "limit": 40}, {"path": "b.PcbDoc", "max_rows": 40}),
    ("pcb.routing.paths.check", {"limit": 5, "page": 0}, {"max_violations": 5}),
    ("pcb.query", {"expression": "IsPad", "limit": 20}, {"expression": "IsPad", "limit": 20}),
    ("pcb.board.inspect", {"path": "b.PcbDoc"}, {"path": "b.PcbDoc"}),
])
def test_shared_names_map_to_each_actions_own_params(action, params, native) -> None:
    out, spec = etch_paging.to_native(action, params)
    assert out == native
    assert (spec is None) == (action not in etch_paging.NATIVE)


@pytest.mark.parametrize("action,old", [("altium.selection.get", "page_size"), ("pcb.routing.context", "max_rows"),
                                        ("schematic.inspect", "page_limit")])
def test_old_names_are_aliases_for_one_release(action, old) -> None:
    out, spec = etch_paging.to_native(action, {old: 7})
    assert out == {old: 7} and spec["aliases"] == {old: "limit"} and spec["limit"] == 7
    with pytest.raises(etch_daily.InputError, match="not both"):
        etch_paging.to_native(action, {old: 7, "limit": 7})


def test_invalid_and_unservable_pages_are_refused() -> None:
    for bad in ({"limit": 0}, {"limit": True}, {"page": -1}, {"limit": "5"}):
        with pytest.raises(etch_daily.InputError):
            etch_paging.to_native("pcb.query", bad)
    with pytest.raises(etch_daily.InputError, match="page needs limit"):
        etch_paging.to_native("schematic.inspect", {"page": 1})
    with pytest.raises(etch_daily.InputError, match="narrow the read"):
        etch_paging.to_native("pcb.routing.context", {"limit": 10, "page": 1})


@pytest.mark.parametrize("action,result,truncated", [
    ("pcb.query", {"matches": [1], "truncated": True}, True),
    ("pcb.query", {"matches": [1], "truncated": False}, False),
    ("altium.selection.get", {"page": {"page": 0, "next_page": 1}, "objects": []}, True),
    ("altium.selection.get", {"page": {"page": 0, "next_page": None}, "objects": []}, False),
    ("schematic.inspect", {"primitives_page": {"next_offset": 100}}, True),
    ("pcb.routing.context", {"pads": {"columns": ["pad"], "rows": [["U1-1"]], "total": 9}}, True),
    ("pcb.routing.context", {"pads": {"columns": ["pad"], "rows": [["U1-1"]]}}, False),
])
def test_paging_reports_truncation_in_one_shape(action, result, truncated) -> None:
    _, spec = etch_paging.to_native(action, {"limit": 1})
    paging = etch_paging.annotate({"status": "succeeded", "result": result}, spec)["result"]["paging"]
    assert paging["truncated"] is truncated and paging["limit"] == 1 and paging["page"] == 0
    assert ("hint" in paging) is truncated
    if truncated:
        assert paging["next_page"] == (1 if spec["pageable"] else None)
        # a read without a native page and with a row total names complete next calls (BATCH-FIX17 F19)
        assert ("next_calls" in paging) is (not spec["pageable"] and action == "pcb.routing.context")
        if "next_calls" in paging:
            assert paging["total"] == 9 and paging["next_calls"] == [{"limit": 9}]


def test_catalogue_guard_accepts_the_shared_names() -> None:
    params = etch_mcp_catalog.enforce(etch_mcp_catalog.Call("action", "pcb.routing.context",
                                                            {"path": "C:/w/b.PcbDoc", "limit": 10}), "full")
    assert params["limit"] == 10
    with pytest.raises(etch_mcp_catalog.PolicyRefusal):
        etch_mcp_catalog.enforce(etch_mcp_catalog.Call("action", "pcb.board.inspect", {"path": "C:/w/b.PcbDoc",
                                                                                        "limit": 10}), "full")


def test_the_job_route_maps_and_annotates(tmp_path) -> None:
    seen: dict = {}

    class Bridge:
        def call_job(self, action, params, idempotency_key=None):
            seen.update(params)
            return {"status": "succeeded", "result": {"violations": [1, 2], "truncated": True}}
    from types import SimpleNamespace
    settings = SimpleNamespace(state_dir=tmp_path, host_work_root="C:/w")
    job = etch_ops.call_job_file_result(Bridge(), settings, "pcb.routing.paths.check", {"primitives": [], "limit": 2})
    assert seen == {"primitives": [], "max_violations": 2}
    assert job["result"]["paging"]["truncated"] is True and "narrow the read" in job["result"]["paging"]["hint"]


def _records(n: int) -> list[dict]:
    return [{"kind": "Pad", "designator": f"U{i}", "net": None if i else "GND",
             "locator": {"identity": "unique_id", "unique_id": f"U{i:04d}", "fingerprint_sha256": "ab" * 32}}
            for i in range(n)]


def test_compact_multi_row_reads_are_columnar_without_locators() -> None:
    from etch_for_altium import mcp_server
    job = {"status": "succeeded", "result": {"expression": "IsPad", "matches": _records(3), "truncated": False}}
    shaped = mcp_server._shape_job(job, {"verbose": False, "fields": [], "name": "pcb.query"})
    table = shaped["result"]["matches"]
    assert table["columns"] == ["kind", "designator", "net"]
    assert table["rows"] == [["Pad", "U0", "GND"], ["Pad", "U1", None], ["Pad", "U2", None]]
    assert "locator" in shaped["result"]["columns_omitted"]
    assert mcp_server._shape_job(job, {"verbose": True, "fields": [], "name": "pcb.query"})["result"]["matches"] == _records(3)


def test_locators_come_back_when_fields_names_them() -> None:
    from etch_for_altium import mcp_server
    job = {"status": "succeeded", "result": {"matches": _records(2), "expression": "IsPad"}}
    shaped = mcp_server._shape_job(job, {"verbose": False, "fields": ["locator"], "name": "sch.query"})
    assert shaped["result"]["matches"]["columns"][-1] == "locator"
    assert "expression" in shaped["fields_omitted"] and "columns_omitted" not in shaped["result"]


def test_single_rows_and_other_actions_keep_row_objects() -> None:
    from etch_for_altium import etch_paging
    assert etch_paging.columnar({"matches": _records(1)}, "pcb.query") == ({"matches": _records(1)}, [])
    assert etch_paging.columnar({"matches": _records(3)}, "pcb.board.inspect")[1] == []


def test_cli_compact_call_and_mcp_shape_alike() -> None:
    from etch_for_altium import mcp_server
    job = {"status": "succeeded", "result": {"violations": [{"kind": "c", "net": "A"}, {"kind": "c", "net": "B"}],
                                             "truncated": True}}
    _, spec = etch_paging.to_native("pcb.routing.paths.check", {"limit": 2})
    job = etch_paging.annotate(job, spec)
    shaped = mcp_server._shape_job(job, {"verbose": False, "fields": [], "name": "pcb.routing.paths.check"})
    assert shaped["result"]["violations"] == {"columns": ["kind", "net"], "rows": [["c", "A"], ["c", "B"]]}
    assert shaped["result"]["paging"]["truncated"] is True


def test_describe_names_the_shared_paging_params() -> None:
    from etch_for_altium import mcp_server
    paging = mcp_server.describe_reply({"name": "pcb.routing.context"})["paging"]
    assert paging["params"] == {"limit": "alias of max_rows"} and "truncated" in paging["reply"]
    assert mcp_server.describe_reply({"name": "altium.selection.get"})["paging"]["params"] == {
        "limit": "alias of page_size", "page": "alias of page"}


def _ctx_reply(rows: int, total: int) -> dict:
    return {"status": "succeeded", "result": {"obstacles": {"columns": ["kind"], "rows": [["via"]] * rows, "total": total}}}


def test_complete_rereads_a_cut_routing_context_once() -> None:
    """PLANEAUTO1 (CALIB3 Flag 1), used only by the copper check's own read (PLANEAUTO1B): no limit asked -> a cut pcb.routing.context reply (400 of 821) is read once more
    with limit = total; an explicit limit is kept as asked (still cut, still says so)."""
    calls = []

    def call(params):
        calls.append(params)
        return _ctx_reply(params["max_rows"], 821)
    params, spec = etch_paging.to_native("pcb.routing.context", {"path": "b.PcbDoc"})
    job = etch_paging.complete(_ctx_reply(400, 821), spec, params, call)
    assert calls == [{"path": "b.PcbDoc", "max_rows": 821}]
    assert len(job["result"]["obstacles"]["rows"]) == 821
    assert job["result"]["paging"]["truncated"] is False and job["result"]["paging"]["completed"] == [400, 821]
    params, spec = etch_paging.to_native("pcb.routing.context", {"path": "b.PcbDoc", "limit": 400})
    kept = etch_paging.complete(_ctx_reply(400, 821), spec, params, call)
    assert len(calls) == 1 and kept["result"]["paging"]["truncated"] is True
    params, spec = etch_paging.to_native("pcb.query", {"expr": "IsVia"})
    assert "completed" not in etch_paging.complete(_ctx_reply(400, 821), spec, params, call)["result"]["paging"]
    assert len(calls) == 1


def test_generic_call_stays_paged_and_only_the_copper_check_read_is_complete(monkeypatch) -> None:
    """PLANEAUTO1B (Flag 3 ruling, H248 token focus): `etch call` / MCP etch_exec keep the paged routing context
    (400 of 821, truncated, one call); etch_ops.read_complete (the copper check's own read) gets 821 of 821."""
    calls = []

    def fake(bridge, settings, action, params, **_):
        calls.append(dict(params))
        return _ctx_reply(params.get("max_rows") or 400, 821)
    monkeypatch.setattr(etch_ops, "_call_job_file_result", fake)
    job = etch_ops.call_job_file_result(None, None, "pcb.routing.context", {"path": "b.PcbDoc"})
    assert len(calls) == 1 and job["result"]["paging"]["truncated"] is True
    assert len(job["result"]["obstacles"]["rows"]) == 400
    calls.clear()
    full = etch_ops.read_complete(None, None, "pcb.routing.context", {"path": "b.PcbDoc"})
    assert calls[-1]["max_rows"] == 821 and len(calls) == 2
    assert len(full["result"]["obstacles"]["rows"]) == 821 and full["result"]["paging"]["completed"] == [400, 821]
