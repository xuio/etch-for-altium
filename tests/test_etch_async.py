"""Long calls return a job handle (wait_seconds): MCP and CLI against a fake slow host, no Altium."""
from __future__ import annotations

import json
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import pytest

from etch_for_altium import etch_async, mcp_server
from etch_for_altium.etch_cli import main
from etch_for_altium.managed_bridge import JobWaitTimeout, ManagedBridge

ACTION = "altium.selection.inspect"   # read-only, canonical name; the fake host answers any action the same way


class SlowHost:
    """POST /v1/jobs -> queued (hold_queue) or running; GET /v1/jobs/{id} -> running with progress until
    ``release`` is set, then succeeded; POST .../cancel -> canceled when queued, else 409 JOB_NOT_CANCELLABLE."""

    def __init__(self) -> None:
        self.jobs: dict[str, dict] = {}
        self.release = threading.Event()
        self.hold_queue = False
        self.result: dict = {"rows": [{"kind": "pad", "x": 1}], "total": 1}
        self.done_ids: set[str] = set()          # jobs released one by one (``release`` releases all)
        self.next_warnings: list[str] = []       # popped per submitted job: that job's host warning
        self.stream = False                      # offer a job stream that never sends an event
        host = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):   # noqa: D401  (quiet)
                pass

            def _send(self, status: int, payload: dict) -> None:
                body = json.dumps(payload).encode()
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def do_POST(self):
                length = int(self.headers.get("Content-Length") or 0)
                request = json.loads(self.rfile.read(length) or b"{}")
                path = self.path.partition("?")[0]
                if path == "/v1/jobs":
                    job = {"id": uuid.uuid4().hex, "action": request.get("action"),
                           "status": "queued" if host.hold_queue else "running"}
                    if host.next_warnings:
                        job["_warning"] = host.next_warnings.pop(0)
                    if host.stream:
                        job["stream"] = f"/v1/jobs/{job['id']}/stream"
                    host.jobs[job["id"]] = job
                    return self._send(202, job)
                if path.endswith("/cancel"):
                    job = host.jobs[path.split("/")[3]]
                    if job["status"] == "queued":
                        job["status"] = "canceled"
                        return self._send(200, job)
                    return self._send(409, {"error": {"code": "JOB_NOT_CANCELLABLE",
                                                      "message": "running native call"}})
                return self._send(404, {"error": {"code": "ROUTE_NOT_FOUND", "message": path}})

            def do_GET(self):
                path = self.path.partition("?")[0]
                if path.endswith("/stream"):             # headers, then silence (no event, no heartbeat)
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream")
                    self.end_headers()
                    self.wfile.flush()
                    host.release.wait(20)
                    return None
                job = host.jobs.get(path.rsplit("/", 1)[-1])
                if job is None:
                    return self._send(404, {"error": {"code": "JOB_NOT_FOUND", "message": path}})
                if job["status"] in ("running", "queued") and (host.release.is_set() or job["id"] in host.done_ids):
                    job.update(status="succeeded", result=host.result)
                    if "_warning" in job:
                        job["warnings"] = [job["_warning"]]
                    job.pop("progress", None)
                elif job["status"] == "running":
                    job["progress"] = {"label": "reading", "done": 1, "total": 4, "eta_s": 12.4, "rate": 0.5}
                elif job["status"] == "queued":
                    job["progress"] = {"queue_ahead": 1}
                return self._send(200, {key: value for key, value in job.items() if not key.startswith("_")})

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True).start()


@pytest.fixture
def host(tmp_path, monkeypatch):
    for name in ("ETCH_URL", "ETCH_TOKEN", "ETCH_TOKEN_FILE", "ETCH_SERVER_CONFIG", "ETCH_TIMEOUT", "ETCH_HMAC_SECRET",
                 "ETCH_HOST_WORK_ROOT", "ETCH_STANDALONE", "ETCH_SNAPSHOT"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "etch-config.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    value = SlowHost()
    value.token = tmp_path / "token"
    value.token.write_text("t" * 32, encoding="utf-8")
    yield value
    value.release.set()
    value.server.shutdown()
    value.server.server_close()


def _bridge(host: SlowHost) -> ManagedBridge:
    return ManagedBridge(host.url, "t" * 32, 5, None, poll_initial_s=0.01, poll_max_s=0.02, wait_timeout_s=None,
                         push=False)


def _server(host: SlowHost) -> mcp_server.McpServer:
    daily = _bridge(host)
    return mcp_server.McpServer(_bridge(host), lambda: daily)


def _tool(server: mcp_server.McpServer, tool: str, /, **arguments) -> tuple[dict, bool]:
    reply = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                           "params": {"name": tool, "arguments": arguments}})
    result = reply["result"]
    return json.loads(result["content"][0]["text"]), bool(result.get("isError"))


