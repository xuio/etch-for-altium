"""Code mode (preview) wiring: MCP etch_code behind ETCH_MCP_PROFILE=hybrid+code and its CLI twin `etch run`.
Offline: the fake CPython runner stands in for Pyodide on Deno, a fake etch_exec_read route for the host."""
import io
import json
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_cli, etch_code, etch_mcp_catalog, etch_ops, etch_daily, mcp_server
from test_etch_code import FAKE

FAMILIES, EFFECTS = etch_code.surface()
STUB = {action: f"{module}.{fn}" for module, fns in FAMILIES.items() for fn, action in fns.items()}


def _allowed_read() -> str:
    for action, effect in sorted(EFFECTS.items()):
        decision = etch_mcp_catalog.authorize(etch_mcp_catalog.Call("action", action, {}), "read-only",
                                              read_only_route=True)
        if effect == "read" and not isinstance(decision, etch_mcp_catalog.Refusal):
            return action
    raise AssertionError("no read action passes the read-only guard with empty params")


READ = _allowed_read()
WRITE = next(action for action, effect in sorted(EFFECTS.items()) if effect == "write-design")


@pytest.fixture
def srv(monkeypatch):
    monkeypatch.setattr(etch_code, "runtime_command", lambda env=None: FAKE)
    server = mcp_server.McpServer(Mock(), profile="hybrid+code")
    server.exec_calls = []

    def fake_exec(arguments, *, read_only):
        server.exec_calls.append((arguments["name"], read_only))
        return mcp_server._text_result({"value": 7, "warnings": ["w1"]})
    monkeypatch.setattr(server, "_exec", fake_exec)
    return server


def code(server, arguments):
    reply = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                           "params": {"name": "etch_code", "arguments": arguments}})
    return reply.get("result"), (json.loads(reply["result"]["content"][0]["text"]) if "result" in reply else reply)


def test_profile_hybrid_code_lists_etch_code_only_there(monkeypatch):
    monkeypatch.setenv("ETCH_MCP_PROFILE", "hybrid+code")
    assert mcp_server.profile_from(False) == "hybrid+code" and mcp_server.profile_from(True) == "all"
    monkeypatch.setenv("ETCH_MCP_PROFILE", "")
    assert mcp_server.profile_from(False) == "hybrid+code"
    monkeypatch.setenv("ETCH_MCP_PROFILE", "hybrid")
    assert mcp_server.profile_from(False) == "hybrid"
    names = {p: {tool["name"] for tool in tools} for p, tools in mcp_server.PROFILES.items()}
    assert "etch_code" in names["hybrid+code"] and "etch_code" not in names["hybrid"] | names["all"]
    assert names["hybrid+code"] - {"etch_code"} == names["hybrid"]
    tool = next(t for t in mcp_server.PROFILES["hybrid+code"] if t["name"] == "etch_code")
    assert tool["annotations"] == {"readOnlyHint": True}


def test_etch_code_is_unknown_in_the_plain_hybrid_profile():
    reply = mcp_server.McpServer(Mock()).handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                                                "params": {"name": "etch_code", "arguments": {"script": "result = 1"}}})
    assert reply["error"]["code"] == -32602 and "unknown tool etch_code" in reply["error"]["message"]


def test_read_call_runs_on_the_etch_exec_read_route(srv):
    result, value = code(srv, {"script": f"import etch_api\nresult = etch_api.{STUB[READ]}()['value']"})
    assert not result.get("isError") and value["ok"] and value["result"] == 7
    assert srv.exec_calls == [(READ, True)]
    assert value["safety"] == [{"call": 1, "name": READ, "warnings": ["w1"]}]


def test_write_action_refused_before_any_route(srv):
    script = (f"import etch_api\ntry:\n    etch_api.{STUB[WRITE]}()\nexcept etch_api.EtchCallError as e:\n"
              "    result = e.code")
    _, value = code(srv, {"script": script})
    assert value["result"] == "CODE_WRITE_REFUSED" and srv.exec_calls == []


