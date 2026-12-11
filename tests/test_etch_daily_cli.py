"""Daily-mode etch CLI against a fake host HTTP server (no Altium, no network)."""
from __future__ import annotations

import hashlib
import io
import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit
from unittest.mock import patch

import pytest
from PIL import Image, ImageDraw

from etch_for_altium import etch_daily, library_state
from etch_for_altium.etch_cli import main
from etch_for_altium.managed_bridge import LEGACY_WAIT, ManagedBridge

TOKEN = "t" * 32
WORK = "C:\\Etch\\work"
RISK = {"address": "footprint:R0402", "risk": "pad-designator",
        "before_hash": "sha256:" + "1" * 64, "after_hash": "sha256:" + "2" * 64}


class HostError(Exception):
    def __init__(self, code: str, message: str = "", details: object = None):
        super().__init__(message or code)
        self.code, self.details = code, details


def _sha(payload: bytes) -> str:
    return hashlib.sha256(payload).hexdigest()


class FakeHost:
    """Just enough of ManagedHttpHost: jobs, artifact upload/download, activity, etch status."""

    def __init__(self) -> None:
        self.files: dict[str, bytes] = {}
        self.jobs: dict[str, dict] = {}
        self.calls: list[tuple[str, dict]] = []
        self.normalized: list[tuple[str, dict]] = []
        self.requests: list[tuple[str, str]] = []
        self.cancels: list[str] = []
        self.running_polls = 0
        self.hang = False
        self.plan_result: dict = {"status": "planned", "operations": [], "blockers": [], "cache_hit": True,
                                  "plan_hash": "sha256:" + "a" * 64}
        self.on_converge = None
        self.handlers = {
            "library.state.plan": self._plan,
            "library.converge": self._converge,
            "library.state.apply": lambda params: {"status": "converged", "changed": True, "operation_count": 1},
            "library.refresh": lambda params: {"status": "exported"},
            "render.library": self._render,
            "library.model.normalize": self._normalize,
        }
        host = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):  # silence
                pass

            def _send(self, status: int, payload, *, raw: bytes | None = None, headers: dict | None = None):
                body = raw if raw is not None else json.dumps(payload).encode()
                self.send_response(status)
                self.send_header("Content-Type", "application/octet-stream" if raw is not None else "application/json")
                for key, value in (headers or {}).items():
                    self.send_header(key, value)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def _error(self, status: int, code: str, message: str = "", details=None):
                self._send(status, {"error": {"code": code, "message": message or code, "details": details}})

            def _route(self, method: str):
                parts = urlsplit(self.path)
                query = {key: values[0] for key, values in parse_qs(parts.query).items()}
                host.requests.append((method, self.path))
                if self.headers.get("Authorization") != "Bearer " + TOKEN:
                    return self._error(401, "UNAUTHORIZED")
                length = int(self.headers.get("Content-Length") or 0)
                body = self.rfile.read(length) if length else b""
                return host.dispatch(self, method, parts.path, query, body)

            def do_GET(self):
                self._route("GET")

            def do_POST(self):
                self._route("POST")

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        self.thread = threading.Thread(target=self.server.serve_forever, kwargs={"poll_interval": 0.02}, daemon=True)

    # -- routing ----------------------------------------------------------------
    def dispatch(self, handler, method, path, query, body):
        if path == "/v1/jobs" and method == "POST":
            request = json.loads(body)
            job_id = _sha(f"{len(self.jobs)}{request['action']}".encode())[:32]
            job = {"id": job_id, "action": request["action"], "params": request.get("params") or {},
                   "status": "queued", "polls": 0}
            self.jobs[job_id] = job
            # Model normalization runs inside asset staging; it is listed apart so plan/apply call orders stay readable.
            (self.normalized if request["action"] == "library.model.normalize" else self.calls).append((request["action"], job["params"]))
            return handler._send(202, self._public(job))
        if path.startswith("/v1/jobs/") and path.endswith("/cancel") and method == "POST":
            job = self.jobs[path.split("/")[3]]
            self.cancels.append(job["id"])
            job["status"] = "canceled"
            return handler._send(200, self._public(job))
        if path.startswith("/v1/jobs/") and method == "GET":
            job = self.jobs[path.split("/")[3]]
            if job["status"] in ("queued", "running") and not self.hang:
                job["polls"] += 1
                if job["polls"] > self.running_polls:
                    self._run(job)
                else:
                    job["status"] = "running"
            elif job["status"] == "queued":
                job["status"] = "running"
            return handler._send(200, self._public(job, compact=query.get("compact") == "true"))
        if path == "/v1/artifacts/content" and method == "GET":
            key = query["path"].lower()
            if key not in self.files:
                return handler._error(404, "ARTIFACT_NOT_FOUND", query["path"])
            actual = _sha(self.files[key])
            if actual != query["sha256"].lower():
                return handler._error(409, "ARTIFACT_HASH_MISMATCH", "changed",
                                      {"expected": query["sha256"], "actual": actual})
            return handler._send(200, None, raw=self.files[key], headers={"X-Etch-SHA256": actual})
        if path == "/v1/artifacts/content" and method == "POST":
            key = query["path"].lower()
            if key in self.files:
                if query.get("overwrite") != "true":
                    return handler._error(409, "ARTIFACT_EXISTS")
                expected = query.get("expected_current_sha256")
                if not expected:
                    return handler._error(400, "EXPECTED_CURRENT_HASH_REQUIRED")
                if expected != _sha(self.files[key]):
                    return handler._error(409, "ARTIFACT_STATE_STALE", "", {"expected": expected, "actual": _sha(self.files[key])})
            if _sha(body) != query["sha256"]:
                return handler._error(409, "ARTIFACT_UPLOAD_HASH_MISMATCH")
            self.files[key] = body
            return handler._send(201, {"status": "uploaded", "path": query["path"], "sha256": query["sha256"]})
        if path == "/v1/activity":
            return handler._send(200, {"altium": {"status": "busy", "queue_depth": 0},
                                       "worker": {"phase": "library.apply.stage", "message": "copy", "completed": 1, "total": 2}})
        if path == "/v1/etch/status":
            return handler._send(200, {"documents": [{"path": WORK + "\\lib.PcbLib", "kind": "pcblib", "state": "fresh"}],
                                       "libraries": [], "focused": None, "receipt_root": "C:\\r"})
        return handler._error(404, "ROUTE_NOT_FOUND", path)

    @staticmethod
    def _public(job: dict, compact: bool = False) -> dict:
        keys = ("id", "action", "status", "result", "error") if compact else ("id", "action", "params", "status", "result", "error")
        return {key: job.get(key) for key in keys}

    def _run(self, job: dict) -> None:
        try:
            job["result"] = self.handlers[job["action"]](job["params"])
            job["status"] = "succeeded"
        except HostError as exc:
            job["status"] = "failed"
            job["error"] = {"code": exc.code, "message": str(exc), "details": exc.details}

    # -- actions ----------------------------------------------------------------
    def _read_desired(self, params: dict) -> None:
        raw = self.files.get(params["desired_bundle_path"].lower())
        if raw is None:
            return  # host-only path in a unit test
        document = json.loads(raw)
        if document.get("content_hash") != library_state.content_hash(document):
            raise HostError("LIBRARY_BUNDLE_HASH_STALE", params["desired_bundle_path"])

    def _plan(self, params: dict) -> dict:
        self._read_desired(params)
        return self.plan_result

    def _converge(self, params: dict) -> dict:
        self._read_desired(params)
        required = [node for row in self.plan_result.get("operations", []) for node in row.get("required_approvals", [])]
        hard = any(row.get("action") == "conflict" or (row.get("action") == "blocked" and not row.get("required_approvals"))
                   for row in self.plan_result.get("operations", []))
        approve_all = params.get("approve_electrical_risks") and not hard
        if not approve_all and (hard or any(node not in (params.get("approvals") or []) for node in required)):
            raise HostError("LIBRARY_PLAN_BLOCKED", "Plan contains conflicts or protected deletions.")
        if self.on_converge:
            self.on_converge(params)
        key = params["path"].lower()
        if key in self.files:
            self.files[key] = self.files[key] + b"|converged"
        native = _sha(self.files.get(key, b"host-only"))
        return {"status": "converged", "changed": True, "operation_count": 2, "native_sha256": native,
                "backup": params["path"] + ".bak", "journal_path": "C:\\j\\t.json",
                "auto_approved": len(required) if params.get("approve_electrical_risks") else 0, "plan": self.plan_result}

    def _normalize(self, params):
        return _fake_normalize(self, params)

    def _render(self, params: dict) -> dict:
        captures = []
        for index, name in enumerate(params.get("components") or ["A", "B"]):
            image = Image.new("RGB", (64, 64), "white")
            if index % 2 == 0:  # first capture has content, second is blank
                ImageDraw.Draw(image).rectangle((20, 20, 44, 44), fill="black")
            buffer = io.BytesIO()
            image.save(buffer, format="PNG")
            native = params["output_directory"] + f"\\{name}.2d.png"
            self.files[native.lower()] = buffer.getvalue()
            captures.append({"name": name, "part": 0, "view": "2d", "layer": None, "path": native,
                             "sha256": _sha(buffer.getvalue())})
        return {"status": "succeeded", "kind": "PcbLib", "path": params["path"], "source_sha256": "0" * 64,
                "capture_count": len(captures), "captures": captures}


