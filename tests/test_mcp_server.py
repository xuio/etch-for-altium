import json
from pathlib import Path
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_async, etch_daily, etch_ops, mcp_server
from etch_for_altium.mcp_server import McpServer, PROTOCOL_VERSION
from test_etch_daily_cli import RISK, TOKEN, _repo, env, host, risky_plan  # noqa: F401  (env/host are fixtures)


def test_mcp_initializes_with_tools_and_resources():
    server=McpServer(Mock(), profile="all")
    response=server.handle({"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":PROTOCOL_VERSION}})
    assert response["result"]["protocolVersion"]==PROTOCOL_VERSION
    assert set(response["result"]["capabilities"])=={"tools","resources"}
    listed=server.handle({"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}})
    names={tool["name"] for tool in listed["result"]["tools"]}
    assert {"etch_call","etch_activity","etch_artifacts","etch_capture_ui","etch_render","etch_import","etch_review","etch_release","etch_apply_release"}<=names


def test_mcp_library_import_routes_all_adoption_artifacts():
    bridge=Mock();bridge.import_library_state.return_value={"status":"adopted","native_mutations":0}
    arguments={"path":"x.PcbLib","desired_bundle_path":"desired.json","state_path":"state.json",
               "adoption_report_path":"adoption.json","options":{"ownership":"observe"}}
    response=McpServer(bridge, profile="all").handle({"jsonrpc":"2.0","id":4,"method":"tools/call",
                                      "params":{"name":"etch_import","arguments":arguments}})
    assert payload(response["result"])["native_mutations"]==0
    bridge.import_library_state.assert_called_once_with(
        "x.PcbLib","desired.json","state.json","adoption.json",ownership="observe")


def test_mcp_library_review_routes_hash_bound_render_artifacts():
    bridge=Mock();bridge.review_library_state.return_value={"status":"reviewed","render_target_count":1}
    arguments={"path":"x.PcbLib","desired_bundle_path":"desired.json","plan_path":"plan.json",
               "review_path":"review.json","output_directory":"renders","options":{"views":["top"]}}
    response=McpServer(bridge, profile="all").handle({"jsonrpc":"2.0","id":5,"method":"tools/call",
                                      "params":{"name":"etch_review","arguments":arguments}})
    assert payload(response["result"])["render_target_count"]==1
    bridge.review_library_state.assert_called_once_with(
        "x.PcbLib","desired.json","plan.json","review.json","renders",views=["top"])


def test_mcp_pcbdoc_plan_and_apply_route_to_ir_v2_state_engine():
    bridge=Mock();bridge.plan_design_pcb.return_value={"status":"planned"};bridge.apply_design_pcb.return_value={"status":"converged"}
    common={"path":"x.PcbDoc","desired_bundle_path":"desired.bundle","options":{"observed_bundle_path":"observed.bundle"}}
    server=McpServer(bridge, profile="all")
    server.handle({"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"etch_plan","arguments":common}})
    applied={**common,"plan_path":"plan.json","approval_path":"approval.json","attribution_ledger_path":"attribution.json"}
    server.handle({"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"etch_apply","arguments":applied}})
    bridge.plan_design_pcb.assert_called_once_with("x.PcbDoc","desired.bundle",observed_bundle_path="observed.bundle")
    bridge.apply_design_pcb.assert_called_once_with("x.PcbDoc","desired.bundle","plan.json",observed_bundle_path="observed.bundle",approval_path="approval.json",attribution_ledger_path="attribution.json")


def test_mcp_draftsman_and_workspace_route_to_typed_state_engines():
    bridge=Mock()
    bridge.plan_design_draftsman.return_value={"status":"planned"}
    bridge.apply_design_workspace.return_value={"status":"converged"}
    server=McpServer(bridge, profile="all")
    server.handle({"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"etch_plan","arguments":{
        "path":"x.PCBDwf","desired_bundle_path":"desired","options":{"observed_bundle_path":"observed","plan_path":"plan"}}}})
    server.handle({"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"etch_apply","arguments":{
            "path":"x.DsnWrk","desired_bundle_path":"desired","plan_path":"plan","approval_path":"approval","attribution_ledger_path":"attribution","options":{"observed_bundle_path":"observed"}}}})
    bridge.plan_design_draftsman.assert_called_once_with("x.PCBDwf","desired",observed_bundle_path="observed",plan_path="plan")
    bridge.apply_design_workspace.assert_called_once_with("x.DsnWrk","desired","plan",observed_bundle_path="observed",approval_path="approval",attribution_ledger_path="attribution")


def test_mcp_tool_returns_one_compact_text_copy():
    bridge=Mock();bridge.activity.return_value={"altium":{"status":"idle"}}
    response=McpServer(bridge, profile="all").handle({"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"etch_activity","arguments":{}}})
    result=response["result"]
    assert "structuredContent" not in result and len(result["content"]) == 1
    assert json.loads(result["content"][0]["text"])["altium"]["status"]=="idle"
    assert "\n" not in result["content"][0]["text"]


def test_mcp_notification_has_no_response():
    assert McpServer(Mock(), profile="all").handle({"jsonrpc":"2.0","method":"notifications/initialized"}) is None


# --------------------------------------------------------------------------- daily tools

DAILY = ["etch_apply", "etch_pull", "etch_fetch", "etch_sheets", "etch_project_pull", "etch_project_complete", "etch_sync", "etch_doctor", "etch_clean", "etch_board", "etch_mcad", "etch_state", "etch_export", "etch_view", "etch_islands", "etch_ask", "etch_summary", "etch_erc_config", "etch_trace", "etch_spatial", "etch_spice", "etch_diff", "etch_eco", "etch_check", "etch_render",
         "etch_ipc", "etch_outputs", "etch_selftest", "etch_dialog", "etch_status", "etch_find", "etch_show", "etch_selection", "etch_open", "etch_call", "etch_describe_warning"]


def payload(result):
    """The tool result's one JSON copy (text content; no structuredContent duplicate)."""
    assert "structuredContent" not in result
    return json.loads(result["content"][0]["text"])


def call(server, name, arguments):
    response = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                              "params": {"name": name, "arguments": arguments}})
    assert "result" in response, response
    result = response["result"]
    result["value"] = payload(result)
    return result


def daily_server(daily):
    legacy = Mock(name="legacy")
    return McpServer(legacy, daily_bridge_factory=lambda: daily, profile="all"), legacy


def host_server(host, env):
    """The real MCP daily client (etch config + CLI bridge) pointed at the fake host."""
    factory = mcp_server.daily_bridge_factory(host.url, url_explicit=True, token_file=str(env["token"]))
    return McpServer(Mock(name="legacy"), daily_bridge_factory=factory, profile="all")


def test_tools_list_leads_with_the_daily_verbs():
    listed = McpServer(Mock(), profile="all").handle({"jsonrpc": "2.0", "id": 1, "method": "tools/list", "params": {}})["result"]["tools"]
    names = [tool["name"] for tool in listed]
    assert names[:len(DAILY)] == DAILY
    assert len(names) == len(set(names))
    by_name = {tool["name"]: tool for tool in listed}
    for name in ("etch_apply", "etch_pull", "etch_check", "etch_render", "etch_status"):
        assert "required" not in by_name[name]["inputSchema"], name  # two modes, like the CLI verb
    # Daily pull/render upload into (and may overwrite) the host slot: not read-only, but only additive.
    assert by_name["etch_pull"]["annotations"] == by_name["etch_render"]["annotations"] == {
        "readOnlyHint": False, "destructiveHint": False}
    assert by_name["etch_apply"]["annotations"]["destructiveHint"] is True
    assert {"library", "desired", "dry_run", "require_risk_approval", "assets", "plan_path"} <= set(
        by_name["etch_apply"]["inputSchema"]["properties"])
    assert by_name["etch_ipc"]["inputSchema"]["required"] == ["inputs"]


def test_daily_bridge_is_the_cli_configured_client(env, monkeypatch, tmp_path):
    (tmp_path / "etch-config.json").write_text(json.dumps({"url": "https://host.test:8766"}), encoding="utf-8")
    (tmp_path / "hmac-secret").write_text("s" * 32, encoding="utf-8")
    (tmp_path / "host-ca.pem").write_text("pem", encoding="utf-8")
    build = mcp_server.daily_bridge_factory("http://127.0.0.1:8766", url_explicit=False, token_file=str(env["token"]))
    bridge = build()
    assert (bridge.base_url, bridge.token, bridge.hmac_secret) == ("https://host.test:8766", TOKEN, "s" * 32)
    assert bridge.ca_file == str(tmp_path / "host-ca.pem")
    assert bridge.wait_timeout_s is None and bridge.compact_poll and bridge.auto_idempotency
    assert not bridge.detach and bridge.timeout_s == 30
    # An explicit --url / ETCH_URL wins over the etch config, exactly like the CLI.
    assert mcp_server.daily_bridge_factory("http://x:1", url_explicit=True, token_file=str(env["token"]))().base_url == "http://x:1"


def test_missing_credentials_fail_the_daily_tool_not_the_server(env):
    env["token"].unlink()  # the etch config dir's default token file
    server = McpServer(Mock(), daily_bridge_factory=mcp_server.daily_bridge_factory(
        "http://127.0.0.1:9", url_explicit=True, token_file=None), profile="all")
    result = call(server, "etch_dialog", {})
    assert result["isError"] and "ETCH_TOKEN" in result["value"]["error"]["message"]
    assert result["value"]["exit_code"] == 2


def test_connection_errors_carry_the_allowlist_hint(env):
    server = McpServer(Mock(), daily_bridge_factory=mcp_server.daily_bridge_factory(
        "http://127.0.0.1:9", url_explicit=True, token_file=str(env["token"])), profile="all")
    result = call(server, "etch_status", {})
    value = result["value"]
    assert result["isError"] and value["error"]["code"] == "CONNECTION_ERROR" and "listener allowlist" in value["hint"]


# -- adapters call the shared cores with the CLI's arguments ------------------------

def test_check_adapter_stages_through_the_daily_bridge_and_caps_messages(env, monkeypatch, tmp_path):
    project = tmp_path / "board.PrjPcb"
    project.write_text("[Design]")
    seen = {}

    def fake_check(bridge, stager, path, *, drc, pcbs=None):
        seen.update(bridge=bridge, stager_bridge=stager.bridge, path=path, drc=drc, pcbs=pcbs)
        return {"project": "C:\\w\\board.PrjPcb", "compiled": True, "errors": 1, "warnings": 0, "passed": False,
                "messages": [{"level": "error", "document": "a.SchDoc", "text": str(index)} for index in range(60)],
                "drc": []}

    monkeypatch.setattr(etch_ops, "check", fake_check)
    daily = Mock(name="daily")
    server, legacy = daily_server(daily)
    value = call(server, "etch_check", {"project": str(project), "drc": True, "pcb": ["C:\\w\\a.PcbDoc"], "limit": 5})["value"]
    assert seen == {"bridge": daily, "stager_bridge": daily, "path": str(project), "drc": True, "pcbs": ["C:\\w\\a.PcbDoc"]}
    assert value["exit_code"] == 3 and value["message_count"] == 60
    assert len(value["messages"]) == 5 and value["messages_truncated"] == 55
    assert not legacy.mock_calls


def test_check_without_project_keeps_the_hash_bound_report_check():
    bridge = Mock()
    bridge.call.return_value = {"status": "checked"}
    call(McpServer(bridge, profile="all"), "etch_check", {"path": "C:\\p.PrjPcb", "index_path": "C:\\i.json", "report_path": "C:\\r.json"})
    bridge.call.assert_called_once_with("schematic.check", {"path": "C:\\p.PrjPcb", "index_path": "C:\\i.json",
                                                            "report_path": "C:\\r.json"})


def test_check_rejects_a_mistyped_local_project(env):
    result = call(daily_server(Mock())[0], "etch_check", {"project": "nope/board.PrjPcb"})
    assert result["isError"] and "not found" in result["value"]["error"]["message"]


def test_outputs_and_ipc_adapters_pass_cli_defaults(env, monkeypatch, tmp_path):
    seen = {}
    monkeypatch.setattr(etch_ops, "outputs", lambda bridge, stager, project, outjob, **kw: seen.setdefault(
        "outputs", (project, outjob, kw)) and {"project": project, "files": [{"file": "f", "bytes": 1}] * 3})
    monkeypatch.setattr(etch_ops, "ipc", lambda bridge, stager, inputs, **kw: seen.setdefault(
        "ipc", (inputs, kw)) and {"session_id": "s", "libraries": []})
    server, _ = daily_server(Mock())
    value = call(server, "etch_outputs", {"project": "C:\\w\\board.PrjPcb", "outjob": "C:\\w\\Fab.OutJob",
                                          "medium": "Fabrication"})["value"]
    assert seen["outputs"] == ("C:\\w\\board.PrjPcb", "C:\\w\\Fab.OutJob",
                               {"medium": "Fabrication", "kind": "folder", "destination": Path("etch-outputs") / "board"})
    assert value["file_count"] == 3 and value["exit_code"] == 0
    csv = tmp_path / "QFN-batch.csv"
    csv.write_text("x")
    call(server, "etch_ipc", {"inputs": [str(csv)], "per_footprint": True, "no_3d": True})
    inputs, kw = seen["ipc"]
    assert inputs == [str(csv)] and kw["destination"] == Path("etch-ipc") / "QFN-batch"
    assert (kw["per_footprint"], kw["no_3d"], kw["probe"]) == (True, True, False) and callable(kw["log"])


def test_selftest_dialog_and_fetch_adapters(env, monkeypatch, tmp_path):
    daily = Mock(name="daily")
    server, _ = daily_server(daily)
    monkeypatch.setattr(etch_ops, "selftest", lambda bridge, settings, log: {
        "passed": bridge is daily and isinstance(settings, etch_daily.EtchSettings), "steps": []})
    assert call(server, "etch_selftest", {})["value"] == {"passed": True, "steps": [], "exit_code": 0}
    monkeypatch.setattr(etch_ops, "selftest", lambda bridge, settings, log: {"passed": False, "steps": []})
    assert call(server, "etch_selftest", {})["value"]["exit_code"] == 1

    daily._request.return_value = {"status": "ok", "hard_stop": False}
    call(server, "etch_dialog", {"action": "clear"})
    daily._request.assert_called_with("POST", "/v1/dialog-policy/clear", {})
    assert call(server, "etch_dialog", {"action": "open"})["isError"]

    seen = {}
    monkeypatch.setattr(etch_daily, "fetch_library", lambda stager, local, *, overwrite_local: seen.update(
        bridge=stager.bridge, local=local, overwrite_local=overwrite_local) or {"changed": True})
    call(server, "etch_fetch", {"library": str(tmp_path / "lib.PcbLib"), "overwrite_local": True})
    assert seen == {"bridge": daily, "local": tmp_path / "lib.PcbLib", "overwrite_local": True}


def test_pull_adapter_defaults_the_bundle_beside_the_library(env, monkeypatch, tmp_path):
    library = tmp_path / "lib.PcbLib"
    library.write_bytes(b"lib")
    seen = {}
    monkeypatch.setattr(etch_daily, "pull_library", lambda stager, local, bundle: seen.update(
        overwrite=stager.overwrite_host, local=local, bundle=bundle) or {"library": str(local), "assets": 0})
    server, legacy = daily_server(Mock())
    assert call(server, "etch_pull", {"library": str(library), "overwrite_host": True})["value"]["exit_code"] == 0
    assert seen == {"overwrite": True, "local": library, "bundle": tmp_path / "lib.observed.json"}
    assert call(server, "etch_pull", {"library": "C:\\w\\lib.PcbLib"})["isError"]  # host paths use path + bundle_path
    legacy.refresh_library_state.return_value = {"status": "exported"}
    call(server, "etch_pull", {"path": "C:\\w\\lib.PcbLib", "bundle_path": "C:\\w\\b.json"})
    legacy.refresh_library_state.assert_called_once_with("C:\\w\\lib.PcbLib", "C:\\w\\b.json")


def test_call_runs_on_the_daily_client_and_returns_the_full_job():
    daily = Mock(name="daily")
    daily.call_job.return_value = {"id": "j", "status": "succeeded", "result": {"ok": True}}
    server, legacy = daily_server(daily)
    assert call(server, "etch_call", {"action": "pcb.query", "params": {"limit": 1}})["value"]["result"] == {
        "ok": True, "paging": {"limit": 1, "page": 0, "truncated": False, "next_page": None}}
    daily.call_job.assert_called_once_with("pcb.query", {"limit": 1}, idempotency_key=None)
    # Allowlist: an action outside the generated catalogue never reaches the host.
    assert call(server, "etch_call", {"action": "a", "params": {}})["isError"]
    assert daily.call_job.call_count == 1
    call(server, "etch_call", {"action": "pcb.components.inspect", "idempotency_key": "k"})
    daily.call_job.assert_called_with("pcb.components.inspect", None, idempotency_key="k")
    assert not legacy.mock_calls


def test_status_is_live_without_input_and_the_drift_report_with_it(monkeypatch):
    daily = Mock(name="daily")
    daily.sync_status.return_value = {"documents": [{"path": "x"}] * 3, "focused": None}
    server, legacy = daily_server(daily)
    value = call(server, "etch_status", {})["value"]
    assert value["document_count"] == 3 and value["exit_code"] == 0
    import etch_for_altium.dotnet_core as dotnet_core
    monkeypatch.setattr(dotnet_core, "project_status", lambda path, output, *, cached_only: {"status": "clean", "input": path})
    assert call(server, "etch_status", {"input_path": "in.json"})["value"] == {"status": "clean", "input": "in.json"}
    assert call(server, "etch_status", {"cached_only": True})["isError"]
    assert not legacy.mock_calls


# -- apply and render end to end against the fake host -------------------------------

def test_apply_stages_restamps_converges_and_writes_back(host, env):
    root, library, desired = _repo(env)
    host.plan_result = {**risky_plan(), "status": "ok"}
    host.plan_result["operations"] = [row for row in host.plan_result["operations"] if not row["required_approvals"]]
    result = call(host_server(host, env), "etch_apply", {"library": str(library), "desired": str(desired)})
    value = result["value"]
    assert not result.get("isError"), value
    # Over MCP the plan always runs first (risk rows block); a plan without risks converges.
    assert [action for action, _ in host.calls] == ["library.state.plan", "library.converge"]
    assert "approve_electrical_risks" not in host.calls[1][1] and "approvals" not in host.calls[1][1]
    assert value["status"] == "converged" and value["exit_code"] == 0 and "auto_approved" not in value
    assert value["risks"] == [] and value["risk_policy"].startswith("blocking")
    assert value["changes"] == [{"action": "create", "address": "footprint:C0201"}] and value["blockers"] == []
    assert value["restamped"] is True and any("restamped" in line for line in value["log"])
    assert value["written_back"]["path"] == str(library)
    assert library.read_bytes() == b"native-pcblib-v1|converged"
    assert "plan_result" not in value and "result" not in value


@pytest.mark.usefixtures("restricted_mcp")
def test_apply_never_auto_approves_risk_rows_over_mcp(host, env):
    """F2 bypass (security re-review): a daily etch_apply with an electrical-risk row stops, converges nothing and
    writes nothing back, with or without require_risk_approval; the reply names the user's `etch apply`."""
    root, library, desired = _repo(env)
    before = library.read_bytes()
    host.plan_result = risky_plan()
    server = host_server(host, env)
    for extra in ({}, {"require_risk_approval": False}, {"require_risk_approval": True}):
        host.calls.clear()
        value = call(server, "etch_apply", {"library": str(library), "desired": str(desired), **extra})["value"]
        assert value["status"] == "blocked" and value["exit_code"] == 3 and value["risk_policy"].startswith("blocking")
        assert [action for action, _ in host.calls] == ["library.state.plan"], extra
        assert value["command"].startswith("etch apply ") and str(library) in value["command"]
        assert value["command"] in value["user_step"] and value["risks"] == [RISK]
        assert library.read_bytes() == before
    # Options that would approve risk rows on the agent's word are refused before anything runs.
    for options in ({"approve_electrical_risks": True}, {"approvals": [RISK]}, {"approvals_path": "a.json"}):
        host.calls.clear()
        for tool, arguments in (("etch_apply", {"library": str(library), "desired": str(desired), "options": options}),
                                ("etch_exec", {"name": "apply", "params": {
                                    "path": str(library), "desired": str(desired), "options": json.dumps(options)}})):
            result = call(server, tool, arguments)
            assert result["isError"] and result["value"]["error"]["code"] == "USER_STEP", (tool, options)
            assert result["value"]["command"].startswith("etch apply")
        assert host.calls == [] and library.read_bytes() == before


def test_apply_blocks_on_required_risk_approval_and_guards_canonical_libraries(host, env):
    root, library, desired = _repo(env)
    host.plan_result = risky_plan()
    server = host_server(host, env)
    value = call(server, "etch_apply", {"library": str(library), "desired": str(desired),
                                        "require_risk_approval": True})["value"]
    assert value["status"] == "blocked" and value["exit_code"] == 3 and value["risk_policy"].startswith("blocking")
    assert [action for action, _ in host.calls] == ["library.state.plan"]
    canonical = root / "hardware" / "altium" / "lib.PcbLib"
    canonical.write_bytes(b"production")
    result = call(server, "etch_apply", {"library": str(canonical), "desired": str(desired)})
    assert result["isError"] and "canonical library" in result["value"]["error"]["message"]
    assert canonical.read_bytes() == b"production"
    dry = call(server, "etch_apply", {"library": str(canonical), "desired": str(desired), "dry_run": True})
    assert dry["value"]["status"] == "planned" and dry["value"]["exit_code"] == 0


def test_apply_with_a_plan_keeps_the_release_chain():
    bridge = Mock()
    bridge.apply_library_state.return_value = {"status": "converged"}
    call(McpServer(bridge, profile="all"), "etch_apply", {"path": "x.PcbLib", "desired_bundle_path": "d.json", "plan_path": "p.json",
                                           "approval_path": "a.json", "attribution_ledger_path": "l.json"})
    bridge.apply_library_state.assert_called_once_with("x.PcbLib", "d.json", "p.json", approval_path="a.json",
                                                       attribution_ledger_path="l.json")


def test_render_downloads_captures_and_reports_qa(host, env, tmp_path):
    _, library, _ = _repo(env)
    output = tmp_path / "renders"
    server = host_server(host, env)
    value = call(server, "etch_render", {"library": str(library), "only": ["A", "B"],
                                         "output_directory": str(output)})["value"]
    assert host.calls[-1][1]["components"] == ["A", "B"]
    assert value["exit_code"] == 0 and value["downloaded_count"] == 2
    assert [capture["file"] for capture in value["captures"]] == [str(output / "A.2d.png"), str(output / "B.2d.png")]
    assert value["quality"]["passed"] is False and value["quality"]["findings"][0]["code"] == "blank-capture"
    strict = call(server, "etch_render", {"library": str(library), "only": ["A", "B"], "output_directory": str(output),
                                          "strict": True})["value"]
    assert strict["exit_code"] == 3 and strict["quality"]["passed"] is False


def test_sheets_and_project_pull_adapters(env, monkeypatch, tmp_path):
    seen = {}

    def fake_sheets(bridge, stager, book, *, project, target, library, library_hashes, template, apply, log,
                    links=None, footprint_libraries=None, expected_plan_hash=None, expected_links_digest=None):
        seen["sheets"] = dict(book=book, project=project, target=target, apply=apply, stager_bridge=stager.bridge,
                              expected_plan_hash=expected_plan_hash, expected_links_digest=expected_links_digest)
        return {"pages": {"DIGITAL": {"update": 1}}, "empty": False, "applied": False,
                "blockers": [{"code": "PLAN_STALE", "message": "Native SchDoc changed after managed apply: DIGITAL."}]}

    def fake_pull(stager, project, *, overwrite_local=False):
        seen["pull"] = dict(project=str(project), overwrite_local=overwrite_local)
        return {"project": str(project), "downloaded": ["A.SchDoc"], "unchanged": 3, "conflicts": [], "missing_on_host": []}

    monkeypatch.setattr(etch_ops, "sheets", fake_sheets)
    monkeypatch.setattr(etch_daily, "pull_project", fake_pull)
    daily = Mock(name="daily")
    server, legacy = daily_server(daily)
    value = call(server, "etch_sheets", {"book": "C:\\w\\b.json", "project": "C:\\w\\p\\Book.PrjPcb", "library": "C:\\l.SchLib",
                                         "library_hashes": "C:\\h.json", "template": "C:\\t.SchDoc", "apply": True})["value"]
    assert value["exit_code"] == 3 and seen["sheets"]["apply"] is True and seen["sheets"]["target"] == "Top.SchDoc"
    assert seen["sheets"]["stager_bridge"] is daily and seen["sheets"]["expected_plan_hash"] is None
    # SHEETPLAN2: the reviewed plan hash reaches etch_ops.sheets (the server then refuses a changed book: PLAN_STALE)
    call(server, "etch_sheets", {"book": "C:\\w\\b.json", "project": "C:\\w\\p\\Book.PrjPcb", "library": "C:\\l.SchLib",
                                 "library_hashes": "C:\\h.json", "mode": "apply", "expected_plan_hash": "sha256:r"})
    assert seen["sheets"]["expected_plan_hash"] == "sha256:r"
    # SHEETPLAN3B: the reviewed links digest reaches etch_ops.sheets (apply with links only)
    call(server, "etch_sheets", {"book": "C:\\w\\b.json", "project": "C:\\w\\p\\Book.PrjPcb", "library": "C:\\l.SchLib",
                                 "library_hashes": "C:\\h.json", "mode": "apply", "links": "C:\\w\\b.links.json",
                                 "expected_links_digest": "sha256:l"})
    assert seen["sheets"]["expected_links_digest"] == "sha256:l"
    value = call(server, "etch_project_pull", {"project": str(tmp_path / "Book.PrjPcb"), "overwrite_local": True})["value"]
    assert value["exit_code"] == 0 and value["downloaded"] == ["A.SchDoc"] and seen["pull"]["overwrite_local"] is True
    assert not legacy.mock_calls


def test_live_editor_tools_map_to_one_native_action_each():
    daily = Mock(name="daily")
    daily.call.return_value = {"ok": True}
    server, legacy = daily_server(daily)
    call(server, "etch_find", {"document": "C:\\w\\b.PcbDoc", "expression": "IsTrack", "limit": 5})
    daily.call.assert_called_with("pcb.query", {"path": "C:\\w\\b.PcbDoc", "expression": "IsTrack", "limit": 5})
    call(server, "etch_find", {"document": "C:\\w\\s.SchDoc", "expression": "IsWire"})
    daily.call.assert_called_with("sch.query", {"path": "C:\\w\\s.SchDoc", "expression": "IsWire"})
    call(server, "etch_show", {"document": "C:\\w\\s.SchDoc", "pin": "U1.5", "keep_open": True})
    daily.call.assert_called_with("design.show", {"document_path": "C:\\w\\s.SchDoc", "retain_document_path": "C:\\w\\s.SchDoc",
                                                  "target": {"kind": "schematic-pin", "designator": "U1", "pad": "5"}})
    call(server, "etch_selection", {})
    daily.call.assert_called_with("altium.selection.get", {})
    call(server, "etch_selection", {"validate": True, "snapshot_id": "s1"})
    daily.call.assert_called_with("altium.selection.validate", {"snapshot_id": "s1"})
    call(server, "etch_open", {"project": "C:\\w\\p.PrjPcb"})
    daily.call.assert_called_with("workspace.open_project", {"project_path": "C:\\w\\p.PrjPcb", "compile": True})
    call(server, "etch_open", {"project": "C:\\w\\p.PrjPcb", "close": True})
    daily.call.assert_called_with("workspace.close_project", {"project_path": "C:\\w\\p.PrjPcb"})
    assert call(server, "etch_show", {"document": "C:\\w\\b.PcbDoc", "net": "GND", "uid": "X"})["isError"]
    assert not legacy.mock_calls


# --------------------------------------------------------------------------- etch_spatial

def test_etch_spatial_runs_every_query_offline_from_saved_geometry(tmp_path):
    from test_etch_spatial import geometry
    path = tmp_path / "geometry.json"
    path.write_text(json.dumps({"result": geometry()}), encoding="utf-8")
    factory = Mock(side_effect=AssertionError("a saved .json must not build a host client"))
    server = McpServer(Mock(name="legacy"), daily_bridge_factory=factory, profile="all")
    schema = next(tool for tool in server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/list", "params": {}})["result"]["tools"]
                  if tool["name"] == "etch_spatial")["inputSchema"]
    assert schema["required"] == ["query", "source"] and "geometry" in schema["properties"]["query"]["enum"]
    under = call(server, "etch_spatial", {"query": "under", "source": str(path), "part": ["U1"], "layers": ["L2"]})
    assert not under.get("isError") and "SPI" in under["value"]["foreign_track_nets"]
    assert under["value"]["geometry"]["source"] == "saved" and under["value"]["exit_code"] == 0
    near = call(server, "etch_spatial", {"query": "gaps", "source": str(path), "net": "SPI", "within": "0.5mm"})["value"]
    assert "SW" in near["text"] and near["exit_code"] == 0
    summary = call(server, "etch_spatial", {"query": "geometry", "source": str(path)})["value"]
    assert summary["status"] == "complete" and "text" not in summary
    clearance = call(server, "etch_spatial", {"query": "clearance", "source": str(path), "source_nets": ["SPI"], "target_nets": "SW"})
    assert not clearance.get("isError") and clearance["value"]["exit_code"] in (0, 3)
    missing = call(server, "etch_spatial", {"query": "gaps", "source": str(path), "net": "SPI"})
    assert missing["isError"] and "within" in missing["content"][0]["text"]
    bad = call(server, "etch_spatial", {"query": "nope", "source": str(path)})
    assert bad["isError"]
    no_ref = call(server, "etch_spatial", {"query": "reference", "source": str(path), "net": "SPI"})
    assert no_ref["isError"] and "reference_nets" in no_ref["content"][0]["text"]
    factory.assert_not_called()


def test_etch_spatial_in_snapshot_mode_refuses_a_live_pcbdoc_but_answers_saved_json(tmp_path, monkeypatch):
    from test_etch_spatial import geometry
    path = tmp_path / "geometry.json"
    path.write_text(json.dumps({"result": geometry()}), encoding="utf-8")
    monkeypatch.setenv("ETCH_SNAPSHOT", "deadbeef")
    factory = Mock(side_effect=AssertionError("snapshot mode must not build a host client"))
    server = McpServer(Mock(name="legacy"), daily_bridge_factory=factory, profile="all")
    live = call(server, "etch_spatial", {"query": "geometry", "source": "C:/x/board.PcbDoc"})
    assert live["isError"] and "SNAPSHOT" in json.dumps(live)
    saved = call(server, "etch_spatial", {"query": "geometry", "source": str(path)})
    assert not saved.get("isError") and saved["value"]["status"] == "complete"
    factory.assert_not_called()


# --------------------------------------------------------------------------- hybrid surface

from etch_for_altium import etch_actions, etch_mcp_catalog, etch_naming  # noqa: E402

LEGACY = {"etch_health", "etch_convergence_plan", "etch_convergence_apply", "etch_actions", "etch_describe",
          "etch_capabilities", "etch_activity", "etch_wait_idle", "etch_recovery", "etch_submit", "etch_job",
          "etch_cancel", "etch_replay", "etch_artifacts", "etch_download_artifact", "etch_upload_artifact",
          "etch_stage_library_bundle", "etch_capture_ui", "etch_digest", "etch_query", "etch_design_review_queue",
          "etch_cross_probe", "etch_process_policy_inspect",
          "etch_import", "etch_plan", "etch_review", "etch_review_plan", "etch_approve", "etch_reject",
          "etch_attribution", "etch_converge", "etch_recover", "etch_capture_generator", "etch_release",
          "etch_apply_release"}


def listed(server):
    return server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/list", "params": {}})["result"]["tools"]


def test_hybrid_is_the_default_small_annotated_list(monkeypatch):
    monkeypatch.delenv("ETCH_MCP_PROFILE", raising=False)
    tools = listed(McpServer(Mock()))
    names = [tool["name"] for tool in tools]
    assert names == ["etch_status", "etch_summary", "etch_pull", "etch_apply", "etch_check", "etch_render", "etch_find", "etch_show",
                     "etch_plan", "etch_review", "etch_job", "etch_cancel", "etch_search", "etch_describe", "etch_exec_read", "etch_exec"]
    assert len(json.dumps({"tools": tools}, separators=(",", ":"))) <= 12000          # <= ~3k tokens
    for tool in tools:
        hints = tool["annotations"]
        assert hints.get("readOnlyHint") is True or "destructiveHint" in hints, tool["name"]
    by_name = {tool["name"]: tool for tool in tools}
    assert by_name["etch_exec_read"]["annotations"] == {"readOnlyHint": True}
    assert by_name["etch_exec"]["annotations"] == {"readOnlyHint": False, "destructiveHint": True}
    assert "document" in by_name["etch_render"]["inputSchema"]["properties"]


def test_all_tools_flag_and_env_list_the_old_set(monkeypatch):
    assert mcp_server.profile_from(True) == "all"
    monkeypatch.setenv("ETCH_MCP_PROFILE", "all")
    assert mcp_server.profile_from(False) == "all"
    monkeypatch.setenv("ETCH_MCP_PROFILE", "")
    assert mcp_server.profile_from(False) == "hybrid+code"           # default since H121: hybrid + etch_code
    monkeypatch.setenv("ETCH_MCP_PROFILE", "hybrid")
    assert mcp_server.profile_from(False) == "hybrid"                # one setting back to the plain hybrid list
    tools = listed(McpServer(Mock(), profile="all"))
    names = {tool["name"] for tool in tools}
    assert set(DAILY) | LEGACY <= names and not {"etch_svg", "etch_adopt"} & names
    assert all("annotations" in tool for tool in tools)
    apply = next(tool for tool in tools if tool["name"] == "etch_convergence_apply")
    assert "fault_before_member" not in apply["inputSchema"]["properties"]


def direct(server, name, arguments):
    return server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}})