def _cli(host: SlowHost, capsys, *argv) -> tuple[int, dict]:
    capsys.readouterr()
    code = main(["--url", host.url, "--token-file", str(host.token), "--json", *argv])
    out = capsys.readouterr().out
    return code, json.loads(out)


def _until(predicate, limit: float = 5.0) -> None:
    end = time.monotonic() + limit
    while not predicate():
        assert time.monotonic() < end, "timed out"
        time.sleep(0.02)


def test_wait_seconds_is_bounded_and_validated():
    assert etch_async.wait_seconds(None) == 25 and etch_async.wait_seconds(0) == 0
    assert etch_async.wait_seconds(9999) == 600 and etch_async.wait_seconds("2.5") == 2.5
    for bad in (-1, "x", True, [], float("nan")):
        with pytest.raises(ValueError):
            etch_async.wait_seconds(bad)


def test_mcp_call_running_then_done_returns_the_synchronous_reply(host):
    server = _server(host)
    handle, failed = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=0.3)
    assert not failed and handle["status"] == "running" and handle["job_id"] in host.jobs
    assert handle["eta_s"] == 12 and handle["progress"] == {"label": "reading", "done": 1, "total": 4}
    assert handle["next"] == f"etch_job job_id={handle['job_id']} wait_seconds=25"
    again, _ = _tool(server, "etch_job", job_id=handle["job_id"], wait_seconds=0.2)   # wait timeout: the handle again
    assert again["status"] == "running" and again["job_id"] == handle["job_id"]
    host.release.set()
    final, failed = _tool(server, "etch_job", job_id=handle["job_id"], wait_seconds=5)
    sync, sync_failed = _tool(server, "etch_exec_read", name=ACTION, params={})     # fast now: answers directly
    assert not failed and not sync_failed and final["result"]["rows"] == host.result["rows"]
    drop = lambda value: {key: item for key, item in value.items() if key not in ("id", "job_id")}  # noqa: E731
    assert drop(final) == drop(sync)                                                   # same shape as synchronous
    assert _tool(server, "etch_job", job_id=handle["job_id"])[0] == final              # re-read: same reply


def test_mcp_final_reply_keeps_the_inline_cap(host, monkeypatch):
    monkeypatch.setenv("ETCH_REPLY_INLINE_MAX_BYTES", "2048")
    host.result = {"rows": [{"kind": "pad", "name": f"P{index}", "x": index} for index in range(400)]}
    server = _server(host)
    handle, _ = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=0)
    assert handle["status"] == "running"
    host.release.set()
    final, _ = _tool(server, "etch_job", job_id=handle["job_id"], wait_seconds=5)
    assert final.get("result_inline") is False and final["result_file"]["bytes"] > 2048


def test_mcp_cancel_of_a_queued_handle_and_refusals(host):
    host.hold_queue = True
    server = _server(host)
    handle, _ = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=0.2)   # submitted, then queued
    assert handle["job_status"] == "queued" and handle["progress"] == {"queue_ahead": 1}
    reply, failed = _tool(server, "etch_cancel", job_id=handle["job_id"])
    assert not failed and reply["status"] == "canceled"
    final, failed = _tool(server, "etch_job", job_id=handle["job_id"], wait_seconds=5)
    assert failed                                                        # the call ends with the host's cancel
    # running on the host: the host fails the cancel closed, the error passes through
    host.hold_queue = False
    running, _ = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=0.2)
    assert running["job_id"] in host.jobs
    reply, failed = _tool(server, "etch_cancel", job_id=running["job_id"])
    assert failed and reply["error"]["code"] == "JOB_NOT_CANCELLABLE"
    # a handle without a host job (client-side step): refused, nothing to cancel
    gate = threading.Event()
    call, finished = server.pending.run(gate.wait, 0, name="etch_pull")
    assert not finished and call.handle_id == call.id
    reply, failed = _tool(server, "etch_cancel", job_id=call.id)
    assert failed and reply["error"]["code"] == "JOB_NOT_CANCELLABLE"
    gate.set()


