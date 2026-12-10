"""Security fixes: MCP user steps (F2 / decision A), MCP local-path confinement (F9 / decision D), loopback
without proxies (F3) and the server identity proof before the bearer token (F4). Each test is the review's attack."""

import json
import os
import re
import shlex
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import Mock
from urllib.parse import parse_qs, urlsplit
from urllib.request import ProxyHandler

import pytest

from etch_for_altium import etch_mcp_catalog, managed_bridge, mcp_server
from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError
from test_mcp_server import Recorder, call

TOKEN = "t" * 40


# --------------------------------------------------------------------------- F2: MCP may not approve

STEP_NAMES = ["release approve", "release reject", "convergence apply", "release batch apply", "model apply", "plan.approve", "plan.reject",
              "project.convergence.apply", "library.release.publish", "library.model_transform.apply"]


def _refused_as_user_step(result):
    text = json.dumps(result["value"])
    return result["isError"] and "USER_STEP" in text


@pytest.mark.usefixtures("restricted_mcp")
@pytest.mark.parametrize("profile", ["hybrid", "all"])
def test_user_steps_are_refused_on_every_mcp_route(monkeypatch, profile):
    recorder = Recorder(monkeypatch, profile=profile)
    recorder.raw.get_job.return_value = {"id": "j", "action": "plan.approve", "params": {}}
    approval = {"plan_path": "p.json", "review_path": "r.json", "approval_path": "a.json", "tier": "top",
                "assertion_path": "C:/Etch/operator-assertion.json", "directive_ref": "user said so"}
    routes = [("etch_exec", {"name": name, "params": {}}) for name in STEP_NAMES]
    routes += [("etch_exec", {"name": "release approve", "params": {"plan": "p", "review": "r", "approval": "a",
                                                              "tier": "top", "assertion": "x"}}),
               ("etch_exec", {"name": "etch_submit", "params": {"action": "plan.approve", "params": approval}}),
               ("etch_exec", {"name": "etch_replay", "params": {"job_id": "j", "idempotency_key": "k"}}),
               ("etch_exec", {"name": "etch_upload_artifact", "params": {
                   "source": "x.PcbDoc", "native_path": "C:/Etch/b.PcbDoc", "overwrite": True,
                   "expected_current_sha256": "0" * 64}})]
    if profile == "all":
        routes += [("etch_approve", approval), ("etch_reject", {"plan_path": "p"}),
                   ("etch_convergence_apply", {"request_path": "r"}),
                   ("etch_apply_release", {"manifest": "m.json", "journal": "j.json"}),
                   ("etch_submit", {"action": "plan.approve", "params": approval}),
                   ("etch_call", {"action": "plan.approve", "params": approval}),
                   ("etch_call", {"action": "library.release.publish", "params": {}}),
                   ("etch_replay", {"job_id": "j", "idempotency_key": "k"}),
                   ("etch_upload_artifact", {"source": "x.PcbDoc", "native_path": "C:/Etch/b.PcbDoc", "overwrite": True})]
    for tool, arguments in routes:
        result = call(recorder.server, tool, arguments)
        assert _refused_as_user_step(result), (tool, arguments)
    assert not recorder.ran()


@pytest.mark.usefixtures("restricted_mcp")
def test_user_step_refusal_names_the_cli_command(monkeypatch):
    recorder = Recorder(monkeypatch, profile="all")
    for name, verb in (("plan.approve", "release approve"), ("etch_reject", "release reject"), ("project.convergence.apply",
                                                                                 "convergence apply"),
                       ("etch_apply_release", "release batch apply")):
        result = call(recorder.server, "etch_exec", {"name": name, "params": {}}) if "." in name \
            else call(recorder.server, name, {})
        value = result["value"]
        assert value["error"]["code"] == "USER_STEP" and value["command"].startswith(f"etch {verb}"), name
        assert value["command"] in value["error"]["message"] and "ask them to run" in value["error"]["message"]
    upload = call(recorder.server, "etch_upload_artifact", {"source": "a", "native_path": "b", "overwrite": True})
    assert "etch apply" in upload["value"]["error"]["message"]


def test_user_step_commands_parse_with_the_etch_parser():
    from etch_for_altium.etch_cli import _command_path, build_parser
    parser = build_parser()
    for step, command in etch_mcp_catalog.HUMAN_STEP_COMMAND.items():
        args = parser.parse_args(shlex.split(command.replace("<low|elevated|top>", "top"))[1:])
        path = _command_path(args)
        assert any(name == path or name.startswith(path + " ") for name in etch_mcp_catalog.VERBS), step
        assert command.startswith("etch " + path), step


