#!/usr/bin/env python3
from __future__ import annotations

"""Generate the portable action manifest, OpenAPI contract, and Python client."""

import argparse
import json
import re
from pathlib import Path

try:
    from action_params import params_manifest
except ImportError:  # loaded by path from the tests
    import sys
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from action_params import params_manifest


PATTERN = re.compile(
    r'new\("(?P<action>[^"]+)",\s*"(?P<family>[^"]+)",\s*'
    r'"(?P<maturity>[^"]+)",\s*(?P<mutating>true|false),\s*"(?P<description>[^"]*)"\),')


CAPABILITIES = Path(__file__).resolve().parents[1] / "src/etch_for_altium/etch_mcp_capabilities.py"


def capabilities() -> dict[str, dict[str, object]]:
    """The hand-kept per-action capability declarations (effect, param roles, restricted step)."""
    import importlib.util
    spec = importlib.util.spec_from_file_location("etch_mcp_capabilities", CAPABILITIES)
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.ACTIONS


def actions(source: Path) -> list[dict[str, object]]:
    declared = capabilities()
    result: list[dict[str, object]] = []
    for match in PATTERN.finditer(source.read_text(encoding="utf-8")):
        row = match.groupdict()
        row = {**row, "mutating": row["mutating"] == "true"}
        cap = declared.get(str(row["action"]))
        if cap is None:      # fail closed: an action without a capability declaration never reaches the catalogue
            raise ValueError(f"{row['action']} has no capability declaration in {CAPABILITIES.name}: add it to "
                             "ACTIONS there (an effect from EFFECTS and one role from ROLES per param), then re-run "
                             "scripts/generate_api_surface.py")
        result.append({**row, **cap})
    if not result:
        raise ValueError(f"no managed actions found in {source}")
    return sorted(result, key=lambda row: str(row["action"]))


def manifest(rows: list[dict[str, object]]) -> str:
    return json.dumps({"schema": "org.etch.altium.actions", "version": "1.0.0",
                       "actions": rows}, indent=2, sort_keys=True) + "\n"


def openapi(rows: list[dict[str, object]]) -> str:
    names = [row["action"] for row in rows]
    document = {
        "openapi": "3.1.0",
        "info": {"title": "Altium Automation API", "version": "1.0.0"},
        "paths": {
            "/v1/health": {"get": {"operationId": "health", "responses": {"200": {"description": "Health"}}}},
            "/v1/activity": {"get": {"operationId": "activity", "responses": {"200": {"description": "Native activity"}}}},
            "/v1/capabilities": {"get": {"operationId": "capabilities", "responses": {"200": {"description": "Capabilities"}}}},
            "/v1/jobs": {"post": {"operationId": "submitJob", "requestBody": {"required": True,
                "content": {"application/json": {"schema": {"$ref": "#/components/schemas/JobRequest"}}}},
                "responses": {"202": {"description": "Queued job"}}}},
            "/v1/jobs/{job_id}": {"get": {"operationId": "getJob", "parameters": [{"name": "job_id", "in": "path", "required": True, "schema": {"type": "string"}}],
                "responses": {"200": {"description": "Job state", "content": {"application/json": {"schema": {"$ref": "#/components/schemas/Job"}}}}}}},
        },
        "components": {"schemas": {"JobRequest": {"type": "object", "additionalProperties": False,
            "required": ["action", "params"], "properties": {"action": {"type": "string", "enum": names},
            "params": {"type": "object", "additionalProperties": True}}},
            "Job": {"type": "object", "additionalProperties": True, "required": ["id", "action", "status"], "properties": {
                "id": {"type": "string"}, "action": {"type": "string"},
                "status": {"type": "string", "enum": ["queued", "running", "succeeded", "failed", "canceled", "interrupted"]},
                "progress": {"$ref": "#/components/schemas/JobProgress"}}},
            "JobProgress": {"type": ["object", "null"], "additionalProperties": False,
                "description": "Present while the job is queued or running; null once it has finished. Updated at most ~4 times per second.",
                "required": ["label", "done", "total", "rate", "eta_s", "elapsed_s", "stalled", "queue_ahead"],
                "properties": {
                    "label": {"type": "string", "description": "What the job is doing now; 'queued (n ahead)' while queued"},
                    "done": {"type": ["number", "null"], "description": "Items done; null for a step without a count"},
                    "total": {"type": ["number", "null"], "description": "Items in the step; null when unknown"},
                    "rate": {"type": ["number", "null"], "description": "Smoothed items per second"},
                    "eta_s": {"type": ["number", "null"], "description": "Seconds left; null until >= 3 samples over >= 2 s, with an unknown total, or while stalled"},
                    "elapsed_s": {"type": "number", "description": "Seconds since the job started"},
                    "stalled": {"type": "boolean", "description": "The count has not moved for much longer than the rate predicts"},
                    "queue_ahead": {"type": ["integer", "null"], "description": "Queued jobs that run before this one"}}}}},
    }
    return json.dumps(document, indent=2, sort_keys=True) + "\n"