def _fake_normalize(host, params, rewrite=None):
    """library.model.normalize on the fake host: Altium's copy is ``rewrite(bytes)`` (default: the file itself)."""
    from etch_for_altium import library_state
    raw = host.files[params["path"].lower()]
    data = rewrite(raw) if rewrite else raw
    semantic = library_state.semantic_step_hash(data)
    target = params["output_directory"] + "\\" + semantic + ".step"
    host.files[target.lower()] = data
    return {"schema": "org.etch.model-normalize", "semantic_sha256": semantic, "normalized_path": target,
            "normalized_sha256": _sha(data), "source_semantic_sha256": library_state.semantic_step_hash(raw),
            "changed": data != raw, "rounds": 2 if data != raw else 1, "cache_hit": False}


@pytest.fixture
def host():
    value = FakeHost()
    value.thread.start()
    yield value
    value.server.shutdown()
    value.server.server_close()


@pytest.fixture
def env(tmp_path, monkeypatch):
    for name in ("ETCH_URL", "ETCH_TOKEN", "ETCH_TOKEN_FILE",
                 "ETCH_SERVER_CONFIG", "ETCH_TIMEOUT", "ETCH_URL", "ETCH_TOKEN_FILE",
                 "ETCH_HOST_WORK_ROOT"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "etch-config.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.delenv("ETCH_STANDALONE", raising=False)
    site = tmp_path / "etch-site.json"
    site.write_text(json.dumps({"release_paths": ["hardware/altium"], "work_paths": ["hardware/altium/work"]}))
    monkeypatch.setenv("ETCH_SITE_FILE", str(site))
    token = tmp_path / "token"
    token.write_text(TOKEN, encoding="utf-8")
    return {"token": token, "tmp": tmp_path}


def run(host, env, *argv):
    return main(["--url", host.url, "--token-file", str(env["token"]), *argv])


def risky_plan(*extra_ops):
    return {"status": "blocked", "cache_hit": True, "plan_hash": "sha256:" + "b" * 64,
            "operations": [
                {"address": "footprint:C0201", "name": "C0201", "action": "create", "before_hash": None,
                 "required_approvals": [], "risks": []},
                {"address": RISK["address"], "name": "R0402", "action": "blocked", "before_hash": RISK["before_hash"],
                 "reason": "electrical-risk approval required: pad-designator", "risks": ["pad-designator"],
                 "required_approvals": [dict(RISK)]},
                {"address": "footprint:X", "name": "X", "action": "no-op", "required_approvals": [], "risks": []},
                *extra_ops,
            ], "blockers": []}


def actions(host):
    return [action for action, _ in host.calls]


# --------------------------------------------------------------------------- apply

def test_default_apply_is_one_converge_that_approves_its_own_risks(host, env, capsys):
    host.plan_result = risky_plan()
    code = run(host, env, "apply", WORK + "\\lib.PcbLib", WORK + "\\lib.pcblib.json")
    out, err = capsys.readouterr()
    assert code == 0, err
    assert actions(host) == ["library.converge"]
    converge = host.calls[0][1]
    assert converge["approve_electrical_risks"] is True and "approvals" not in converge
    assert "plan_path" not in converge and "approval_path" not in converge
    assert "ELECTRICAL RISK" in err and "pad-designator" in err and "+ create" in err
    value = json.loads(out)
    assert value["status"] == "converged" and value["changed"] and value["auto_approved"] == 1
    assert value["backup"].endswith(".bak") and value["journal_path"] and value["operation_count"] == 2


def test_require_risk_approval_and_release_block_without_converging(host, env, capsys):
    host.plan_result = risky_plan()
    for flag in ("--require-risk-approval", "--release"):
        host.calls.clear()
        code = run(host, env, "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json", flag)
        out, err = capsys.readouterr()
        assert code == 3
        assert actions(host) == ["library.state.plan"]
        assert json.loads(out)["status"] == "blocked" and "BLOCKING" in err


def test_hard_blockers_stop_before_converge_and_dry_run_only_plans(host, env, capsys):
    host.plan_result = risky_plan({"address": "footprint:Y", "action": "conflict", "reason": "both changed",
                                  "required_approvals": []})
    assert run(host, env, "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json") == 3
    assert "both changed" in capsys.readouterr().err
    host.plan_result = risky_plan()
    host.calls.clear()
    assert run(host, env, "apply", WORK + "\\lib.PcbLib", "--desired", WORK + "\\d.json", "--dry-run") == 0
    assert actions(host) == ["library.state.plan"]
    assert json.loads(capsys.readouterr().out)["status"] == "planned"


def test_plan_flag_keeps_the_audited_apply_chain(host, env, capsys):
    code = run(host, env, "release", "apply", WORK + "\\lib.PcbLib", "--desired", WORK + "\\d.json", "--plan", WORK + "\\p.json",
               "--approval", WORK + "\\a.json", "--attribution-ledger", WORK + "\\l.json")
    assert code == 0, capsys.readouterr().err
    assert actions(host) == ["library.state.apply"]
    params = host.calls[0][1]
    assert params["plan_path"] == WORK + "\\p.json" and params["approval_path"] == WORK + "\\a.json"
    assert params["attribution_ledger_path"] == WORK + "\\l.json" and "approvals" not in params
    capsys.readouterr()
    # Without --plan-id the audited chain still needs the approval and the ledger: refused before any host call.
    assert run(host, env, "release", "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json", "--plan", WORK + "\\p.json") != 0
    assert "ARGUMENT_INVALID" in capsys.readouterr().err and actions(host) == ["library.state.apply"]
    with pytest.raises(SystemExit):     # the daily apply has no release mode any more
        run(host, env, "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json", "--plan", WORK + "\\p.json")


def _repo(env):
    root = env["tmp"] / "repo"
    (root / ".git").mkdir(parents=True)
    library = root / "hardware" / "altium" / "work" / "lib.PcbLib"
    library.parent.mkdir(parents=True)
    library.write_bytes(b"native-pcblib-v1")
    model = root / "hardware" / "altium" / "library-ir" / "assets" / "pcblib" / "m.step"
    model.parent.mkdir(parents=True)
    model.write_bytes(b"ISO-10303-21;")
    desired = root / "hardware" / "altium" / "library-ir" / "desired" / "lib.pcblib.json"
    desired.parent.mkdir(parents=True)
    bundle = {"schema": library_state.BUNDLE_SCHEMA, "version": library_state.VERSION, "library_kind": "PcbLib",
              "resources": [], "assets": [{"kind": "step", "path": "m.step", "sha256": "c" * 64}],
              "content_hash": "sha256:" + "0" * 64}
    desired.write_text(json.dumps(bundle), encoding="utf-8")
    return root, library, desired


def test_local_paths_stage_restamp_converge_and_write_back(host, env, capsys):
    root, library, desired = _repo(env)
    host.plan_result = risky_plan()
    code = run(host, env, "apply", str(library), str(desired))
    out, err = capsys.readouterr()
    assert code == 0, err
    host_library = WORK + "\\hardware\\altium\\work\\lib.PcbLib"
    host_desired = WORK + "\\hardware\\altium\\library-ir\\desired\\lib.pcblib.json"
    assert actions(host) == ["library.converge"]
    converge = host.calls[0][1]
    assert converge["path"] == host_library and converge["desired_bundle_path"] == host_desired
    assert converge["asset_directory"] == WORK + "\\hardware\\altium\\work\\lib.assets"
    assert host.files[(WORK + "\\hardware\\altium\\work\\lib.assets\\m.step").lower()] == b"ISO-10303-21;"
    staged = json.loads(host.files[host_desired.lower()])
    assert staged["content_hash"] == library_state.content_hash(staged)
    assert json.loads(desired.read_text())["content_hash"] == "sha256:" + "0" * 64  # local file untouched
    assert "restamped" in err
    assert library.read_bytes() == b"native-pcblib-v1|converged"
    value = json.loads(out)
    assert value["restamped"] is True and value["written_back"]["path"] == str(library)

    # Second run: local now equals the host copy, nothing is re-uploaded and the slot is trusted.
    uploads_before = sum(1 for method, path in host.requests if method == "POST" and "artifacts" in path)
    host.calls.clear()
    assert run(host, env, "apply", str(library), str(desired)) == 0
    capsys.readouterr()
    uploads = [path for method, path in host.requests if method == "POST" and "artifacts" in path][uploads_before:]
    assert not any("lib.PcbLib" in path or "m.step" in path for path in uploads)


def test_no_restamp_or_release_sends_the_stale_bundle_and_fails_closed(host, env, capsys):
    _, library, desired = _repo(env)
    code = run(host, env, "apply", str(library), str(desired), "--no-restamp")
    assert code == 2
    err = capsys.readouterr().err
    assert "LIBRARY_BUNDLE_HASH_STALE" in err and "restamps" in err


def test_host_side_edits_are_never_clobbered_silently(host, env, capsys):
    _, library, desired = _repo(env)
    host.plan_result = risky_plan()
    host.files[(WORK + "\\hardware\\altium\\work\\lib.PcbLib").lower()] = b"edited-on-the-host"
    assert run(host, env, "apply", str(library), str(desired)) == 2
    assert "--overwrite-host" in capsys.readouterr().err
    assert host.calls == []
    assert run(host, env, "apply", str(library), str(desired), "--overwrite-host") == 0
    capsys.readouterr()
    assert library.read_bytes() == b"native-pcblib-v1|converged"


def test_lfs_pointer_files_are_never_staged(host, env, capsys):
    _, library, desired = _repo(env)
    library.write_bytes(b"version https://git-lfs.github.com/spec/v1\noid sha256:" + b"a" * 64 + b"\nsize 1\n")
    assert run(host, env, "apply", str(library), str(desired)) == 2
    assert "git lfs pull" in capsys.readouterr().err
    assert host.calls == [] and not any(method == "POST" for method, _ in host.requests)


def test_write_back_refuses_when_the_local_library_changed_meanwhile(host, env, capsys):
    _, library, desired = _repo(env)
    host.plan_result = risky_plan()
    host.on_converge = lambda params: library.write_bytes(b"edited-locally-during-apply")
    assert run(host, env, "apply", str(library), str(desired)) == 2
    err = capsys.readouterr().err
    assert "changed locally while the host applied" in err
    assert library.read_bytes() == b"edited-locally-during-apply"


def test_settings_come_from_the_etch_config_file(host, env, capsys, monkeypatch):
    _, library, desired = _repo(env)
    Path(env["tmp"] / "etch-config.json").write_text(json.dumps({
        "url": host.url, "token_file": str(env["token"]), "host_work_root": "C:\\Etch\\mac"}))
    assert main(["apply", str(library), str(desired), "--dry-run"]) == 0
    capsys.readouterr()
    assert host.calls[0][1]["path"] == "C:\\Etch\\mac\\hardware\\altium\\work\\lib.PcbLib"


# --------------------------------------------------------------------------- waiting

def test_etch_polls_compactly_and_announces_the_job(host, env, capsys):
    host.running_polls = 3
    assert run(host, env, "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json", "--dry-run") == 0
    err = capsys.readouterr().err
    job_polls = [path for method, path in host.requests if method == "GET" and path.startswith("/v1/jobs/")]
    assert len(job_polls) == 4 and all("compact=true" in path for path in job_polls)
    assert job_polls[0].endswith("?compact=true") and all("wait_ms=" in path for path in job_polls[1:])  # long polls
    assert "etch: job " in err and "library.state.plan" in err


def test_wait_timeout_exits_124_with_resume_hint_and_leaves_the_job_running(host, env, capsys):
    host.hang = True
    code = run(host, env, "--wait-timeout", "0.3", "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json")
    err = capsys.readouterr().err
    assert code == 124
    job_id = next(iter(host.jobs))
    assert f"etch job {job_id} --wait" in err and "JOB_WAIT_TIMEOUT" in err
    assert host.cancels == []


def test_detach_returns_the_final_job_id_without_waiting(host, env, capsys):
    host.plan_result = risky_plan()
    code = run(host, env, "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json", "--detach")
    out = json.loads(capsys.readouterr().out)
    assert code == 0 and out["status"] == "accepted" and out["detached"] is True
    assert actions(host) == ["library.state.plan", "library.converge"]
    converge_id = [job for job in host.jobs.values() if job["action"] == "library.converge"][0]["id"]
    assert out["job_id"] == converge_id and host.jobs[converge_id]["status"] == "queued"


def test_detach_refuses_a_staged_library(host, env, capsys):
    _, library, desired = _repo(env)
    assert run(host, env, "--detach", "apply", str(library), str(desired)) == 2
    assert "cannot write a staged library back" in capsys.readouterr().err


def test_ctrl_c_posts_cancel_and_exits_130(host, env, capsys):
    host.hang = True
    with patch("etch_for_altium.managed_bridge.time.sleep", side_effect=KeyboardInterrupt):
        code = run(host, env, "apply", WORK + "\\lib.PcbLib", WORK + "\\d.json")
    assert code == 130
    assert host.cancels == [next(iter(host.jobs))]
    assert "interrupted" in capsys.readouterr().err


def test_connection_errors_get_a_one_line_hint(env, capsys):
    code = main(["--url", "http://127.0.0.1:9", "--token-file", str(env["token"]), "status"])
    err = capsys.readouterr().err
    assert code == 2 and "CONNECTION_ERROR" in err and "etch setup --allow-remote" in err
    assert "ssh" not in err.lower()                      # no developer ssh target configured: no tunnel advice


def test_bad_token_gets_an_auth_hint(host, env, capsys):
    env["token"].write_text("x" * 32)
    assert run(host, env, "status") == 2
    assert "token" in capsys.readouterr().err.splitlines()[-1]


def test_job_verb_follows_and_cancels(host, env, capsys):
    assert run(host, env, "--detach", "pull", WORK + "\\lib.PcbLib", "--bundle", WORK + "\\b.json") == 0
    job_id = json.loads(capsys.readouterr().out)["job_id"]
    assert run(host, env, "job", job_id, "--wait") == 0
    assert json.loads(capsys.readouterr().out)["status"] == "succeeded"
    host.hang = True
    assert run(host, env, "--detach", "pull", WORK + "\\lib.PcbLib", "--bundle", WORK + "\\b.json") == 0
    second = json.loads(capsys.readouterr().out)["job_id"]
    assert run(host, env, "job", second, "--cancel") == 0
    assert host.cancels == [second]


def test_legacy_bridge_keeps_its_wait_contract():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    assert bridge.wait_timeout_s == LEGACY_WAIT and bridge._wait_deadline_s() == 240.0
    assert not bridge.compact_poll and not bridge.detach and not bridge.cancel_on_interrupt
    assert ManagedBridge("u", "x" * 32, 5.0, None, None)._wait_deadline_s() is None


# --------------------------------------------------------------------------- status + render

def test_status_without_input_reads_the_live_registry(host, env, capsys):
    assert run(host, env, "status") == 0
    value = json.loads(capsys.readouterr().out)
    assert value["documents"][0]["state"] == "fresh"
    assert ("GET", "/v1/etch/status") in host.requests
    with pytest.raises(SystemExit):
        run(host, env, "status", "--bogus")


def test_render_findings_are_warnings_unless_strict(host, env, capsys, tmp_path):
    _, library, _ = _repo(env)
    output = tmp_path / "renders"
    code = run(host, env, "render", str(library), str(output), "--only", "A", "--only", "B")
    out, err = capsys.readouterr()
    assert code == 0, err
    render = host.calls[-1][1]
    assert render["components"] == ["A", "B"] and render["path"] == WORK + "\\hardware\\altium\\work\\lib.PcbLib"
    assert render["output_directory"] == WORK + "\\hardware\\altium\\work\\.etch-render\\lib"
    value = json.loads(out)
    assert value["downloaded_count"] == 2 and (output / "A.2d.png").is_file()
    assert value["quality"]["passed"] is False and value["quality"]["strict"] is False
    assert "blank-capture" in err and "warnings" in err
    assert json.loads((output / "manifest.json").read_text())["quality"]["error_count"] == 1

    assert run(host, env, "render", str(library), str(output), "--only", "A", "--only", "B", "--strict") == 3
    assert "render QA failed" in capsys.readouterr().err


def test_schlib_render_requires_only(host, env, capsys):
    assert run(host, env, "render", WORK + "\\lib.SchLib", WORK + "\\out") == 2
    assert "--only" in capsys.readouterr().err
    assert run(host, env, "render", WORK + "\\lib.SchLib", WORK + "\\out", "--only", "U1") == 0
    assert host.calls[-1][1]["symbols"] == [{"name": "U1"}]


def test_settings_pick_up_signing_secret_and_ca_from_config_dir(tmp_path):
    (tmp_path / "config.json").write_text('{"url": "https://host:8766"}')
    (tmp_path / "hmac-secret").write_text("s")
    (tmp_path / "host-ca.pem").write_text("pem")
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "config.json")})
    assert settings.url == "https://host:8766"
    assert settings.hmac_secret_file == str(tmp_path / "hmac-secret")
    assert settings.ca_file == str(tmp_path / "host-ca.pem")