def test_only_listed_tools_are_directly_callable():
    bridge = Mock()
    for name in ("etch_adopt", "etch_call", "etch_submit", "etch_svg", "etch_convergence_apply"):
        assert "unknown tool" in direct(McpServer(bridge), name, {"action": "a"})["error"]["message"], name
    assert "unknown tool" in direct(McpServer(bridge, profile="all"), "etch_svg", {})["error"]["message"]
    assert "unknown tool" in direct(McpServer(bridge, profile="all"), "etch_adopt", {})["error"]["message"]
    assert not bridge.mock_calls
    bridge.health.return_value = {"ok": True}       # unlisted raw tools: through etch_exec only
    assert call(McpServer(bridge), "etch_exec_read", {"name": "etch_health"})["value"] == {"ok": True}


def test_initialize_reports_the_package_version_and_hybrid_instructions():
    from etch_for_altium import __version__
    result = McpServer(Mock()).handle({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}})["result"]
    assert result["serverInfo"]["version"] == __version__ == mcp_server.SERVER_VERSION
    assert "etch_search" in result["instructions"] and "etch_exec_read" in result["instructions"]


def test_every_catalog_entry_is_describable_and_verb_examples_parse():
    from etch_for_altium.etch_cli import build_parser
    parser = build_parser()
    rows = etch_mcp_catalog.entries(mcp_server.PROFILES["all"])
    kinds = {row["kind"] for row in rows}
    assert kinds == {"action", "verb", "tool"} and len({row["name"] for row in rows}) == len(rows)
    for row in rows:
        value = etch_mcp_catalog.describe(row["name"], mcp_server.PROFILES["all"])
        assert value["kind"] == row["kind"] and value["read_only"] == row["read_only"], row["name"]
        if row["kind"] != "verb":
            continue
        params = dict(value["example"]["arguments"]["params"])
        for group in value.get("one_of", []):
            params[group[0]] = "X"
        argv = etch_mcp_catalog.command_words(row["name"]) + etch_mcp_catalog.verb_argv(row["name"], params)
        parser.parse_args(argv)           # raises SystemExit when the derived argv is not a valid command line
        assert value["cli"].startswith("etch " + etch_mcp_catalog.command_words(row["name"])[0])