@pytest.mark.usefixtures("restricted_mcp")
def test_read_only_and_ordinary_tools_still_work(monkeypatch, tmp_path):
    recorder = Recorder(monkeypatch)
    assert not call(recorder.server, "etch_search", {"query": "approve"}).get("isError")
    described = call(recorder.server, "etch_describe", {"name": "release approve"})["value"]
    assert described["human_only"] and "etch release approve" in described["human_only"]
    assert not call(recorder.server, "etch_exec_read", {"name": "islands", "params": {}}).get("isError")
    assert not call(recorder.server, "etch_exec_read", {"name": "pcb.components.inspect", "params": {}}).get("isError")
    source = tmp_path / "new.json"
    source.write_text("{}")
    recorder.raw.upload_artifact.return_value = {"status": "staged"}
    staged = call(recorder.server, "etch_exec", {"name": "etch_upload_artifact", "params": {
        "source": str(source), "native_path": "C:/Etch/new.json"}})
    assert not staged.get("isError") and recorder.raw.upload_artifact.called    # create-only upload stays allowed


def test_uncatalogued_native_actions_are_refused(monkeypatch):
    recorder = Recorder(monkeypatch, profile="all")
    for tool, arguments in (("etch_submit", {"action": "test.approval.mint", "params": {}}),
                            ("etch_call", {"action": "test.approval.mint"}),
                            ("etch_exec", {"name": "etch_submit", "params": {"action": "test.approval.mint"}})):
        result = call(recorder.server, tool, arguments)
        assert result["isError"] and "not a catalogued native action" in json.dumps(result["value"]), tool
    assert not recorder.ran()


# --------------------------------------------------------------------------- F9: local paths stay inside the roots

@pytest.fixture
def project(tmp_path, monkeypatch):
    root = tmp_path / "project"
    root.mkdir()
    (tmp_path / "outside").mkdir()
    monkeypatch.chdir(root)
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    return root


def test_mcp_paths_outside_the_project_are_refused(monkeypatch, project, tmp_path):
    recorder = Recorder(monkeypatch, profile="all")
    (project / "escape").symlink_to(tmp_path / "outside")
    secret = tmp_path / "outside" / "server.json"
    secret.write_text("{}")
    bad = ["../outside/x.json", str(secret), "escape/server.json", "\\\\attacker\\share\\x", "//attacker/share/x",
           "\\\\?\\C:\\Etch\\x", "NUL", "out/CON.txt", "~/.ssh/id_rsa"]
    for value in bad:
        for tool, arguments in (
                ("etch_upload_artifact", {"source": value, "native_path": "C:/Etch/x.json"}),
                ("etch_download_artifact", {"job_id": "j", "artifact_id": "a", "destination": value}),
                ("etch_exec_read", {"name": "drift", "params": {"input": value}}),
                ("etch_exec", {"name": "export", "params": {"project": "p.PrjPcb", "out": value}}),
                ("etch_exec", {"name": "etch_upload_artifact", "params": {"source": value, "native_path": "x"}}),
                ("etch_release", {"draft": value, "output": "o.json"})):
            result = call(recorder.server, tool, arguments)
            assert result["isError"] and "PATH_OUTSIDE_ROOTS" in json.dumps(result["value"]), (tool, value)
    assert not recorder.ran()


def test_mcp_paths_inside_the_project_and_extra_roots_pass(monkeypatch, project, tmp_path):
    inside = project / "a.json"
    inside.write_text("{}")
    roots = etch_mcp_catalog.path_roots()
    for value in ("a.json", str(inside), "sub/new.json", "./a.json"):
        assert etch_mcp_catalog.path_problem(value, roots) is None, value
    assert etch_mcp_catalog.path_problem(str(tmp_path / "outside" / "x"), roots)
    monkeypatch.setenv("ETCH_MCP_ROOTS", str(tmp_path / "outside"))
    assert etch_mcp_catalog.path_problem(str(tmp_path / "outside" / "x"), etch_mcp_catalog.path_roots()) is None
    etch_mcp_catalog.confine_paths({"net": "/R\\E\\S\\E\\T", "params": {"path": "/etc/passwd"},
                                    "native_path": "C:/Etch/x"})   # not client paths: never checked