def test_guard_refusal_in_read_only_mode_reaches_the_script(srv, monkeypatch):
    real = etch_mcp_catalog.authorize
    monkeypatch.setattr(etch_mcp_catalog, "authorize", lambda call, mode=None, **kw: (
        etch_mcp_catalog.Refusal("READ_ONLY", f"mode={mode}") if call.name == READ else real(call, mode, **kw)))
    script = (f"import etch_api\ntry:\n    etch_api.{STUB[READ]}()\nexcept etch_api.EtchCallError as e:\n"
              "    result = [e.code, str(e)]")
    _, value = code(srv, {"script": script})
    assert value["result"][0] == "READ_ONLY" and "mode=read-only" in value["result"][1] and srv.exec_calls == []


def test_undeclared_argument_and_bad_cap_are_refused(srv):
    result, value = code(srv, {"script": "result = 1", "approve": True})
    assert result["isError"] and value["error"]["code"] == "UNDECLARED"
    result, value = code(srv, {"script": "result = 1", "max_calls": 0})
    assert result["isError"] and value["error"]["code"] == "CODE_BAD_PARAMS"


def test_error_reply_becomes_the_calls_code():
    with pytest.raises(etch_code.CodeCallRefused) as exc:
        mcp_server._code_reply(mcp_server._refusal_result("DESIGN_FILE", "no"))
    assert exc.value.code == "DESIGN_FILE"
    assert mcp_server._code_reply(mcp_server._text_result({"a": 1})) == {"a": 1}


def test_cli_run_is_the_twin(monkeypatch, tmp_path, capsys):
    monkeypatch.setattr(etch_code, "runtime_command", lambda env=None: FAKE)
    monkeypatch.setattr(etch_daily, "load_settings", lambda: {})
    seen = []

    def job(bridge, settings, action, params, **kw):
        seen.append(action)
        return {"status": "succeeded", "result": {"n": 3}}
    monkeypatch.setattr(etch_ops, "call_job_file_result", job)
    script = tmp_path / "s.py"
    script.write_text(f"import etch_api\nprint('hi')\nresult = etch_api.{STUB[READ]}()\n"
                      f"try:\n    etch_api.{STUB[WRITE]}()\nexcept etch_api.EtchCallError as e:\n    result = [result, e.code]")
    args = etch_cli.build_parser().parse_args(["run", str(script), "--max-calls", "4", "--json"])
    assert etch_cli._run_script(Mock(), args) == 0
    out = json.loads(capsys.readouterr().out)
    assert out["ok"] and out["result"][1] == "CODE_WRITE_REFUSED" and out["stdout"].strip() == "hi"
    assert out["caps"]["max_calls"] == 4 and seen == [READ]


def test_large_host_reply_reaches_the_script_in_full_only_the_result_is_capped(srv, monkeypatch, tmp_path):
    """F1: inside code mode a proxied reply is never spilled to a cache file the sandbox cannot read; the script's
    own result still follows the normal reply cap (spill shape), and so does every reply outside code mode."""
    from types import SimpleNamespace
    monkeypatch.setenv("ETCH_REPLY_INLINE_MAX_BYTES", "1024")
    monkeypatch.setattr(etch_daily, "load_settings", lambda: SimpleNamespace(state_dir=str(tmp_path)))
    rows = [{"net": f"N{i}", "pins": i} for i in range(200)]
    monkeypatch.setattr(srv, "_exec", lambda arguments, *, read_only: mcp_server._text_result({"rows": rows}))
    _, value = code(srv, {"script": f"import etch_api\nr = etch_api.{STUB[READ]}()\nresult = len(r['rows'])"})
    assert value["ok"] and value["result"] == 200
    _, value = code(srv, {"script": f"import etch_api\nresult = etch_api.{STUB[READ]}()['rows']"})
    assert value["result_inline"] is False and value["result_file"]["bytes"] > 1024
    assert json.loads(mcp_server._text_result({"rows": rows})["content"][0]["text"])["result_inline"] is False