def test_canonical_libraries_are_release_only_but_work_copies_are_daily(tmp_path):
    (tmp_path / ".git").mkdir()
    canonical = tmp_path / "hardware" / "altium" / "example.PcbLib"
    work = tmp_path / "hardware" / "altium" / "work" / "example.PcbLib"
    elsewhere = tmp_path / "scratch" / "example.PcbLib"
    site = tmp_path / "etch-site.json"
    site.write_text(json.dumps({"release_paths": ["hardware/altium"], "work_paths": ["hardware/altium/work"]}))
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "missing.json"), "ETCH_SITE_FILE": str(site)})
    assert etch_daily.is_release_path(settings, canonical)
    assert not etch_daily.is_release_path(settings, work)
    assert not etch_daily.is_release_path(settings, elsewhere)
    # the config file wins over the site file; standalone (no config, no site file) protects nothing
    (tmp_path / "config.json").write_text(json.dumps({"release_paths": ["scratch"]}))
    configured = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "config.json"), "ETCH_SITE_FILE": str(site)})
    assert etch_daily.is_release_path(configured, elsewhere) and not etch_daily.is_release_path(configured, canonical)
    bare = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "missing.json"), "ETCH_STANDALONE": "1"})
    assert bare.release_paths == () and not etch_daily.is_release_path(bare, canonical)