def client(rows: list[dict[str, object]]) -> str:
    methods = []
    for row in rows:
        name = str(row["action"])
        method = re.sub(r"[^a-zA-Z0-9_]", "_", name)
        methods.append(
            f'    def {method}(self, params: Mapping[str, Any] | None = None, *, timeout_s: float = 300.0) -> dict[str, Any]:\n'
            f'        """{str(row["description"]).replace(chr(34), chr(39))}"""\n'
            f'        return self.call("{name}", params, timeout_s=timeout_s)\n')
    return '''# Generated by scripts/generate_api_surface.py; do not edit.
from __future__ import annotations

import json
import time
import urllib.request
import uuid
from typing import Any, Mapping


class EtchError(RuntimeError):
    def __init__(self, job: Mapping[str, Any]):
        self.job = dict(job)
        error = self.job.get("error") or {}
        super().__init__(f"{error.get('code', 'JOB_FAILED')}: {error.get('message', '')}")


class EtchClient:
    def __init__(self, base_url: str, token: str):
        self.base_url = base_url.rstrip("/")
        self.token = token

    def _request(self, method: str, path: str, body: Mapping[str, Any] | None = None,
                 idempotency_key: str | None = None) -> dict[str, Any]:
        headers = {"Authorization": f"Bearer {self.token}"}
        data = None
        if body is not None:
            headers["Content-Type"] = "application/json"
            data = json.dumps(body, separators=(",", ":")).encode("utf-8")
        if idempotency_key:
            headers["Idempotency-Key"] = idempotency_key
        request = urllib.request.Request(self.base_url + path, data=data, headers=headers, method=method)
        # managed_bridge.open_request: server identity proof before the token, no proxy for loopback.
        from .managed_bridge import open_request
        with open_request(request, timeout=300.0) as response:
            return json.loads(response.read())

    def call(self, action: str, params: Mapping[str, Any] | None = None, *,
             timeout_s: float = 300.0) -> dict[str, Any]:
        job = self._request("POST", "/v1/jobs", {"action": action, "params": dict(params or {})},
                            "client-" + uuid.uuid4().hex)
        deadline = time.monotonic() + timeout_s
        while job.get("status") not in {"succeeded", "failed", "canceled"}:
            if time.monotonic() >= deadline:
                raise TimeoutError(f"job {job.get('id')} did not complete")
            time.sleep(0.025)
            job = self._request("GET", f"/v1/jobs/{job['id']}")
        if job.get("status") != "succeeded":
            raise EtchError(job)
        return job

''' + "\n".join(methods) + '''
'''


def main() -> None:
    root = Path(__file__).resolve().parents[1]
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    rows = actions(root / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs")
    outputs = {
        root / "generated/actions.json": manifest(rows),
        root / "generated/openapi.json": openapi(rows),
        root / "src/etch_for_altium/generated_client.py": client(rows),
        root / "generated/action-params.json": params_manifest(
            root / "native/managed-plugin/src/Etch.Plugin", rows),
    }
    for path, content in outputs.items():
        if args.check:
            if not path.exists() or path.read_text(encoding="utf-8") != content:
                raise SystemExit(f"generated API artifact is stale: {path}")
        else:
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content, encoding="utf-8")


if __name__ == "__main__":
    main()