def test_exec_read_never_writes_a_file(monkeypatch, project):
    recorder = Recorder(monkeypatch, profile="all")
    writes = [("drift", {"output": "o.json"}), ("evidence check", {"path": "p.PrjPcb", "report": "r.json"}),
              ("export", {"project": "p.PrjPcb", "out": "o.json"}), ("spice", {"project": "p.json", "out": "o.cir"}),
              ("digest", {"index": "i.json", "report": "r.json", "output": "o.json"}),
              ("review-queue", {"report": "r.json", "output": "o.json"}), ("board pull", {"project": "p.PrjPcb"}),
              ("release plan", {"path": "x.PcbLib"}), ("mcad export", {"project": "p.PrjPcb"}),
              ("pcb.components.inspect", {"artifact_path": "C:/Etch/approval.json"}),
              ("etch_download_artifact", {"job_id": "j", "artifact_id": "a", "destination": "d.bin"})]
    for name, params in writes:
        result = call(recorder.server, "etch_exec_read", {"name": name, "params": params})
        assert result["isError"] and result["value"]["error"]["code"] == "NOT_READ_ONLY", name
    # A tool takes only its listed arguments: no hidden report_path write through the hybrid etch_check.
    hybrid = Recorder(monkeypatch)
    sneaky = call(hybrid.server, "etch_check", {"project": "p.PrjPcb", "report_path": "/tmp/x.json", "design": True})
    assert sneaky["isError"] and sneaky["value"]["error"]["code"] == "UNDECLARED"
    assert not recorder.ran() and not hybrid.ran()


def test_read_only_hints_hold_for_every_argument():
    for tool in mcp_server.PROFILES["all"] + mcp_server.PROFILES["hybrid"]:
        if not (tool.get("annotations") or {}).get("readOnlyHint"):
            continue
        writes = [key for key in (tool["inputSchema"].get("properties") or {})
                  if re.search(r"(^|_)(out|output|output_path|output_directory|destination|html_path|review_path)$", key)]
        assert not writes, (tool["name"], writes)
    assert {"etch_plan", "etch_review"}.isdisjoint(
        tool["name"] for tool in mcp_server.PROFILES["hybrid"] if tool["annotations"].get("readOnlyHint"))


# --------------------------------------------------------------------------- F3: loopback ignores proxies

def test_loopback_never_uses_a_proxy_and_remote_only_an_explicit_one(monkeypatch):
    for variable in ("HTTP_PROXY", "http_proxy", "HTTPS_PROXY", "https_proxy", "ALL_PROXY"):
        monkeypatch.setenv(variable, "http://proxy.example:3128")
    monkeypatch.delenv("NO_PROXY", raising=False)
    monkeypatch.delenv("ETCH_PROXY", raising=False)
    for url in ("http://127.0.0.1:8766/v1/jobs", "http://localhost:8766/x", "http://[::1]:8766/x",
                "https://127.0.0.2:9000/x"):
        assert managed_bridge.proxies_for(url) == {}, url
    assert managed_bridge.proxies_for("https://host.lan:8766/x") == {}          # system/env proxy ignored
    monkeypatch.setenv("ETCH_PROXY", "http://corp:8080")
    assert managed_bridge.proxies_for("https://host.lan:8766/x") == {"http": "http://corp:8080",
                                                                      "https": "http://corp:8080"}
    assert managed_bridge.proxies_for("http://127.0.0.1:8766/x") == {}


def test_the_opener_has_an_empty_proxy_handler(monkeypatch):
    monkeypatch.setenv("HTTP_PROXY", "http://proxy.example:3128")
    seen = {}

    class Opener:
        def open(self, request, timeout):
            raise AssertionError("stop")

    def build(*handlers):
        seen["proxies"] = [handler.proxies for handler in handlers if isinstance(handler, ProxyHandler)]
        return Opener()
    monkeypatch.setattr(managed_bridge, "build_opener", build)
    with pytest.raises(AssertionError):
        managed_bridge.urlopen("http://127.0.0.1:8766/v1/health", timeout=1)
    assert seen["proxies"] == [{}]