def test_search_finds_verbs_actions_and_tools_compactly():
    server = McpServer(Mock())
    value = call(server, "etch_search", {"query": "islands"})["value"]
    assert value["results"][0] == {"name": "islands", "kind": "verb", "read_only": True, "sig": "islands()",
                                   "summary": value["results"][0]["summary"]}
    actions = call(server, "etch_search", {"query": "pcb.query", "kind": "action"})["value"]["results"]
    assert actions and all(row["kind"] == "action" for row in actions)
    mutating = call(server, "etch_search", {"read_only": False, "limit": 500})["value"]["results"]
    assert {"apply", "model apply", "etch_converge"} <= {row["name"] for row in mutating}
    assert all(set(row) in ({"name", "kind", "read_only", "summary", "sig"}, {"name", "kind", "read_only", "summary",
                                                                             "members"}) for row in mutating)
    pcb = next(row for row in call(server, "etch_search", {"query": "design.pcb"})["value"]["results"]
               if row["name"] == "design.pcb")     # one row per pull/plan/apply set, the prefix named once
    assert [member.split("(")[0] for member in pcb["members"]] == ["pull", "plan", "apply"]
    assert call(server, "etch_search", {"query": "pcb.query"})["value"]["results"][0]["sig"] == "pcb.query(expression, path)"
    described = call(server, "etch_describe", {"name": "board pull"})["value"]
    assert described["params"][0]["name"] == "project" and described["example"]["tool"] == "etch_exec"   # writes a file
    assert call(server, "etch_describe", {"action": "pcb.query"})["value"]["kind"] == "action"   # legacy argument


