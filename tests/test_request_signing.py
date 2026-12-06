"""HMAC on every authenticated state-changing request and on the raw artifact/snapshot reads.

The client (managed_bridge.py) signs; the host's checker (RequestSignatureCore via the ProviderDataCli
`request-signature-check` command) verifies. Fake secret only.
"""
import hashlib
import json
from pathlib import Path
from unittest.mock import patch
from urllib.parse import urlsplit

import pytest

from etch_for_altium.managed_bridge import ManagedBridge, signature_kind
from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
SECRET = "fake-signing-secret-0000000000000000"
JOB = "a" * 32


class _Captured(Exception):
    pass


def _capture(call, *, secret=SECRET, instance=None):
    """Run one bridge call; return the request it would send (nothing is sent)."""
    seen = {}

    def fake(request, timeout=None, **_):
        seen["request"] = request
        raise _Captured

    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32, hmac_secret=secret, instance_id=instance)
    with patch("etch_for_altium.managed_bridge.urlopen", side_effect=fake), \
            patch.object(ManagedBridge, "health", lambda self: {"instance_id": instance}):
        with pytest.raises(_Captured):
            call(bridge)
    return seen["request"]


def _spec(request, *, secret=SECRET):
    url = urlsplit(request.full_url)
    method = request.get_method()
    headers = {key.title(): value for key, value in request.header_items()}
    body = request.data or b""
    spec = {"secret": secret, "method": method, "path": url.path, "raw_url": url.path + ("?" + url.query if url.query else ""),
            "headers": headers, "body_sha256": hashlib.sha256(body).hexdigest()}
    if url.path == "/v1/artifacts/content" and method == "POST":
        spec["body_sha256"] = dict(part.split("=", 1) for part in url.query.split("&"))["sha256"]
    if signature_kind(method, url.path) == "job":
        payload = json.loads(body)
        spec.update(action=payload["action"], params_raw=json.dumps(payload.get("params") or {}, separators=(",", ":")),
                    idempotency_key=headers.get("Idempotency-Key"))
    return spec


def _check(specs):
    return run_json("request-signature-check", specs)


def _routes(tmp_path):
    upload = tmp_path / "part.bin"
    upload.write_bytes(b"artifact-bytes")
    return {
        "artifact upload": ("route", lambda b: b.upload_artifact(upload, r"C:\Etch\work\part.bin")),
        "artifact download": ("route", lambda b: b.download_artifact(r"C:\Etch\work\part.bin", "0" * 64, tmp_path / "out.bin")),
        "ui snapshot": ("route", lambda b: b.capture_ui(tmp_path / "snap.png", target="dialog")),
        "job cancel": ("route", lambda b: b.cancel_job(JOB)),
        "ipc-session cancel": ("route", lambda b: b._request("POST", f"/v1/ipc-sessions/{JOB}/cancel", {})),
        "dialog-policy clear": ("route", lambda b: b._request("POST", "/v1/dialog-policy/clear", {})),
        "etch sync": ("route", lambda b: b._request("POST", "/v1/etch/sync?path=C%3A%5CEtch%5Cwork%5Cx.SchLib", {})),
        "etch user-save": ("route", lambda b: b._request("POST", "/v1/etch/user-save?path=C%3A%5CEtch%5Cwork%5Cx.SchLib", {})),
        "job submit": ("job", lambda b: b.submit("system.ping", {"x": 1}, idempotency_key="key-1")),
        "dialog dismiss": ("job", lambda b: b._request("POST", "/v1/dialog-policy/dismiss",
                                                       {"action": "system.dialog.dismiss", "params": {"title": "t"}},
                                                       sign_action="system.dialog.dismiss", sign_params={"title": "t"})),
    }