def test_help_lists_the_daily_verbs_and_help_all_the_rest(capsys):
    import pytest
    from etch_for_altium.etch_cli import CORE_COMMANDS
    with pytest.raises(SystemExit):
        main(["--help"])
    daily = capsys.readouterr().out
    assert "upgrade-gate-run" not in daily and all(command in daily for command in CORE_COMMANDS)
    with pytest.raises(SystemExit):
        main(["--help-all"])
    every = capsys.readouterr().out
    assert "convergence" in every and "upgrade-gate-run" not in every and "ops" not in every.split()   # private lab verbs


def test_a_short_form_desired_is_sent_in_the_full_form_with_its_model_path(host, env, capsys):
    from etch_for_altium import library_form

    root, library, _ = _repo(env)
    fixture = Path(__file__).resolve().parents[1] / "fixtures" / "library-form" / "relay.observed.json"
    full = json.loads(fixture.read_text(encoding="utf-8"))
    short = library_form.compact(full)
    pulled_assets = library.parent / "lib.observed.assets"           # where etch pull puts the models
    pulled_assets.mkdir()
    (pulled_assets / short["assets"][0]["path"]).write_bytes(b"ISO-10303-21;")
    desired = root / "edits" / "lib.desired.json"
    desired.parent.mkdir()
    library_state.write_text(desired, short)
    host.plan_result = risky_plan()
    # --no-restamp: the short file's content_hash must already be the full form's.
    assert run(host, env, "apply", str(library), str(desired), "--no-restamp") == 0, capsys.readouterr().err
    err = capsys.readouterr().err
    assert "restamped" not in err
    host_desired = WORK + "\\edits\\lib.desired.json"
    staged = json.loads(host.files[host_desired.lower()])
    assert staged["content_hash"] == full["content_hash"] == library_state.content_hash(staged)
    body = next(p for p in staged["resources"][0]["spec"]["primitives"] if p["kind"] == "component-body")
    assert body["model_path"] == WORK + "\\hardware\\altium\\work\\lib.assets\\" + short["assets"][0]["path"]
    pad = next(p for p in staged["resources"][0]["spec"]["primitives"] if p["kind"] == "pad")
    assert pad["top_shape"] == pad["mid_shape"] == pad["bottom_shape"] == pad["shape"] and "x_size_internal" in pad
    assert json.loads(desired.read_text(encoding="utf-8")) == short                # the user's file is untouched