@pytest.mark.usefixtures("restricted_mcp")
def test_exec_read_refuses_mutating_names_and_points_to_exec(monkeypatch):
    monkeypatch.setattr(mcp_server, "run_cli", Mock(side_effect=AssertionError("must not run")))
    server = McpServer(Mock(), daily_bridge_factory=Mock(side_effect=AssertionError("no host")))
    mutating_action = next(row["action"] for row in mcp_server.etch_actions.catalogue()
                           if row["mutating"] and row["action"] not in etch_mcp_catalog.HUMAN_ONLY)
    for name in ("apply", "board apply", "dialog dismiss", mutating_action, "etch_submit",
                 "etch_capture_ui", "board pull", "release plan"):
        result = call(server, "etch_exec_read", {"name": name, "params": {}})
        assert result["isError"] and result["value"]["error"]["code"] == "NOT_READ_ONLY", name
        assert "etch_exec" in result["value"]["error"]["message"]
    for name in ("plan.approve", "plan.reject", "release approve", "release reject", "etch_converge", "library.converge",
                 "work.remove", "system.upgrade_gate.accept_canary", "schematic.sheet_book.accept"):   # user steps
        assert call(server, "etch_exec_read", {"name": name, "params": {}})["value"]["error"]["code"] == "USER_STEP"
    unknown = call(server, "etch_exec_read", {"name": "isl"})
    assert unknown["isError"] and unknown["value"]["error"]["code"] == "UNDECLARED"
    assert "islands" in unknown["value"]["error"]["message"]