def test_mcp_bad_wait_seconds_is_refused_and_quick_tools_never_hand_out_a_handle(host):
    server = _server(host)
    reply, failed = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=-1)
    assert failed and reply["error"]["code"] == "ARGUMENT_INVALID"
    reply, failed = _tool(server, "etch_search", query="selection")
    assert not failed and "job_id" not in reply


def test_mcp_etch_job_waits_on_a_plain_host_job(host):
    server = _server(host)
    job = _bridge(host).submit(ACTION, {})
    now, _ = _tool(server, "etch_job", job_id=job["id"])                    # default 0: as it is now
    assert now["status"] == "running" and now["progress"]["rate"] == 0.5   # the host's own object
    waited, _ = _tool(server, "etch_job", job_id=job["id"], wait_seconds=0.2)
    assert waited["status"] == "running" and waited["eta_s"] == 12
    host.release.set()
    done, _ = _tool(server, "etch_job", job_id=job["id"], wait_seconds=5)
    assert done["status"] == "succeeded" and done["result"] == host.result


def test_cli_wait_seconds_handle_then_job_wait_with_timeout(host, capsys):
    code, handle = _cli(host, capsys, "--wait-seconds", "0.2", "call", ACTION)
    assert code == 0 and handle["status"] == "running" and handle["job_id"] in host.jobs
    assert handle["next"] == f"etch job {handle['job_id']} --wait"
    code, again = _cli(host, capsys, "job", handle["job_id"], "--wait", "--timeout", "0.2")
    assert code == 0 and again["status"] == "running" and again["eta_s"] == 12
    host.release.set()
    code, final = _cli(host, capsys, "job", handle["job_id"], "--wait")
    assert code == 0 and final["status"] == "succeeded" and final["result"] == host.result


def test_cli_wait_seconds_and_wait_timeout_exclude_each_other(host, capsys):
    code = main(["--url", host.url, "--token-file", str(host.token), "--wait-seconds", "1", "--wait-timeout", "1",
                 "call", ACTION])
    assert code == 2 and "exclude each other" in capsys.readouterr().err


def test_parity_mcp_and_cli_handles_and_final_results(host, capsys):
    server = _server(host)
    mcp_handle, _ = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=0.2)
    code, cli_handle = _cli(host, capsys, "--wait-seconds", "0.2", "call", ACTION)
    assert code == 0
    same = ("status", "eta_s", "progress", "job_status")
    assert {key: mcp_handle.get(key) for key in same} == {key: cli_handle.get(key) for key in same}
    assert set(mcp_handle) == set(cli_handle)
    # Either surface follows the other's handle: both name the host job.
    host.release.set()
    code, cli_final = _cli(host, capsys, "job", mcp_handle["job_id"], "--wait")
    mcp_final, _ = _tool(server, "etch_job", job_id=cli_handle["job_id"], wait_seconds=5)
    assert code == 0 and cli_final["result"]["rows"] == mcp_final["result"]["rows"] == host.result["rows"]


def test_concurrent_calls_keep_their_own_host_warnings(host):
    server = _server(host)
    host.next_warnings = ["warning of A", "warning of B"]
    first, _ = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=0)
    _until(lambda: len(host.jobs) == 1)
    second, _ = _tool(server, "etch_exec_read", name=ACTION, params={}, wait_seconds=0)
    _until(lambda: len(host.jobs) == 2)
    job_a, job_b = list(host.jobs)
    host.done_ids.add(job_a)                                  # A finishes while B is still waiting
    reply_a, failed_a = _tool(server, "etch_job", job_id=first["job_id"], wait_seconds=5)
    host.done_ids.add(job_b)
    reply_b, failed_b = _tool(server, "etch_job", job_id=second["job_id"], wait_seconds=5)
    assert not failed_a and not failed_b
    assert reply_a["warnings"] == ["warning of A"] and reply_b["warnings"] == ["warning of B"]


def test_stream_wait_ends_at_its_deadline_not_at_the_read_timeout(host):
    host.stream = True
    job_id = uuid.uuid4().hex
    host.jobs[job_id] = {"id": job_id, "status": "running", "stream": f"/v1/jobs/{job_id}/stream"}
    bridge = ManagedBridge(host.url, "t" * 32, 5, None, poll_initial_s=0.01, poll_max_s=0.02, wait_timeout_s=0.6)
    started = time.monotonic()
    with pytest.raises(JobWaitTimeout):
        bridge.wait_job(job_id)                               # the stream stays silent (no event, no heartbeat)
    assert time.monotonic() - started < 3                     # was up to STREAM_READ_TIMEOUT_S (15 s) late
