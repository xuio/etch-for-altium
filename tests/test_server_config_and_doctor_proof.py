"""Clean-install findings C15 and C16 (2026-12-04): a broken server.json gets a product error code, and
`etch doctor` runs the same server identity check as `etch status` instead of trusting an open port."""

import json
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer

import pytest

from etch_for_altium import etch_cli, etch_daily, etch_ops, etch_platform, etch_snapshot
from etch_for_altium.managed_bridge import ManagedBridge

TOKEN = "t" * 40


def test_a_broken_server_json_is_server_config_invalid_with_a_hint(tmp_path, monkeypatch, capsys):
    for name in ("ETCH_MODE", "ETCH_URL", "ETCH_TOKEN_FILE", "ETCH_CA_FILE", "ETCH_INSTANCE", "ETCH_SERVER_CONFIG",
                 "ETCH_TOKEN", "ETCH_HMAC_SECRET_FILE", "ETCH_SITE_FILE", "ETCH_HOST_SSH"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    monkeypatch.setattr(etch_snapshot, "is_windows", lambda: True)
    monkeypatch.setenv("PROGRAMDATA", str(tmp_path / "pd"))
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "cfg" / "config.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    server = tmp_path / "pd" / "Etch" / "Plugin" / "server.json"
    server.parent.mkdir(parents=True)
    server.write_text('{ "prefixes": [ "https://127.0.0.1:8766/" ], "bearerToken": "secret-value-x" ', encoding="utf-8")

    assert etch_cli.main(["status"]) == 2
    err = capsys.readouterr().err
    assert "SERVER_CONFIG_INVALID" in err and "JSONDECODEERROR" not in err
    assert "etch: " in err and "etch setup" in err            # the one-line hint
    assert "secret-value-x" not in err                          # the file content is never echoed


class _Squatter(BaseHTTPRequestHandler):
    """Another program on the port: answers health, cannot prove it holds the token."""
    seen: list[tuple[str, str | None]] = []

    def do_GET(self):
        type(self).seen.append((self.path, self.headers.get("Authorization")))
        body = json.dumps({"status": "ok"}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    do_POST = do_GET

    def log_message(self, *args):
        pass


@pytest.mark.server_proof
def test_doctor_shows_a_red_row_when_another_program_holds_the_port(tmp_path, monkeypatch):
    squatter = HTTPServer(("127.0.0.1", 0), _Squatter)
    _Squatter.seen = []
    threading.Thread(target=squatter.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True).start()
    try:
        url = f"http://127.0.0.1:{squatter.server_port}"
        token = tmp_path / "token"
        token.write_text(TOKEN, encoding="utf-8")
        secret = tmp_path / "hmac"
        secret.write_text("h" * 40, encoding="utf-8")
        for name in ("ETCH_INSTANCE", "ETCH_SERVER_CONFIG", "ETCH_TOKEN", "ETCH_CA_FILE", "ETCH_SITE_FILE", "ETCH_HOST_SSH"):
            monkeypatch.delenv(name, raising=False)
        monkeypatch.setenv("ETCH_MODE", "remote")
        monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "config.json"))
        monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
        monkeypatch.setenv("ETCH_URL", url)
        monkeypatch.setenv("ETCH_TOKEN_FILE", str(token))
        monkeypatch.setenv("ETCH_HMAC_SECRET_FILE", str(secret))
        assert etch_daily.load_settings().url == url

        rows = etch_ops.doctor(lambda: ManagedBridge(url, TOKEN, 5))
        by_name = {row["check"]: row for row in rows}
        assert by_name["network"]["status"] == "ok"                      # the port is open ...
        assert by_name["server proof"]["status"] == "fail"               # ... but it is not the etch plugin
        assert "SERVER_PROOF_UNSUPPORTED" in by_name["server proof"]["detail"]
        assert rows[-1]["check"] == "server proof"                       # doctor stops before any token use
        assert all(auth is None for _, auth in _Squatter.seen)
    finally:
        squatter.shutdown()
        squatter.server_close()