def test_every_signed_route_accepts_the_client_signature_and_refuses_unsigned(tmp_path):
    routes = _routes(tmp_path)
    signed = {name: _capture(call) for name, (_, call) in routes.items()}
    unsigned = {name: _capture(call, secret=None) for name, (_, call) in routes.items()}
    names = list(routes)
    results = _check([_spec(signed[name]) for name in names] + [_spec(unsigned[name]) for name in names])
    for index, name in enumerate(names):
        good, bad = results[index], results[len(names) + index]
        assert good == {"kind": routes[name][0], "accepted": True}, name
        assert bad["accepted"] is False and bad["code"] == "REQUEST_SIGNATURE_REQUIRED", name
        assert "upgrade the etch client to 1.8.0" in bad["message"], name     # an older client is told what to do


def test_route_signature_binds_query_instance_method_and_body(tmp_path):
    upload = tmp_path / "part.bin"
    upload.write_bytes(b"artifact-bytes")
    base = _spec(_capture(lambda b: b.upload_artifact(upload, r"C:\Etch\work\part.bin"), instance="laneb"))
    assert base["headers"]["X-Etch-Instance"] == "laneb"
    other_path = dict(base, raw_url=base["raw_url"].replace("part.bin", "other.bin"))
    other_body = dict(base, body_sha256="1" * 64)
    other_instance = dict(base, headers=dict(base["headers"], **{"X-Etch-Instance": "default"}))
    other_method = dict(base, method="GET")
    as_cancel = dict(base, path=f"/v1/jobs/{JOB}/cancel")
    wrong_secret = dict(base, secret="another-fake-secret-000000000000")
    results = _check([base, other_path, other_body, other_instance, other_method, as_cancel, wrong_secret])
    assert results[0]["accepted"] is True
    assert [r.get("code") for r in results[1:]] == ["REQUEST_SIGNATURE_INVALID"] * 6


def test_route_and_job_signatures_never_verify_as_each_other():
    cancel = _spec(_capture(lambda b: b.cancel_job(JOB)))
    submit = _spec(_capture(lambda b: b.submit("system.ping", {}, idempotency_key="k")))
    route_as_job = dict(cancel, path="/v1/jobs", action="system.ping", params_raw="{}")
    job_as_route = dict(submit, path="/v1/dialog-policy/clear", raw_url="/v1/dialog-policy/clear")
    results = _check([route_as_job, job_as_route])
    assert [r["accepted"] for r in results] == [False, False]


def test_python_and_host_classify_routes_identically():
    table = [("POST", "/v1/jobs", "job"), ("POST", f"/v1/jobs/{JOB}/replay", "job"), ("POST", "/v1/dialog-policy/dismiss", "job"),
             ("POST", f"/v1/jobs/{JOB}/cancel", "route"), ("POST", "/v1/artifacts/content", "route"),
             ("POST", "/v1/dialog-policy/clear", "route"), ("POST", "/v1/etch/sync", "route"), ("POST", "/v1/etch/user-save", "route"),
             ("POST", f"/v1/ipc-sessions/{JOB}/cancel", "route"), ("POST", "/v1/some-future-route", "route"),
             ("GET", "/v1/artifacts/content", "route"), ("GET", "/v1/ui/snapshot.png", "route"),
             ("GET", f"/v1/jobs/{JOB}", "none"), ("GET", f"/v1/jobs/{JOB}/artifacts/{JOB}", "none"), ("GET", "/v1/activity", "none"),
             ("POST", "/v1/profile/start", "route"), ("POST", "/v1/profile/stop", "route"), ("DELETE", "/v1/profile", "route"),
             ("GET", "/v1/profile", "none"), ("GET", "/v1/profile/trace", "none")]
    assert [signature_kind(method, path) for method, path, _ in table] == [kind for _, _, kind in table]
    results = _check([{"method": method, "path": path, "headers": {}} for method, path, _ in table])
    assert [r["kind"] for r in results] == [kind for _, _, kind in table]