def test_exec_runs_a_verb_through_the_cli_with_its_argv(monkeypatch):
    seen = []

    def fake(argv):
        seen.append(argv)
        return 0, json.dumps({"islands": [], "text": "x"}), "etch: exported\n"
    monkeypatch.setattr(mcp_server, "run_cli", fake)
    server = McpServer(Mock(), cli_args=["--url", "https://h:1"])
    value = call(server, "etch_exec_read", {"name": "islands", "params": {"project": "a.PrjPcb", "r_bridge": "10k",
                                                                          "main": "GND"}})["value"]
    assert seen[-1][:3] == ["--url", "https://h:1", "islands"] and seen[-1][-2:] == ["--", "a.PrjPcb"]
    assert "--r-bridge=10k" in seen[-1] and "--json" in seen[-1]
    assert value["exit_code"] == 0 and value["log"] == ["exported"] and value["islands"] == []
    call(server, "etch_exec", {"name": "board apply", "params": {"project": "p.PrjPcb", "dry_run": True}})
    assert seen[-1][2:4] == ["board", "apply"] and seen[-1][-2:] == ["--", "p.PrjPcb"] and "--dry-run" in seen[-1]
    bad = call(server, "etch_exec_read", {"name": "islands", "params": {"nope": 1}})
    assert bad["isError"] and "unknown param(s) nope" in bad["value"]["error"]["message"]
    assert "r_bridge" in bad["value"]["error"]["message"]