def test_plan_display_shows_changes_in_the_readable_spelling():
    operation = {"action": "update", "address": "pcblib.footprint.r0603",
                 "property_changes": [{"path": "$/primitives/0/x_size_internal", "before": 314961, "after": 393701},
                                      {"path": "$/at_nm/0", "before": 64260999, "after": 64261000},
                                      {"path": "$/rotation_udeg", "before": 90000000, "after": 0}]}
    assert etch_daily.readable_changes(operation) == [
        'at/0: "64.260999mm" -> "64.261mm"', 'rotation: "90deg" -> "0deg"',
        'primitives/0/x_size: "0.8mm" -> "1mm"']
    symbol = {"action": "update", "address": "schlib.symbol.r",
              "property_changes": [{"path": "$/primitives/2/length_internal", "before": 2000000, "after": 3000000}]}
    assert etch_daily.readable_changes(symbol) == ['primitives/2/length: "200mil" -> "300mil"']


PLAN_DISPLAY = Path(__file__).parent / "fixtures" / "plan-display" / "pad-shape-edit.json"


def test_plan_display_pairs_primitives_so_a_one_pad_edit_is_one_line(tmp_path):
    """A real host plan: one pad edit re-sorts the canonical primitive list into 20 positional rows."""
    fixture = json.loads(PLAN_DISPLAY.read_text(encoding="utf-8"))
    operation, desired = fixture["operation"], fixture["desired"]
    assert len(operation["property_changes"]) == 20
    spec = desired["resources"][0]["spec"]
    assert etch_daily.readable_changes(operation, spec) == ['pad 1: shape: "rectangular" -> "rounded"']
    # Without the desired file the re-sorted rows are counted, and the edit is still listed.
    assert etch_daily.readable_changes(operation) == [
        'pad 1: shape: "rectangular" -> "rounded"', "7 primitive(s) reordered (sorted position only)"]
    # The CLI reads the desired file it planned (any accepted form) for the display.
    path = tmp_path / "conn.desired.json"
    path.write_text(json.dumps(desired), encoding="utf-8")
    summary = etch_daily.summarize_plan({"operations": [operation]})
    lines = etch_daily.format_plan(summary, specs=etch_daily.desired_specs(str(path)))
    assert lines[1:] == ["  ~ update       pcblib.footprint.relay_hfd4_smt",
                         '      pad 1: shape: "rectangular" -> "rounded"']
    assert etch_daily.desired_specs(str(tmp_path / "missing.json")) == {}