def test_unsigned_client_sends_no_signature_headers_and_health_stays_unauthenticated():
    request = _capture(lambda b: b.cancel_job(JOB), secret=None)
    assert not any(key.lower().startswith("x-etch-sig") for key, _ in request.header_items())
    host = (ROOT / "native/managed-plugin/src/Etch.Plugin/ManagedHttpHost.cs").read_text()
    assert host.index('path == "/v1/health"') < host.index("Authenticate(context.Request);")
    assert host.index('path == "/v1/ready"') < host.index("Authenticate(context.Request);")
    assert "ValidateRouteSignature(context.Request, path, routeBody)" in host


def test_host_routes_and_signs_the_path_below_the_instance_base_and_reads_an_absolute_raw_url():
    request = _capture(lambda b: b._request("POST", "/v1/etch/sync?path=C%3A%5CEtch%5Cx.SchLib", {}), instance="laneb")
    spec = _spec(request)
    based = dict(spec, absolute_path="/etch/laneb/v1/etch/sync/", route_base="/etch/laneb",
                 raw_url="https://192.0.2.10:8766/etch/laneb/v1/etch/sync?path=C%3A%5CEtch%5Cx.SchLib")
    del based["path"]
    outside = dict(based, absolute_path="/other/v1/etch/sync")
    results = _check([based, outside])
    assert results[0] == {"kind": "route", "accepted": True}
    assert results[1]["code"] == "INSTANCE_ROUTE_NOT_FOUND"


def test_unsigned_mode_skips_the_check():
    request = _capture(lambda b: b.cancel_job(JOB), secret=None)
    results = _check([dict(_spec(request), require_signed="false"), _spec(request)])
    assert results[0] == {"kind": "none", "accepted": True, "skipped": True}
    assert results[1]["code"] == "REQUEST_SIGNATURE_REQUIRED"


def test_upload_signature_binds_the_declared_hash_the_host_checks_against_received_bytes():
    host = (ROOT / "native/managed-plugin/src/Etch.Plugin/ManagedHttpHost.cs").read_text()
    route = host[host.index("private async Task ValidateRouteSignature"):host.index("private (long Unix")]
    assert 'bodySha256 = (request.QueryString["sha256"] ?? "").ToLowerInvariant();' in route
    receive = host[host.index("private static async Task ReceiveArtifact"):]
    assert "ARTIFACT_UPLOAD_HASH_MISMATCH" in receive and "File.Move(temporary, path, overwrite)" in receive
    assert receive.index("ARTIFACT_UPLOAD_HASH_MISMATCH") < receive.index("File.Move(temporary, path, overwrite)")


def test_s8d1_plugin_refuses_remote_clients_without_signing():
    """With signing off, any non-loopback allowedClientAddresses entry makes server.json invalid, so the bearer
    token alone (sent in every request) never authorizes a remote client. Old code accepted every case below."""
    cases = [
        {"allowed": ["127.0.0.1", "::1"], "signed": False},          # loopback-only stays unsigned (local mode)
        {"allowed": ["127.0.0.0/8"], "signed": False},
        {"allowed": [], "signed": False},
        {"allowed": ["127.0.0.1", "192.0.2.10"], "signed": False},   # hand-edited remote client, signing off
        {"allowed": ["198.51.100.0/24"], "signed": False},
        {"allowed": ["not-an-address"], "signed": False},             # unparsable counts as remote (fail closed)
        {"allowed": ["127.0.0.1", "192.0.2.10"], "signed": True},
    ]
    results = run_json("remote-signing-check", cases)
    assert results[:3] == [None, None, None] and results[6] is None
    assert all(r and "RequireSignedRequests must be true" in r for r in results[3:6])
    assert "192.0.2.10" in results[3]


def test_s8d1_allow_remote_listener_script_forces_signing():
    """--allow-remote runs the listener script in HostOnly mode, which always sets requireSignedRequests."""
    script = (ROOT / "windows" / "configure-managed-http-listener.ps1").read_text(encoding="utf-8")
    assert "$signed=$RequireSignedRequests.IsPresent -or $Mode -eq 'HostOnly'" in script
    remote = (ROOT / "src" / "etch_for_altium" / "etch_remote.py").read_text(encoding="utf-8")
    assert '["-Mode", "HostOnly"' in remote