def test_exec_reports_cli_errors_and_usage_errors(monkeypatch):
    error = json.dumps({"error": {"code": "NOT_FOUND", "message": "no project"}}, indent=2)
    monkeypatch.setattr(mcp_server, "run_cli", lambda argv: (2, "", "etch: staging\n" + error + "\n"))
    result = call(McpServer(Mock()), "etch_exec_read", {"name": "check", "params": {"path": "x.PrjPcb"}})
    assert result["isError"] and result["value"]["error"]["code"] == "NOT_FOUND" and result["value"]["log"] == ["staging"]
    monkeypatch.setattr(mcp_server, "run_cli", lambda argv: (2, "", "usage: etch check [-h]\netch check: error: bad flag\n"))
    result = call(McpServer(Mock()), "etch_exec_read", {"name": "check", "params": {"path": "x.PrjPcb"}})
    assert result["value"]["error"] == {"code": "USAGE", "message": "bad flag", "retryable": False,
                                        "next": {"mcp": "etch_describe name=check", "cli": "etch describe check"}}


def test_exec_runs_native_actions_on_the_daily_client_with_idempotency_keys():
    daily = Mock()
    daily.call_job.return_value = {"status": "succeeded", "result": {"rows": []}}
    server, legacy = daily_server(daily)
    read = next(row["action"] for row in mcp_server.etch_actions.catalogue() if not row["mutating"])
    write = next(row["action"] for row in mcp_server.etch_actions.catalogue() if row["mutating"])
    call(server, "etch_exec_read", {"name": read, "params": {"page": 1}})   # only declared params pass
    daily.call_job.assert_called_with(read, {"page": 1}, idempotency_key=None)
    call(server, "etch_exec", {"name": write, "params": {}, "idempotency_key": "k1"})
    daily.call_job.assert_called_with(write, {}, idempotency_key="k1")
    result = call(server, "etch_exec", {"name": "sync", "idempotency_key": "k"})
    assert result["isError"] and "idempotency_key applies to native actions" in result["value"]["error"]["message"]


def test_exec_runs_raw_tools_by_name():
    bridge = Mock()
    bridge.health.return_value = {"ok": True}
    assert call(McpServer(bridge), "etch_exec_read", {"name": "etch_health"})["value"] == {"ok": True}


def test_model_preview_returns_contact_sheet_image_content(monkeypatch, tmp_path):
    from PIL import Image
    sheet = tmp_path / "contact.png"
    Image.new("RGB", (40, 30), "white").save(sheet)
    seen = []
    monkeypatch.setattr(mcp_server, "run_cli", lambda argv: (seen.append(argv), (0, json.dumps({
        "footprint": "R0603", "contact_sheets": [str(sheet)], "previews": []}), ""))[1])
    result = call(McpServer(Mock()), "etch_exec", {"name": "model preview", "params": {
        "library": "L.PcbLib", "footprint": "R0603", "coarse": True}})
    assert seen[-1][0] == "model" and seen[-1][-4:] == ["--", "preview", "L.PcbLib", "R0603"] and "--coarse" in seen[-1]
    images = [item for item in result["content"] if item["type"] == "image"]
    assert len(images) == 1 and images[0]["mimeType"] == "image/png"
    import base64
    assert base64.b64decode(images[0]["data"]) == sheet.read_bytes()


def test_model_preview_downscales_or_omits_oversized_images(monkeypatch, tmp_path):
    from PIL import Image
    import os
    big = tmp_path / "big.png"
    Image.frombytes("RGB", (1200, 1200), os.urandom(1200 * 1200 * 3)).save(big)
    assert big.stat().st_size > mcp_server.IMAGE_BYTES
    image = mcp_server._image_content(big)
    if image is not None:
        import base64
        assert len(base64.b64decode(image["data"])) <= mcp_server.IMAGE_BYTES
    value = {"contact_sheets": [str(tmp_path / "missing.png")]}
    assert mcp_server._preview_images(value) == [] and value["images_omitted"] == [str(tmp_path / "missing.png")]


@pytest.mark.usefixtures("restricted_mcp")
def test_model_apply_stays_a_user_step(monkeypatch):
    monkeypatch.setattr(mcp_server, "run_cli", Mock(side_effect=AssertionError("must not run")))
    for tool in ("etch_exec", "etch_exec_read"):
        result = call(McpServer(Mock()), tool, {"name": "model apply", "params": {
            "library": "L.PcbLib", "receipt": "r.json", "preview_id": "rx90-y0"}})
        assert result["isError"] and result["value"]["error"]["code"] == "USER_STEP"
        assert result["value"]["command"] == "etch model apply L.PcbLib --receipt=r.json --id=rx90-y0"