def test_plan_display_pairs_added_removed_and_symbol_pins():
    from etch_for_altium import library_form

    def pin(designator, length="200mil", y="0mil"):
        return {"kind": "pin", "designator": designator, "name": designator, "at": ["0mil", y], "length": length}

    def full(spec):
        return {"primitives": [library_form.expand_primitive(dict(p), "SchLib") for p in spec["primitives"]]}

    def rows(before, after):
        operation = {"action": "update", "address": "schlib.symbol.r",
                     "property_changes": library_state.property_changes(full(before), full(after))}
        return etch_daily.readable_changes(operation, after)

    three = {"primitives": [pin("1"), pin("2", y="-100mil"), pin("3", y="-200mil")]}
    assert rows(three, {"primitives": [pin("1", length="300mil"), pin("2", y="-100mil")]}) == [
        'pin 1: length: "200mil" -> "300mil"', "pin 3: removed"]
    assert rows(three, {"primitives": three["primitives"] + [pin("4", y="-300mil")]}) == ["pin 4: added"]
    assert rows(three, {"primitives": [pin("1"), pin("2", y="-100mil"), pin("3", y="-300mil")]}) == [
        'pin 3: at: ["0mil", "-200mil"] -> ["0mil", "-300mil"]']


def test_field_row_accepts_a_whole_document_change_path():
    # A converge result whose change path is "$" crashed the CLI after a successful apply (IndexError).
    row = etch_daily._field_row(etch_daily._change_parts("$"), None, {"implementations": []}, True)
    assert row.startswith("(whole): ")


def test_background_schlib_pull_publishes_the_library_hashes_record(host, env, capsys):
    # SHEET-FLOW2: the library.refresh job writes the same record as a foreground local SchLib pull, beside the
    # host library (published\library-hashes.json, keyed by the host library path); sheets binds to it.
    library = WORK + "\\Bench1.SchLib"
    assert run(host, env, "pull", library, "--bundle", WORK + "\\b.json", "--background") == 0
    params = [params for action, params in host.calls if action == "library.refresh"][-1]
    assert params["publication_registry_path"] == WORK + "\\published\\library-hashes.json"
    assert params["publication_library_key"] == library
    assert json.loads(capsys.readouterr().out)["library_hashes"] == WORK + "\\published\\library-hashes.json"


def test_background_pcblib_pull_publishes_nothing(host, env, capsys):
    assert run(host, env, "pull", WORK + "\\lib.PcbLib", "--bundle", WORK + "\\b.json", "--background") == 0
    params = [params for action, params in host.calls if action == "library.refresh"][-1]
    assert "publication_registry_path" not in params