def test_canonical_param_names_resolve_before_the_guard(srv):
    """F2: a renamed param (project -> project_path) is resolved to the wire name first, then authorized (both walls),
    exactly like etch_exec_read; the wire call reaches the route."""
    seen = []
    srv._exec = lambda arguments, *, read_only: (seen.append(arguments), mcp_server._text_result({"ok": 1}))[1]
    stub = STUB["project.compile_diagnostics"]
    _, value = code(srv, {"script": f"import etch_api\nresult = etch_api.{stub}(project='x.PrjPcb')"})
    assert value["ok"], value.get("error")
    assert seen == [{"name": "project.compile_diagnostics", "params": {"project_path": "x.PrjPcb"}}]


def test_default_server_profile_is_hybrid_code_and_one_flag_goes_back(monkeypatch):
    seen = []

    class Capture:
        def __init__(self, bridge, factory, *, profile, cli_args):
            seen.append(profile)
    monkeypatch.setattr(mcp_server, "McpServer", Capture)
    monkeypatch.setattr(mcp_server, "raw_bridge", lambda url, url_explicit, token_file: None)
    monkeypatch.delenv("ETCH_MCP_PROFILE", raising=False)
    monkeypatch.setenv("ETCH_MCP_CONFINE", "0")
    for argv in ([], ["--profile", "hybrid"], ["--profile", "all"], ["--all-tools"]):
        monkeypatch.setattr("sys.stdin", io.StringIO(""))
        assert mcp_server.main(argv) == 0
    assert seen == ["hybrid+code", "hybrid", "all", "all"]


def test_etch_code_description_carries_the_usage_guideline():
    tool = next(t for t in mcp_server.PROFILES["hybrid+code"] if t["name"] == "etch_code")
    text = tool["description"]
    assert ">=3 etch calls" in text and "single lookup or change" in text and "Preview" not in text


def test_etch_code_description_points_to_in_script_discovery_and_maps_the_families():
    """CODEREF1: search/help pointer, the generated family map, the plain tools for one lookup; guideline kept."""
    text = next(t for t in mcp_server.PROFILES["hybrid+code"] if t["name"] == "etch_code")["description"]
    assert "etch_api.search(" in text and "etch_api.help(" in text
    assert all(family in text for family in FAMILIES) and len(text) < 2000
    assert all(tool in text for tool in ("etch_find", "etch_show", "etch_summary", "etch_exec_read"))
    assert ">=3 etch calls" in text and "single lookup or change" in text


def test_etch_run_help_names_the_discovery_helpers():
    """H115 twin: `etch run` says the same as the MCP description about search/help."""
    from etch_for_altium import etch_cli
    parser = etch_cli.build_parser()
    run_help = next(a for a in parser._subparsers._group_actions[0].choices["run"]._actions if a.dest == "script").help
    assert "etch_api.search(" in run_help and "etch_api.help(" in run_help


def test_call_cap_default_is_64_on_mcp_and_cli():
    """MCP etch_code and `etch run` both default to 64 calls (max 200) and say so."""
    tool = next(t for t in mcp_server.PROFILES["hybrid+code"] if t["name"] == "etch_code")
    schema = tool["inputSchema"]["properties"]["max_calls"]
    assert "max_calls (default 64, max 200)" in tool["description"]
    assert schema["maximum"] == 200 and "default 64" in schema["description"]
    assert etch_cli.build_parser().parse_args(["run", "s.py"]).max_calls == 64


def test_etch_run_is_dispatched_by_main(monkeypatch, tmp_path):
    # `etch run` was parsed but fell through to AssertionError(run) in _main: the twin test called _run_script only
    seen = []
    monkeypatch.setattr(etch_cli, "_run_script", lambda bridge, args: seen.append(args.script) or 7)
    monkeypatch.setattr(etch_daily, "configured_bridge", lambda *a, **k: Mock())
    assert etch_cli.main(["run", str(tmp_path / "s.py")]) == 7 and seen == [str(tmp_path / "s.py")]