def test_a_real_proxy_never_sees_the_token(monkeypatch):
    """The review's reproduction: HTTP_PROXY set, the request to loopback must not reach the proxy."""
    hits = []
    proxy = _server(lambda handler: hits.append(handler.headers.get("Authorization")) or _reply(handler, 502, {}))
    plugin = _plugin_server()
    monkeypatch.setenv("HTTP_PROXY", f"http://127.0.0.1:{proxy.server_address[1]}")
    monkeypatch.setenv("http_proxy", f"http://127.0.0.1:{proxy.server_address[1]}")
    monkeypatch.delenv("NO_PROXY", raising=False)
    monkeypatch.delenv("no_proxy", raising=False)
    try:
        bridge = ManagedBridge(f"http://127.0.0.1:{plugin.server_address[1]}", TOKEN)
        assert bridge.capabilities() == {"ok": True}
    finally:
        proxy.shutdown(), plugin.shutdown()
    assert hits == []


# --------------------------------------------------------------------------- F4: server proof before the token

def _reply(handler, status, payload):
    body = json.dumps(payload).encode()
    handler.send_response(status)
    handler.send_header("Content-Type", "application/json")
    handler.send_header("Content-Length", str(len(body)))
    handler.end_headers()
    handler.wfile.write(body)


def _server(respond):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_GET(self):
            respond(self)

        do_POST = do_GET

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True).start()
    return server


def _plugin_server(*, token=TOKEN, proof=True, seen=None):
    def respond(handler):
        parts = urlsplit(handler.path)
        if seen is not None:
            seen.append(handler.headers.get("Authorization"))
        if parts.path == "/v1/health":
            value = {"status": "ok", "instance_id": "default"}
            nonce = parse_qs(parts.query).get("proof_nonce", [None])[0]
            if proof and nonce:
                value["server_proof"] = {"version": 1, "mac": managed_bridge.server_proof_mac(token, nonce, "default")}
            return _reply(handler, 200, value)
        if handler.headers.get("Authorization") != "Bearer " + TOKEN:
            return _reply(handler, 401, {"error": {"code": "UNAUTHORIZED"}})
        return _reply(handler, 200, {"ok": True})
    return _server(respond)


@pytest.mark.server_proof
def test_genuine_plugin_proves_itself_and_gets_the_token():
    seen = []
    plugin = _plugin_server(seen=seen)
    try:
        bridge = ManagedBridge(f"http://127.0.0.1:{plugin.server_address[1]}", TOKEN)
        assert bridge.capabilities() == {"ok": True}
        assert bridge.capabilities() == {"ok": True}      # cached: no second proof inside the TTL
    finally:
        plugin.shutdown()
    assert seen == [None, "Bearer " + TOKEN, "Bearer " + TOKEN]


@pytest.mark.server_proof
@pytest.mark.parametrize("kind", ["squatter", "wrong-mac", "old-plugin"])
def test_a_port_squatter_never_receives_the_token(kind):
    """F4: another local user binds the port while Altium is down; the client must not send the bearer."""
    seen = []
    if kind == "squatter":
        fake = _server(lambda handler: seen.append(handler.headers.get("Authorization")) or _reply(
            handler, 200, {"status": "ok", "server_proof": {"version": 1, "mac": "0" * 64}}))
    else:
        fake = _plugin_server(token="other" * 8, proof=kind == "wrong-mac", seen=seen)
    try:
        bridge = ManagedBridge(f"http://127.0.0.1:{fake.server_address[1]}", TOKEN)
        for attempt in (bridge.capabilities, lambda: bridge.call("pcb.query", {}), bridge.sync_status):
            with pytest.raises(ManagedBridgeError) as caught:
                attempt()
            code = caught.value.payload["error"]["code"]
            assert code == ("SERVER_PROOF_UNSUPPORTED" if kind == "old-plugin" else "SERVER_PROOF_INVALID")
            message = caught.value.payload["error"]["message"]
            assert TOKEN not in message and "token was not sent" in message
            if kind == "old-plugin":
                assert "upgrade" in message
    finally:
        fake.shutdown()
    assert seen and all(value is None for value in seen)       # only the unauthenticated health check arrived


@pytest.mark.server_proof
def test_pinned_tls_skips_the_proof():
    assert not managed_bridge.server_proof_needed("https://host:8766", "/x/host-ca.pem")
    assert managed_bridge.server_proof_needed("https://host:8766", None)
    assert managed_bridge.server_proof_needed("http://127.0.0.1:8766", "/x/host-ca.pem")


def test_proof_mac_matches_the_plugin_source():
    """The plugin computes the same string (ManagedHttpHost.ServerProof); known-answer vector."""
    assert managed_bridge.server_proof_mac("k" * 32, "ab" * 16, "default") == \
        __import__("hmac").new(b"k" * 32, b"etch-server-proof-v1\n" + b"ab" * 16 + b"\ndefault", "sha256").hexdigest()
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/ManagedHttpHost.cs").read_text()
    assert '"etch-server-proof-v1\\n" + nonce + "\\n" + ServerConfig.InstanceId' in source
    assert 'server_proof = ServerProof(context.Request.QueryString["proof_nonce"])' in source