def test_raw_bridge_uses_the_etch_config_in_remote_mode(env, monkeypatch, tmp_path):
    """B1: remote mode used to give the raw tools a dummy token; now url/token/hmac/CA/instance come from the config."""
    for name in ("ETCH_HMAC_SECRET", "ETCH_CA_FILE", "ETCH_HMAC_SECRET_FILE", "ETCH_INSTANCE", "ETCH_SNAPSHOT"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("ETCH_MODE", "remote")
    (tmp_path / "etch-config.json").write_text(json.dumps({"url": "https://host.test:8766"}), encoding="utf-8")
    (tmp_path / "hmac-secret").write_text("h" * 32, encoding="utf-8")
    (tmp_path / "host-ca.pem").write_text("pem", encoding="utf-8")
    bridge = mcp_server.raw_bridge("http://127.0.0.1:8766", url_explicit=False, token_file=None)
    assert (bridge.base_url, bridge.token, bridge.hmac_secret) == ("https://host.test:8766", TOKEN, "h" * 32)
    assert bridge.ca_file == str(tmp_path / "host-ca.pem") and bridge.instance_id == "default"
    assert not bridge.auto_idempotency and not bridge.compact_poll and bridge.timeout_s == 240
    env["token"].unlink()
    offline = mcp_server.raw_bridge("http://127.0.0.1:8766", url_explicit=False, token_file=None)
    assert offline.token == mcp_server.OFFLINE_TOKEN


def test_host_job_warnings_extend_the_tool_warnings():
    """B4: bridge.job_warnings used to overwrite value["warnings"]."""
    daily = Mock()

    def call_job(action, params, idempotency_key=None):
        etch_async.note_warning("host: unconfirmed Altium")   # what ManagedBridge.wait_job does per call
        return {"status": "succeeded", "warnings": ["own: partial export"]}
    daily.call_job.side_effect = call_job
    server, _ = daily_server(daily)
    value = call(server, "etch_call", {"action": "pcb.query"})["value"]
    assert value["warnings"] == ["own: partial export", "host: unconfirmed Altium"]


def test_render_document_runs_the_document_core(env, monkeypatch, tmp_path):
    from etch_for_altium import etch_render_doc
    seen = {}

    def render_documents(bridge, target, output_directory, **kwargs):
        seen.update(target=target, **kwargs)
        return {"output_directory": str(tmp_path / "out"), "documents": [
            {"document": target, "files": [{"file": "a.png"}, {"file": "b.png"}]}]}
    monkeypatch.setattr(etch_render_doc, "render_documents", render_documents)
    server, _ = daily_server(Mock())
    value = call(server, "etch_render", {"document": "C:\\w\\b.PcbDoc", "part": ["U1,U2"], "layers": ["Top"],
                                         "region": "0mm,0mm,10mm,10mm", "size": "800x600"})["value"]
    assert seen["target"] == "C:\\w\\b.PcbDoc" and seen["parts"] == ["U1", "U2"] and seen["size"] == (800, 600)
    assert value["file_count"] == 2 and value["exit_code"] == 0


def test_mcp_config_entry_carries_the_profile_without_secrets(tmp_path):
    from etch_for_altium import etch_mcp_config
    variables = {"ETCH_MCP_PROFILE": "all", "ETCH_TOKEN": "secret", "ETCH_HMAC_SECRET": "s"}
    entry = etch_mcp_config.server_entry(env=variables, python="/py", src=tmp_path, all_tools=True)
    assert entry["args"][-1] == "--all-tools" and entry["env"]["ETCH_MCP_PROFILE"] == "all"
    assert "secret" not in json.dumps(entry) and "ETCH_HMAC_SECRET" not in entry["env"]
    assert "--all-tools" not in etch_mcp_config.server_entry(env={}, python="/py", src=tmp_path)["args"]


# --------------------------------------------------------------------------- review round 1: policy on every route

class Recorder:
    """A server whose every host route (CLI child, daily client, raw client) records instead of running."""

    def __init__(self, monkeypatch, profile="hybrid"):
        self.runs = []
        monkeypatch.setattr(mcp_server, "run_cli", lambda argv: (self.runs.append(("cli", argv)), (0, "{}", ""))[1])
        self.daily = Mock(name="daily")
        self.daily.job_warnings = []
        self.daily.call_job.side_effect = lambda *a, **k: (self.runs.append(("daily", a)), {"status": "succeeded"})[1]
        self.raw = Mock(name="raw")
        self.server = McpServer(self.raw, daily_bridge_factory=lambda: self.daily, profile=profile)

    def ran(self):
        return bool(self.runs) or any(not name.startswith("get_job") for name, *_ in self.raw.method_calls)


@pytest.mark.usefixtures("restricted_mcp")
def test_every_catalog_name_is_classified_against_the_human_only_and_deny_tables(monkeypatch):
    tools = mcp_server.PROFILES["all"]
    maturity = {row["action"]: row["maturity"] for row in etch_actions.catalogue()}
    for row in etch_mcp_catalog.entries(tools):
        name = row["name"]
        wire = etch_naming.wire_name(name)      # canonical rows run as their wire action
        for tool in ("etch_exec_read", "etch_exec"):
            recorder = Recorder(monkeypatch)
            result = call(recorder.server, tool, {"name": name, "params": {}})
            value = result["value"]
            error = value.get("error") if isinstance(value, dict) else None
            code = error.get("code") if isinstance(error, dict) else None
            if wire in etch_mcp_catalog.HUMAN_ONLY:
                assert code == "USER_STEP" and not recorder.ran(), (tool, name)
            elif row["kind"] == "action" and not maturity[wire].startswith("available"):
                assert code == "NOT_PROMOTED" and not recorder.ran(), (tool, name)
            elif tool == "etch_exec_read" and not row["read_only"]:
                # `settings set` without dry_run reaches a person-only action (conditional user step)
                expected = {"NOT_READ_ONLY", "USER_STEP"} if name == "settings set" else {"NOT_READ_ONLY"}
                assert code in expected and not recorder.ran(), (tool, name)
            # Denied params are refused on every route, before anything runs.
            recorder = Recorder(monkeypatch)
            denied = call(recorder.server, tool, {"name": name, "params": {"fault_before_member": "m"}})
            assert denied["isError"] and not recorder.ran(), (tool, name)
        described = etch_mcp_catalog.describe(name, tools)
        params = described.get("params") or {}
        names = {item["name"] for item in params} if isinstance(params, list) else set(params)
        assert not names & etch_mcp_catalog.DENIED_PARAMS, name
    approvals = {row["name"]: row["read_only"] for row in etch_mcp_catalog.entries(tools)}
    assert not any(approvals[name] for name in ("plan.approve", "plan.reject", "system.upgrade_gate.accept_canary",
                                                "system.upgrade_gate.run", "design.show", "workspace.open_project"))
    assert approvals["plan.approve"] is False and approvals["release approve"] is False and approvals["etch_capture_ui"] is False


@pytest.mark.usefixtures("restricted_mcp")
def test_model_apply_is_refused_on_every_route(monkeypatch):
    apply = {"action": "library.model_transform.apply", "params": {"path": "C:\\w\\L.PcbLib"}}
    recorder = Recorder(monkeypatch)
    assert call(recorder.server, "etch_exec", {"name": "library.model_transform.apply", "params": {}})["value"][
        "error"]["code"] == "USER_STEP"
    assert call(recorder.server, "etch_exec", {"name": "etch_submit", "params": apply})["value"][
        "error"]["code"] == "USER_STEP"
    assert "unknown tool" in direct(recorder.server, "etch_call", apply)["error"]["message"]
    assert not recorder.ran()
    legacy = Recorder(monkeypatch, profile="all")
    for tool in ("etch_call", "etch_submit"):
        result = call(legacy.server, tool, apply)
        assert result["isError"] and result["value"]["error"]["code"] == "USER_STEP", tool
    legacy.raw.get_job.return_value = {"id": "a" * 32, "action": "library.model_transform.apply", "params": {}}
    replay = call(legacy.server, "etch_exec", {"name": "etch_replay", "params": {"job_id": "a" * 32, "idempotency_key": "k"}})
    assert replay["isError"] and replay["value"]["error"]["code"] == "USER_STEP"
    assert not replay["value"]["error"]["message"].startswith("USER_STEP")
    assert not legacy.runs and not legacy.raw.replay_job.called and not legacy.raw.submit.called


def test_fault_before_member_is_refused_on_every_route(monkeypatch):
    from etch_for_altium.etch_cli import build_parser
    recorder = Recorder(monkeypatch, profile="all")
    fault = {"request_path": "r", "fault_before_member": "m"}
    routes = [("etch_exec", {"name": "convergence apply", "params": {"request": "r", "fault_before_member": "m"}}),
              ("etch_exec", {"name": "project.convergence.apply", "params": fault}),
              ("etch_exec", {"name": "etch_submit", "params": {"action": "project.convergence.apply", "params": fault}}),
              ("etch_submit", {"action": "project.convergence.apply", "params": fault}),
              ("etch_call", {"action": "project.convergence.apply", "params": fault}),
              ("etch_convergence_apply", fault)]
    for tool, arguments in routes:
        result = call(recorder.server, tool, arguments)
        text = json.dumps(result["value"])   # convergence apply is also a user step now (decision A)
        assert result["isError"] and ("fault_before_member" in text or "USER_STEP" in text), (tool, arguments)
    assert not recorder.ran()
    for name in ("convergence apply", "project.convergence.apply"):
        assert "fault_before_member" not in json.dumps(etch_mcp_catalog.describe(name, mcp_server.PROFILES["all"])["params"])
    convergence = build_parser()._subparsers._group_actions[0].choices["convergence"]
    apply_parser = convergence._subparsers._group_actions[0].choices["apply"]
    assert "--fault-before-member" not in apply_parser.format_help()


def test_read_only_verbs_that_write_and_design_file_outputs_are_refused(monkeypatch, tmp_path):
    recorder = Recorder(monkeypatch)
    pruned = call(recorder.server, "etch_exec_read", {"name": "snapshot", "params": {"prune": True}})
    assert pruned["value"]["error"]["code"] == "NOT_READ_ONLY"
    board = tmp_path / "b.PcbDoc"
    board.write_text("x")
    clobber = call(recorder.server, "etch_exec_read", {"name": "export", "params": {"project": "p.PrjPcb", "out": str(board)}})
    assert clobber["value"]["error"]["code"] == "NOT_READ_ONLY"
    assert not recorder.ran()
    fresh = {"name": "export", "params": {"project": "p.PrjPcb", "out": str(tmp_path / "d.json")}}
    assert call(recorder.server, "etch_exec_read", fresh)["value"]["error"]["code"] == "NOT_READ_ONLY"   # any output (F9)
    assert not recorder.ran()
    assert not call(recorder.server, "etch_exec", fresh).get("isError") and recorder.runs
    by_name = {tool["name"]: tool for tool in mcp_server.PROFILES["all"]}
    assert by_name["etch_capture_ui"]["annotations"] == {"readOnlyHint": False, "destructiveHint": False}


def test_positional_values_cannot_become_options(monkeypatch):
    from etch_for_altium.etch_cli import build_parser
    parser = build_parser()
    for name, params, dest in (("snapshot", {"project": "--prune"}, "project"), ("check", {"path": "--instance=other"}, "path")):
        argv = etch_mcp_catalog.command_words(name) + etch_mcp_catalog.verb_argv(name, params)
        args = parser.parse_args(argv)
        assert getattr(args, dest) == params[dest] and not getattr(args, "prune", False)
        assert getattr(args, "instance", None) != "other"
    recorder = Recorder(monkeypatch)
    bad = call(recorder.server, "etch_exec", {"name": "model preview", "params": {
        "library": "L.PcbLib", "footprint": "F", "views": ["top", "--coarse"]}})
    assert bad["isError"] and "must not start with '-'" in bad["value"]["error"]["message"] and not recorder.ran()


def test_bad_exec_input_is_a_tool_error_not_a_protocol_error(monkeypatch):
    recorder = Recorder(monkeypatch)
    # etch_exec authorizes first, so non-object params get the guard's own code (INVALID).
    result = call(recorder.server, "etch_exec_read", {"name": "islands", "params": "nope"})
    assert result["isError"] and result["value"]["error"]["code"] == "INVALID" and not recorder.ran()
    for tool, arguments in (("etch_describe", {}),
                            ("etch_search", {"limit": "many"})):
        result = call(recorder.server, tool, arguments)
        assert result["isError"] and result["value"]["error"]["code"] == "INVALID_PARAMS", (tool, arguments)
    assert len(call(recorder.server, "etch_search", {"limit": 0})["value"]["results"]) == 1
    for tool, arguments in (("etch_exec", {"name": "no.such.action"}), ("etch_describe", {"name": "zz"})):
        result = call(recorder.server, tool, arguments)     # an unknown name is UNDECLARED on every route
        assert result["isError"] and result["value"]["error"]["code"] == "UNDECLARED", (tool, arguments)


def test_run_cli_times_out_with_a_clear_error(monkeypatch):
    import subprocess

    def slow(*args, **kwargs):
        raise subprocess.TimeoutExpired(args[0], kwargs["timeout"], output=b"", stderr=b"etch: waiting\n")
    monkeypatch.setattr(subprocess, "run", slow)
    monkeypatch.setenv("ETCH_MCP_EXEC_TIMEOUT", "5")
    code, out, err = mcp_server.run_cli(["sync", "--", "p.PrjPcb"])
    value = mcp_server._cli_result(code, out, err)
    assert code == 124 and value["error"]["code"] == "EXEC_TIMEOUT" and "5 s" in value["error"]["message"]
    assert value["log"] == ["waiting"]


def test_raw_bridge_starts_offline_on_any_config_error(monkeypatch):
    monkeypatch.setattr(etch_daily, "configured_bridge", Mock(side_effect=RuntimeError("broken config")))
    assert mcp_server.raw_bridge("http://x:1", url_explicit=True, token_file=None).token == mcp_server.OFFLINE_TOKEN


def test_url_equals_form_is_explicit_and_forwarded(monkeypatch):
    import io
    seen = {}

    class Capture:
        def __init__(self, bridge, factory, *, profile, cli_args):
            seen.update(profile=profile, cli_args=cli_args)
    monkeypatch.setattr(mcp_server, "McpServer", Capture)
    monkeypatch.setattr(mcp_server, "raw_bridge", lambda url, url_explicit, token_file: seen.update(
        url=url, explicit=url_explicit))
    monkeypatch.delenv("ETCH_URL", raising=False)
    monkeypatch.delenv("ETCH_MCP_PROFILE", raising=False)
    monkeypatch.setattr("sys.stdin", io.StringIO(""))
    # main() sets the confine variable for the process; register it so it is undone after this test.
    monkeypatch.setenv("ETCH_MCP_CONFINE", "0")
    assert mcp_server.main(["--url=https://h:9", "--all-tools"]) == 0
    assert seen == {"url": "https://h:9", "explicit": True, "profile": "all", "cli_args": ["--url", "https://h:9"]}


def test_search_hides_rows_that_are_not_callable_here_and_counts_them(monkeypatch):
    """Not-promoted actions (MCP refuses them) and, in a build without the private overlay, overlay-only actions
    stay out of search unless include_hidden; the reply counts them. The CLI flag gives the same JSON."""
    monkeypatch.setattr(etch_mcp_catalog, "_overlay_build", lambda: False)
    unpromoted = next(row["action"] for row in etch_actions.catalogue()
                      if not row["maturity"].startswith("available") and not row["action"].endswith(("plan", "apply", "pull")))
    shown = mcp_server.search_reply({"query": unpromoted})
    assert unpromoted not in {row["name"] for row in shown["results"]} and shown["hidden"]["not_promoted"] >= 1
    every = mcp_server.search_reply({"query": unpromoted, "include_hidden": True})
    row = next(row for row in every["results"] if row["name"] == unpromoted)
    assert row["hidden"] == "not promoted" and "hidden" not in every
    overlay = next(iter(etch_actions.overlay_requirements()["unavailable"]))
    assert overlay not in {row["name"] for row in mcp_server.search_reply({"query": overlay, "limit": 500})["results"]}
    full = mcp_server.search_reply({"limit": 100000})
    assert len(json.dumps(full, separators=(",", ":")).encode()) < 32 * 1024 and full["truncated_by"]


def test_eco_and_board_forward_the_reviewed_plan_hash_and_refuse_it_outside_apply(monkeypatch):
    from etch_for_altium import etch_board
    seen = {}

    def fake_eco(bridge, stager, project, *, pcb=None, apply=False, only=None, deny_kinds=None, to="pcb", log=None,
                 expected_plan_hash=None):
        seen["eco"] = expected_plan_hash
        return {"operations": [], "blockers": [], "selected": 0, "applied": False}

    def fake_board(bridge, stager, project, *, pcb=None, setup=None, dry_run=False, log=None, expected_plan_hash=None):
        seen["board"] = expected_plan_hash
        return {"changes": {}, "applied": []}

    monkeypatch.setattr(etch_ops, "eco", fake_eco)
    monkeypatch.setattr(etch_board, "apply", fake_board)
    monkeypatch.setattr(etch_ops, "require_resolvable", lambda project: None)
    server, _ = daily_server(Mock(name="daily"))
    call(server, "etch_eco", {"project": "C:\\w\\p\\B.PrjPcb", "apply": True, "expected_plan_hash": "sha256:r"})
    call(server, "etch_board", {"mode": "apply", "project": "C:\\w\\p\\B.PrjPcb", "expected_plan_hash": "h"})
    assert seen == {"eco": "sha256:r", "board": "h"}
    seen.clear()
    eco = call(server, "etch_eco", {"project": "C:\\w\\p\\B.PrjPcb", "expected_plan_hash": "sha256:r"})
    board = call(server, "etch_board", {"mode": "apply", "dry_run": True, "project": "C:\\w\\p\\B.PrjPcb",
                                        "expected_plan_hash": "h"})
    assert seen == {} and "ARGUMENT_NOT_ALLOWED" in json.dumps(eco) and "ARGUMENT_NOT_ALLOWED" in json.dumps(board)