# --------------------------------------------------------------------------- health pre-check before a submit

def _slow_health_server(delay_s, seen):
    def respond(handler):
        parts = urlsplit(handler.path)
        seen.append((handler.command, parts.path))
        if parts.path == "/v1/health":
            value = {"status": "ok", "instance_id": "par6"}
            nonce = parse_qs(parts.query).get("proof_nonce", [None])[0]
            if nonce:
                value["server_proof"] = {"version": 1, "mac": managed_bridge.server_proof_mac(TOKEN, nonce, "par6")}
            else:
                threading.Event().wait(delay_s)       # a busy host: the pre-check health answer is slow
            return _reply(handler, 200, value)
        return _reply(handler, 200, {"ok": True})
    return _server(respond)


def test_health_precheck_waits_for_a_busy_host():
    """A host that needs 6 s for /v1/health must not fail the submit (the old fixed 5 s pre-check did)."""
    seen = []
    plugin = _slow_health_server(6.0, seen)
    try:
        bridge = ManagedBridge(f"http://127.0.0.1:{plugin.server_address[1]}", TOKEN, timeout_s=30, instance_id="par6")
        assert bridge._request("POST", "/v1/jobs", {"action": "status"}) == {"ok": True}
    finally:
        plugin.shutdown()
    assert ("POST", "/v1/jobs") in seen
    assert managed_bridge.HEALTH_PRECHECK_TIMEOUT_CAP_S == 15.0


def test_health_precheck_timeout_says_so_and_submits_nothing():
    seen = []
    plugin = _slow_health_server(2.0, seen)
    try:
        bridge = ManagedBridge(f"http://127.0.0.1:{plugin.server_address[1]}", TOKEN, timeout_s=1, instance_id="par6")
        with pytest.raises(ManagedBridgeError) as caught:
            bridge._request("POST", "/v1/jobs", {"action": "status"})
    finally:
        plugin.shutdown()
    error = caught.value.payload["error"]
    assert error["code"] == "CONNECTION_ERROR"
    assert error["message"].startswith("health pre-check timed out after 1 s; no job was submitted")
    assert ("POST", "/v1/jobs") not in seen


def _slow_proof_server(delay_s, seen):
    def respond(handler):
        parts = urlsplit(handler.path)
        seen.append((handler.command, parts.path))
        if parts.path == "/v1/health":
            nonce = parse_qs(parts.query).get("proof_nonce", [None])[0]
            value = {"status": "ok", "instance_id": "default"}
            if nonce:
                threading.Event().wait(delay_s)       # a busy host: the server-proof health answer is slow
                value["server_proof"] = {"version": 1, "mac": managed_bridge.server_proof_mac(TOKEN, nonce, "default")}
            return _reply(handler, 200, value)
        return _reply(handler, 200, {"ok": True})
    return _server(respond)


@pytest.mark.server_proof
def test_server_proof_waits_for_a_busy_host():
    """A host that needs 6 s for the server-proof health answer must not fail the call (the old fixed 5 s did)."""
    seen = []
    plugin = _slow_proof_server(6.0, seen)
    try:
        bridge = ManagedBridge(f"http://127.0.0.1:{plugin.server_address[1]}", TOKEN, timeout_s=30)
        assert bridge._request("POST", "/v1/jobs", {"action": "status"}) == {"ok": True}
    finally:
        plugin.shutdown()
    assert seen == [("GET", "/v1/health"), ("POST", "/v1/jobs")]


@pytest.mark.server_proof
def test_server_proof_timeout_says_so_and_submits_nothing():
    seen = []
    plugin = _slow_proof_server(2.0, seen)
    try:
        bridge = ManagedBridge(f"http://127.0.0.1:{plugin.server_address[1]}", TOKEN, timeout_s=1)
        with pytest.raises(ManagedBridgeError) as caught:
            bridge._request("POST", "/v1/jobs", {"action": "status"})
    finally:
        plugin.shutdown()
    error = caught.value.payload["error"]
    assert error["code"] == "CONNECTION_ERROR"
    assert error["message"].startswith("server-proof health check timed out after 1 s; no job was submitted")
    assert "the token was not sent" in error["message"]
    assert ("POST", "/v1/jobs") not in seen
