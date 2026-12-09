"""Automatic updates (etch_update.py, ed25519_verify.py, the installer's auto-update parts, installer.yml signing).

No network beyond a loopback HTTP server started here, no Windows: the scheduled task, the prompt and the installer
run are checked through their command lines, XML and source. Keys are generated in the test or are RFC 8032 vectors.
"""
from __future__ import annotations

import base64
import hashlib
import http.server
import json
import os
import re
import sys
import threading
import xml.etree.ElementTree as ET
from pathlib import Path

import pytest

from etch_for_altium import ed25519_verify as ed, etch_cli, etch_platform, etch_resources, etch_update as up
from etch_for_altium.etch_update import Release, UpdateError

ROOT = Path(__file__).resolve().parents[1]
ISS = ROOT / "windows" / "installer" / "etch-for-altium.iss"
WORKFLOW = ROOT / ".github" / "workflows" / "installer.yml"
RUN_SCRIPT = ROOT / "windows" / "etch-update-run.ps1"
PROMPT_SCRIPT = ROOT / "windows" / "etch-update-prompt.ps1"
sys.path.insert(0, str(ROOT / "scripts"))
import check_update_signature  # noqa: E402


# --------------------------------------------------------------------------- test-only signer (never in the product)

def _encode(point) -> bytes:
    x, y, z, _ = point
    zinv = pow(z, ed._P - 2, ed._P)
    x, y = x * zinv % ed._P, y * zinv % ed._P
    return (y | ((x & 1) << 255)).to_bytes(32, "little")


def _keypair(seed: bytes) -> tuple[bytes, bytes, int]:
    h = hashlib.sha512(seed).digest()
    a = int.from_bytes(h[:32], "little") & ((1 << 254) - 8) | (1 << 254)
    return _encode(ed._mul(a, ed._G)), h[32:], a


def _sign(seed: bytes, message: bytes) -> bytes:
    public, prefix, a = _keypair(seed)
    r = int.from_bytes(hashlib.sha512(prefix + message).digest(), "little") % ed._L
    big_r = _encode(ed._mul(r, ed._G))
    k = int.from_bytes(hashlib.sha512(big_r + public + message).digest(), "little") % ed._L
    return big_r + ((r + k * a) % ed._L).to_bytes(32, "little")


def _pem(public: bytes) -> str:
    body = base64.b64encode(ed._SPKI_PREFIX + public).decode()
    return f"-----BEGIN PUBLIC KEY-----\n{body}\n-----END PUBLIC KEY-----\n"


SEED = os.urandom(32)
PUBLIC = _keypair(SEED)[0]


# --------------------------------------------------------------------------- RFC 8032 section 7.1 vectors

RFC_VECTORS = [  # (secret, public, message, signature)
    ("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
     "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", "",
     "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"),
    ("4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb",
     "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c", "72",
     "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00"),
    ("c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7",
     "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025", "af82",
     "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a"),
]


@pytest.mark.parametrize("secret,public,message,signature", RFC_VECTORS)
def test_rfc8032_vectors_verify(secret, public, message, signature):
    pub, msg, sig = bytes.fromhex(public), bytes.fromhex(message), bytes.fromhex(signature)
    assert ed.verify(pub, msg, sig)
    assert _keypair(bytes.fromhex(secret))[0] == pub          # the test signer agrees with the RFC ...
    assert _sign(bytes.fromhex(secret), msg) == sig           # ... so the keys it makes below are real Ed25519 keys


@pytest.mark.parametrize("secret,public,message,signature", RFC_VECTORS)
def test_rfc8032_negative_vectors(secret, public, message, signature):
    pub, msg, sig = bytes.fromhex(public), bytes.fromhex(message), bytes.fromhex(signature)
    assert not ed.verify(pub, msg + b"\x00", sig)                                   # other message
    assert not ed.verify(pub, msg, bytes([sig[0] ^ 1]) + sig[1:])                    # R changed
    assert not ed.verify(pub, msg, sig[:40] + bytes([sig[40] ^ 1]) + sig[41:])        # S changed
    s = int.from_bytes(sig[32:], "little")
    assert not ed.verify(pub, msg, sig[:32] + (s + ed._L).to_bytes(32, "little"))   # non-canonical S (S + L)
    assert not ed.verify(pub, msg, sig[:63])                                         # wrong length
    other = bytes.fromhex(RFC_VECTORS[(RFC_VECTORS.index((secret, public, message, signature)) + 1) % 3][1])
    assert not ed.verify(other, msg, sig)                                            # other key
    assert not ed.verify(b"\xff" * 32, msg, sig)                                     # not a curve point / y >= p


def test_pem_public_key_roundtrip_and_refusals():
    assert ed.public_key_from_pem("# comment\n" + _pem(PUBLIC)) == PUBLIC
    with pytest.raises(ValueError):
        ed.public_key_from_pem(_pem(PUBLIC).replace("MCow", "MCox"))
    with pytest.raises(ValueError):
        ed.public_key_from_pem("no key here")


def test_verifier_has_no_signing_code():
    source = (ROOT / "src" / "etch_for_altium" / "ed25519_verify.py").read_text(encoding="utf-8")
    assert "def sign" not in source and "secret" not in source.lower()


# --------------------------------------------------------------------------- release list, versions, prompt state

def _asset(name: str, data: bytes, url: str = "https://github.com/x/download/") -> dict:
    return {"name": name, "size": len(data), "digest": "sha256:" + hashlib.sha256(data).hexdigest(),
            "browser_download_url": url + name}


def _release(tag: str, *, draft=False, prerelease=False, assets=()) -> dict:
    return {"tag_name": tag, "draft": draft, "prerelease": prerelease, "body": f"notes {tag}",
            "published_at": "2026-12-05T10:00:00Z", "assets": list(assets)}


def test_pick_latest_ignores_drafts_prereleases_and_odd_tags():
    releases = [_release("v9.0.0", draft=True), _release("v8.0.0", prerelease=True), _release("v7.0.0-rc1"),
                _release("nightly"), _release("v1.10.0"), _release("v1.9.9"), {"draft": False}]
    latest = up.pick_latest(releases)
    assert latest is not None and latest.version == "1.10.0"
    assert latest.url == "https://github.com/xuio/etch-for-altium/releases/tag/v1.10.0"
    assert up.pick_latest([_release("v2.0.0", draft=True)]) is None
    assert up.pick_latest({"message": "rate limited"}) is None
    assert up.is_newer("1.10.0", "1.9.0") and not up.is_newer("1.8.0", "1.8.0") and not up.is_newer("x", "1.0.0")


def test_should_prompt_honours_skip_and_remind_later():
    release = Release("99.0.0", "v99.0.0", "", None, None)
    assert up.should_prompt(release, {}, now=1000)
    assert not up.should_prompt(release, {"skipped": "99.0.0"}, now=1000)
    assert up.should_prompt(release, {"skipped": "98.0.0"}, now=1000)
    assert not up.should_prompt(release, {"remind_after": 2000}, now=1000)
    assert up.should_prompt(release, {"remind_after": 2000}, now=2001)
    assert not up.should_prompt(Release("0.0.1", "v0.0.1", "", None, None), {}, now=1000)
    assert not up.should_prompt(None, {}, now=1000)


def test_plain_notes_are_cut_and_lose_html_comments():
    text = up.plain_notes("<!-- hidden -->line\n" + "x" * 9000, limit=100)
    assert "hidden" not in text and text.startswith("line") and "release page" in text and "\r\n" in text


# --------------------------------------------------------------------------- network rules

def test_urls_only_github_https_or_loopback_override():
    up.check_url("https://api.github.com/repos/x/y/releases", override=False)
    up.check_url("https://release-assets.githubusercontent.com/a", override=False)
    for url in ("http://api.github.com/x", "https://example.com/x", "https://api.github.com.evil.test/x",
                "http://127.0.0.1:8000/feed"):
        with pytest.raises(UpdateError) as caught:
            up.check_url(url, override=False)
        assert caught.value.code == "UPDATE_URL_REFUSED"
    up.check_url("http://127.0.0.1:8000/feed", override=True)
    with pytest.raises(UpdateError):
        up.check_url("http://example.com/feed", override=True)
    with pytest.raises(UpdateError):
        up.feed_url({up.FEED_ENV: "https://example.com/releases"})
    assert up.feed_url({}) == (up.RELEASES_URL, False)


def test_redirects_are_checked_like_the_url():
    handler = up._CheckedRedirects(override=False)
    with pytest.raises(UpdateError):
        handler.redirect_request(None, None, 302, "Found", {}, "https://example.com/installer.exe")


# --------------------------------------------------------------------------- download and verification

class _Response:
    def __init__(self, data: bytes):
        self.data, self.pos = data, 0

    def read(self, size=-1):
        chunk = self.data[self.pos:] if size < 0 else self.data[self.pos:self.pos + size]
        self.pos += len(chunk)
        return chunk

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


def _opener(files: dict[str, bytes], calls: list | None = None):
    def opener(url, accept, override):
        if calls is not None:
            calls.append(url)
        return _Response(files[url.rsplit("/", 1)[-1]])
    return opener


INSTALLER = b"MZ fake installer " + os.urandom(3000)


def _signed_release(data: bytes = INSTALLER, signature: bytes | None = None, version="99.0.0") -> tuple[Release, dict]:
    name = f"etch-for-altium-setup-{version}.exe"
    sig = base64.b64encode(signature if signature is not None else _sign(SEED, data)) + b"\n"
    release = Release(version, "v" + version, "notes", _asset(name, data), _asset(name + ".sig", sig))
    return release, {name: data, name + ".sig": sig}


def test_download_verified_accepts_digest_and_signature(tmp_path):
    release, files = _signed_release()
    path, digest = up.download_verified(release, PUBLIC, tmp_path, env={}, opener=_opener(files))
    assert path.read_bytes() == INSTALLER and digest == hashlib.sha256(INSTALLER).hexdigest()


def test_download_refuses_a_digest_mismatch_and_deletes_the_file(tmp_path):
    release, files = _signed_release()
    files[release.installer["name"]] = INSTALLER[:-1] + bytes([INSTALLER[-1] ^ 1])  # same size, other bytes
    with pytest.raises(UpdateError) as caught:
        up.download_verified(release, PUBLIC, tmp_path, env={}, opener=_opener(files))
    assert caught.value.code == "UPDATE_DIGEST_MISMATCH" and not list(tmp_path.iterdir())


def test_download_refuses_a_longer_file(tmp_path):
    release, files = _signed_release()
    files[release.installer["name"]] = INSTALLER + b"tail"
    with pytest.raises(UpdateError) as caught:
        up.download_verified(release, PUBLIC, tmp_path, env={}, opener=_opener(files))
    assert caught.value.code == "UPDATE_DIGEST_MISMATCH" and not list(tmp_path.iterdir())


def test_download_refuses_a_signature_by_another_key(tmp_path):
    release, files = _signed_release(signature=_sign(os.urandom(32), INSTALLER))
    with pytest.raises(UpdateError) as caught:
        up.download_verified(release, PUBLIC, tmp_path, env={}, opener=_opener(files))
    assert caught.value.code == "UPDATE_SIGNATURE_INVALID" and not list(tmp_path.iterdir())


def test_download_refuses_a_signature_over_other_bytes(tmp_path):
    release, files = _signed_release(signature=_sign(SEED, INSTALLER + b"other"))
    with pytest.raises(UpdateError) as caught:
        up.download_verified(release, PUBLIC, tmp_path, env={}, opener=_opener(files))
    assert caught.value.code == "UPDATE_SIGNATURE_INVALID"


@pytest.mark.parametrize("change,code", [
    (lambda r: setattr(r, "signature", None), "UPDATE_SIGNATURE_MISSING"),
    (lambda r: setattr(r, "installer", None), "UPDATE_ASSET_MISSING"),
    (lambda r: r.installer.pop("digest"), "UPDATE_DIGEST_MISSING"),
    (lambda r: r.installer.update(digest="sha1:" + "0" * 40), "UPDATE_DIGEST_MISSING"),
])
def test_download_refuses_missing_parts_before_downloading(tmp_path, change, code):
    release, files = _signed_release()
    change(release)
    calls: list = []
    with pytest.raises(UpdateError) as caught:
        up.download_verified(release, PUBLIC, tmp_path, env={}, opener=_opener(files, calls))
    assert caught.value.code == code
    assert not any(url.endswith(".exe") for url in calls)


def test_signature_file_must_be_base64_of_64_bytes():
    assert up.decode_signature(base64.b64encode(b"x" * 64) + b"\r\n") == b"x" * 64
    for bad in (b"x" * 64, base64.b64encode(b"x" * 63), b"not base64!"):
        with pytest.raises(UpdateError):
            up.decode_signature(bad)


PLACEHOLDER = (ROOT / "config" / "update-signing-key.pub")


def test_placeholder_key_refuses_and_a_real_key_loads():
    with pytest.raises(UpdateError) as caught:
        up.load_public_key("# " + up.KEY_PLACEHOLDER_MARK + "\n" + _pem(PUBLIC))
    assert caught.value.code == "UPDATE_KEY_PLACEHOLDER"
    assert up.load_public_key(_pem(PUBLIC)) == PUBLIC
    with pytest.raises(UpdateError) as caught:
        up.load_public_key("garbage")
    assert caught.value.code == "UPDATE_KEY_INVALID"
    text = PLACEHOLDER.read_text(encoding="utf-8")
    assert up.KEY_PLACEHOLDER_MARK in text or ed.public_key_from_pem(text)   # placeholder or a real key, nothing else
    assert "PRIVATE" not in text


def test_install_with_the_placeholder_key_refuses_before_any_request(tmp_path, monkeypatch):
    key_file = tmp_path / "key.pub"
    key_file.write_text("# " + up.KEY_PLACEHOLDER_MARK + "\n", encoding="utf-8")
    monkeypatch.setattr(up, "installer_app_dir", lambda executable=None: tmp_path)
    monkeypatch.setattr(etch_resources, "path", lambda relative: key_file)

    def no_network(*args):
        raise AssertionError("no request may be made")
    with pytest.raises(UpdateError) as caught:
        up.install(env={}, opener=no_network)
    assert caught.value.code == "UPDATE_KEY_PLACEHOLDER"


def test_install_on_a_package_install_refuses(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    with pytest.raises(UpdateError) as caught:
        up.install(env={}, opener=lambda *a: pytest.fail("no request"))
    assert caught.value.code == "UPDATE_NOT_INSTALLER"


class _Helper:
    """A started helper process: writes its marker like etch-update-run.ps1 does first, or exits without it."""

    def __init__(self, command, *, writes_marker=True, exit_code=None):
        self.returncode = exit_code
        if writes_marker:
            (Path(command[command.index("-InputPath") + 1]).parent / up.HELPER_MARKER).write_text("4242")

    def poll(self):
        return self.returncode


def test_install_verifies_then_hands_off_to_the_run_script(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    monkeypatch.setattr(up, "installer_app_dir", lambda executable=None: tmp_path / "app")
    monkeypatch.setattr(up, "load_public_key", lambda text=None: PUBLIC)
    monkeypatch.setattr(up, "previous_choices", lambda reader=None: {"MCP": "0", "SKILLS": "1"})
    monkeypatch.setattr(etch_platform, "powershell_executable", lambda: "powershell.exe")
    release, files = _signed_release()
    started: list = []

    def popen(command, **kw):
        started.append((command, kw))
        return _Helper(command)
    result = up.install(env=None, opener=_opener(files), release=release, popen=popen)
    assert result["installed"] == "started" and result["signature"] == "verified"
    command, options = started[0]
    script = Path(command[command.index("-File") + 1])
    run = json.loads(Path(command[command.index("-InputPath") + 1]).read_text(encoding="utf-8"))
    assert script.parent == Path(run["installer"]).parent                              # outside the etch folder
    # the helper must not run inside the download it deletes (Windows keeps a working directory in use)
    assert Path(options["cwd"]) == script.parent.parent and script.parent.name.startswith("etch-update-")
    assert script.read_bytes() == RUN_SCRIPT.read_bytes()
    assert run["sha256"] == hashlib.sha256(INSTALLER).hexdigest() and run["version"] == "99.0.0"
    assert "/MCP=0" in run["arguments"] and "/SKILLS=1" in run["arguments"] and "/AUTOUPDATE=1" in run["arguments"]
    assert Path(run["installer"]).parent.parent == up.update_dir() / "downloads"


# --------------------------------------------------------------------------- installer command line and task

def test_installer_arguments_from_previous_choices():
    stored = {"Inno Setup CodeFile: Mcp": "1", "Inno Setup CodeFile: Skills": "0"}
    choices = up.previous_choices(stored.get)
    assert choices == {"MCP": "1", "SKILLS": "0"}
    arguments = up.installer_arguments(r"C:\Users\A B\AppData\Local\etch\update\last-install.log", choices, auto=False)
    assert arguments[:4] == ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-"]
    assert '/LOG="C:\\Users\\A B\\AppData\\Local\\etch\\update\\last-install.log"' in arguments
    assert "/MCP=1" in arguments and "/SKILLS=0" in arguments and "/AUTOUPDATE=0" in arguments
    assert not any(a.startswith(("/ACCESS", "/RUNTIMEUSER", "/DIR")) for a in arguments)  # keep the current mode
    assert up.previous_choices({}.get) == {}
    assert "/MCP=" not in " ".join(up.installer_arguments("x.log", {}, auto=True))


def test_task_xml_is_a_quiet_daily_and_logon_user_task():
    xml = up.task_xml(r"C:\Program Files\etch\python\pythonw.exe", r"PC\a&b")
    root = ET.fromstring(xml.replace('encoding="UTF-16"', ""))
    ns = {"t": "http://schemas.microsoft.com/windows/2004/02/mit/task"}
    assert root.find("t:Actions/t:Exec/t:Command", ns).text.endswith(r"python\pythonw.exe")
    assert root.find("t:Actions/t:Exec/t:Arguments", ns).text == "-I -m etch_for_altium.etch_cli update check --background"
    assert root.find("t:Principals/t:Principal/t:LogonType", ns).text == "InteractiveToken"
    assert root.find("t:Principals/t:Principal/t:RunLevel", ns).text == "LeastPrivilege"
    assert root.find("t:Principals/t:Principal/t:UserId", ns).text == r"PC\a&b"
    assert root.find("t:Triggers/t:CalendarTrigger/t:RandomDelay", ns) is not None
    assert root.find("t:Triggers/t:LogonTrigger/t:Delay", ns) is not None
    assert up.task_name({"USERNAME": 'a"b\\c'}) == 'etch update check (a_b_c)'


class _Done:
    def __init__(self, returncode=0):
        self.returncode, self.stdout, self.stderr = returncode, "", ""


def test_auto_on_creates_the_task_and_off_forget_removes_everything(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    monkeypatch.setattr(up, "require_installer_app_dir", lambda: Path(r"C:\Program Files\etch"))
    calls: list = []

    def run(command, **kw):
        if "/XML" in command:
            text = Path(command[command.index("/XML") + 1]).read_text(encoding="utf-16")
            calls.append(("xml", text))
        calls.append(command)
        return _Done()
    env = {"USERNAME": "ana", "USERDOMAIN": "PC"}
    monkeypatch.setattr(up, "current_user_sid", lambda run=None: "S-1-5-21-1-2-3-1001")
    assert up.set_auto(True, env=env, run=run)["task"] == "created"
    create = calls[1]
    assert create[1:3] == ["/Create", "/TN"] and create[3] == "etch update check (ana)" and create[-1] == "/F"
    assert "pythonw.exe" in calls[0][1] and "S-1-5-21-1-2-3-1001" in calls[0][1] and "PC\\ana" not in calls[0][1]
    assert up.load_state()["auto"] is True
    up.save_state(up.load_state() | {"skipped": "2.0.0"})
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    result = up.set_auto(False, forget=True, env=env, run=run)
    assert calls[-1][1:4] == ["/Delete", "/TN", "etch update check (ana)"]
    assert result["state"] == "removed" and not up.update_dir().exists()


def test_auto_on_refuses_on_a_package_install(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    with pytest.raises(UpdateError) as caught:
        up.set_auto(True, env={}, run=lambda *a, **k: pytest.fail("no schtasks"))
    assert caught.value.code == "UPDATE_NOT_INSTALLER"


# --------------------------------------------------------------------------- the daily background run

def _feed_opener(version="99.0.0"):
    feed = json.dumps([_release(f"v{version}", assets=[_asset(f"etch-for-altium-setup-{version}.exe", b"x")])]).encode()
    return lambda url, accept, override: _Response(feed)


def test_background_later_skip_off_and_daily_throttle(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    asked: list = []
    answer = {"value": "later"}

    def ask(release):
        asked.append(release.version)
        return answer["value"]
    assert up.background(opener=_feed_opener(), now=1_000_000, ask=ask) == "later"
    assert up.load_state()["remind_after"] == 1_000_000 + up.REMIND_DELAY
    assert up.background(opener=_feed_opener(), now=1_000_100, ask=ask) == "not-due"
    day = 1_000_000 + up.CHECK_INTERVAL + 1
    assert up.background(opener=_feed_opener(), now=day, ask=ask) == "nothing"        # remind-later still running
    answer["value"] = "skip"
    two = 1_000_000 + up.REMIND_DELAY + up.CHECK_INTERVAL + 2
    assert up.background(opener=_feed_opener(), now=two, ask=ask) == "skip"
    assert up.load_state()["skipped"] == "99.0.0"
    three = two + up.CHECK_INTERVAL + 1
    assert up.background(opener=_feed_opener(), now=three, ask=ask) == "nothing"      # skipped
    assert up.background(opener=_feed_opener("99.0.1"), now=three + up.CHECK_INTERVAL + 1, ask=ask) == "skip"
    assert asked == ["99.0.0", "99.0.0", "99.0.1"]
    up.save_state(up.load_state() | {"auto": False})
    assert up.background(opener=_feed_opener("100.0.0"), now=10 ** 10, ask=ask) == "off"


def test_background_install_choice_runs_the_installer_and_refusals_are_recorded(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(up, "_message", lambda text, error=False: None)
    installs: list = []
    result = up.background(opener=_feed_opener(), now=5_000_000, ask=lambda r: "install",
                           installer=lambda **kw: installs.append(kw["release"].version))
    assert result == "install" and installs == ["99.0.0"]

    def refuse(**kw):
        raise UpdateError("UPDATE_SIGNATURE_INVALID", "bad")
    result = up.background(opener=_feed_opener(), now=6_000_000, ask=lambda r: "install", installer=refuse)
    assert result == "install-refused" and up.load_state()["last_error"].startswith("UPDATE_SIGNATURE_INVALID")


def test_background_check_failure_is_quiet(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))

    def offline(url, accept, override):
        raise OSError("no route")
    assert up.background(opener=offline, now=7_000_000, ask=lambda r: pytest.fail("no prompt")) == "check-failed"
    assert up.load_state()["last_error"].startswith("UPDATE_CHECK_FAILED")


# --------------------------------------------------------------------------- CLI against a loopback feed

class _Feed(http.server.BaseHTTPRequestHandler):
    body = b"[]"

    def do_GET(self):  # noqa: N802
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(self.body)

    def log_message(self, *args):
        pass


@pytest.fixture
def feed(monkeypatch, tmp_path):
    monkeypatch.setenv("HOME", str(tmp_path))
    server = http.server.HTTPServer(("127.0.0.1", 0), _Feed)
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
    thread.start()
    monkeypatch.setenv(up.FEED_ENV, f"http://127.0.0.1:{server.server_port}/releases")
    yield _Feed
    server.shutdown()


def test_cli_update_check_json_reports_a_newer_release(feed, capsys):
    feed.body = json.dumps([_release("v99.1.0"), _release("v100.0.0", prerelease=True)]).encode()
    assert etch_cli.main(["update", "check", "--json"]) == 0
    out = json.loads(capsys.readouterr().out)
    assert out["available"] is True and out["latest"] == "99.1.0" and out["current"] == up.current_version()
    assert up.load_state()["latest"] == "99.1.0"


def test_cli_update_install_refuses_on_a_package_install(feed, capsys, monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    assert etch_cli.main(["update", "install", "--yes"]) == 2
    assert "UPDATE_NOT_INSTALLER" in capsys.readouterr().err


def test_cli_skip_and_doctor_row(feed, capsys):
    assert etch_cli.main(["update", "skip", "v3.2.1"]) == 0
    assert up.load_state()["skipped"] == "3.2.1"
    status, name, detail, _ = up.doctor_row()
    assert name == "update" and status in ("ok", "warn") and "last check" in detail


# --------------------------------------------------------------------------- installer, run script, workflow (source)

def test_installer_has_the_auto_update_option_and_removes_what_the_updater_made():
    iss = ISS.read_text(encoding="utf-8")
    assert "AppId={" + up.INSTALLER_APP_ID + "\n" in iss                      # the key previous_choices reads
    assert "Check for etch updates automatically" in iss
    assert "AutoUpdateBox.Checked := FlagDefault('AUTOUPDATE', 'AutoUpdate');" in iss
    assert "SetPreviousData(PreviousDataKey, 'AutoUpdate', '1')" in iss
    assert "/AUTOUPDATE=0|1" in iss
    assert '#define AutoUpdateOnArgs "update auto on"' in iss and '#define AutoUpdateOffArgs "update auto off"' in iss
    run_lines = [line for line in iss.splitlines() if "{#AutoUpdateO" in line and line.startswith("Filename:")]
    assert len(run_lines) == 1 and "runasoriginaluser" in run_lines[0] and "Check: NoAutoUpdate" in run_lines[0]
    turn_on = iss[iss.index("procedure TurnOnAutoUpdate"):iss.index("procedure CurStepChanged")]
    assert "ExecAsOriginalUser(PythonExe(), Params" in turn_on and "{#AutoUpdateOnArgs}" in turn_on
    assert "(ResultCode = 0)" in turn_on and "Log(AutoUpdateWarning)" in turn_on
    assert "(CurStep = ssPostInstall) and WantAutoUpdate() then TurnOnAutoUpdate()" in iss
    assert "(CurPageID = wpFinished) and (AutoUpdateWarning <> '')" in iss
    assert f'#define UpdateTaskPrefix "{up.TASK_PREFIX}"' in iss
    assert '#define AutoUpdateForgetArgs "update auto off --forget"' in iss
    assert "RunUninstallStep('{#EtchCli} {#AutoUpdateForgetArgs}');" in iss
    uninstall = iss[iss.index("procedure CurUninstallStepChanged"):]
    assert "RemoveUpdateTasks();" in uninstall
    remove = iss[iss.index("procedure RemoveUpdateTasks"):iss.index("procedure CurUninstallStepChanged")]
    assert "Schedule.Service" in remove and "DeleteTask" in remove and "Pos('{#UpdateTaskPrefix}', Name) = 1" in remove


def test_run_script_never_closes_altium_and_rehashes_before_running():
    script = RUN_SCRIPT.read_text(encoding="utf-8")
    code = "\n".join(line for line in script.splitlines() if not line.lstrip().startswith("#"))
    for forbidden in ("Stop-Process", "taskkill", ".Kill(", "CloseMainWindow"):
        assert forbidden not in code
    assert "Get-Process -Name 'X2'" in code
    assert code.index("Get-FileHash") < code.index("Start-Process -FilePath $Installer")
    assert code.index("Get-Process -Name 'X2'") < code.index("Start-Process -FilePath $Installer")
    assert "7 {" in code                                       # the installer's "Altium is running" exit code
    prompt = PROMPT_SCRIPT.read_text(encoding="utf-8")
    assert all(word in prompt for word in ("'install'", "'later'", "'skip'", "Install Update", "Remind Me Later",
                                           "Skip This Version"))


def test_workflow_signs_the_installer_and_fails_without_the_secret():
    text = WORKFLOW.read_text(encoding="utf-8")
    assert text.count("ETCH_UPDATE_SIGNING_KEY: ${{ secrets.ETCH_UPDATE_SIGNING_KEY }}") == 2
    assert text.count("if (-not $env:ETCH_UPDATE_SIGNING_KEY) { throw") == 2
    sign = text[text.index("Sign the installer"):text.index("Attest the installer")]
    assert "pkeyutl -sign -rawin" in sign and "ToBase64String" in sign
    assert "scripts/check_update_signature.py" in sign and "Remove-Item -LiteralPath $key" in sign
    assert "dist/etch-for-altium-setup-*.exe.sig" in text
    assert 'gh release upload $env:TAG $exe "$exe.sig"' in text
    assert text.index("Sign the installer") < text.index("Attest the installer") < text.index("gh release upload")


def test_release_signature_check_script(tmp_path):
    exe, sig, pub, shipped = (tmp_path / n for n in ("setup.exe", "setup.exe.sig", "derived.pub", "shipped.pub"))
    exe.write_bytes(INSTALLER)
    sig.write_bytes(base64.b64encode(_sign(SEED, INSTALLER)) + b"\n")
    pub.write_text(_pem(PUBLIC))
    shipped.write_text(_pem(PUBLIC))
    assert check_update_signature.check(exe, sig, pub, shipped) == hashlib.sha256(PUBLIC).hexdigest()
    shipped.write_text("# " + up.KEY_PLACEHOLDER_MARK + "\n")
    with pytest.raises(SystemExit, match="UPDATE_KEY_PLACEHOLDER"):
        check_update_signature.check(exe, sig, pub, shipped)
    shipped.write_text(_pem(_keypair(os.urandom(32))[0]))
    with pytest.raises(SystemExit, match="does not belong"):
        check_update_signature.check(exe, sig, pub, shipped)
    shipped.write_text(_pem(PUBLIC))
    exe.write_bytes(INSTALLER + b"!")
    with pytest.raises(SystemExit, match="does not verify"):
        check_update_signature.check(exe, sig, pub, shipped)


def test_shipped_update_files_are_package_data():
    for relative in (up.KEY_RESOURCE, up.PROMPT_SCRIPT, up.RUN_SCRIPT):
        assert relative in etch_resources.SHIPPED
        assert etch_resources.path(relative).is_file()


# --------------------------------------------------------------------------- docs

def test_docs_describe_the_update_request_and_its_verification():
    privacy = (ROOT / "docs" / "PRIVACY-AND-LOGS.md").read_text(encoding="utf-8")
    assert "api.github.com" in privacy and "etch update auto off" in privacy
    install = (ROOT / "docs" / "INSTALL.md").read_text(encoding="utf-8")
    assert "/AUTOUPDATE=0" in install and "etch update auto off" in install and "Skip This Version" in install
    security = (ROOT / "SECURITY.md").read_text(encoding="utf-8")
    assert "Ed25519" in security and "update-signing-key.pub" in security and up.FEED_ENV in security
    releasing = (ROOT / "docs" / "RELEASING.md").read_text(encoding="utf-8")
    for needle in ("ETCH_UPDATE_SIGNING_KEY", "openssl genpkey -algorithm ed25519 -out etch-update.key",
                   "gh secret set ETCH_UPDATE_SIGNING_KEY --repo xuio/etch-for-altium < etch-update.key",
                   "openssl pkey -in etch-update.key -pubout", ".exe.sig"):
        assert needle in releasing
    readme = (ROOT / "README.md").read_text(encoding="utf-8")
    assert "etch update" in readme
    assert not re.search(r"never makes (any )?network requests", readme + install + privacy, re.I)


def test_download_network_failure_is_an_update_error(tmp_path):
    release, files = _signed_release()

    def broken(url, accept, override):
        if url.endswith(".exe"):
            raise OSError("connection reset")
        return _Response(files[url.rsplit("/", 1)[-1]])
    with pytest.raises(UpdateError) as caught:
        up.download_verified(release, PUBLIC, tmp_path, env={}, opener=broken)
    assert caught.value.code == "UPDATE_DOWNLOAD_FAILED" and not list(tmp_path.iterdir())


# --------------------------------------------------------------------------- fixes from the live installer test

def test_helper_is_started_without_detached_process(monkeypatch):
    """Windows PowerShell 5.1 started with DETACHED_PROCESS exits at once and runs nothing."""
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    flags = up.helper_creation_flags()
    assert flags == up.CREATE_NO_WINDOW | up.CREATE_NEW_PROCESS_GROUP == 0x08000200
    assert not flags & up.DETACHED_PROCESS
    source = Path(up.__file__).read_text(encoding="utf-8")
    assert "DETACHED_PROCESS)" not in source and 'getattr(subprocess, "DETACHED_PROCESS"' not in source


def _hand_off(tmp_path, monkeypatch, helper):
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    monkeypatch.setattr(up, "installer_app_dir", lambda executable=None: tmp_path / "app")
    monkeypatch.setattr(up, "load_public_key", lambda text=None: PUBLIC)
    monkeypatch.setattr(up, "previous_choices", lambda reader=None: {})
    monkeypatch.setattr(up, "helper_creation_flags", lambda: 0x08000200)
    monkeypatch.setattr(etch_platform, "powershell_executable", lambda: "powershell.exe")
    release, files = _signed_release()
    seen: list = []

    def popen(command, **kw):
        seen.append(kw)
        return helper(command)
    return lambda: up.install(env=None, opener=_opener(files), release=release, popen=popen), seen


def test_install_reports_not_started_when_the_helper_exits_at_once(tmp_path, monkeypatch):
    install, seen = _hand_off(tmp_path, monkeypatch, lambda command: _Helper(command, writes_marker=False, exit_code=0))
    with pytest.raises(UpdateError) as caught:
        install()
    assert caught.value.code == "UPDATE_INSTALL_NOT_STARTED" and "nothing was installed" in str(caught.value)
    assert seen[0]["creationflags"] == 0x08000200
    assert "last_install_started" not in up.load_state()
    assert list((up.update_dir() / "downloads").iterdir()) == []          # nothing left behind


def test_install_reports_not_started_when_powershell_cannot_start(tmp_path, monkeypatch):
    def helper(command):
        raise FileNotFoundError("powershell.exe")
    install, _ = _hand_off(tmp_path, monkeypatch, helper)
    with pytest.raises(UpdateError) as caught:
        install()
    assert caught.value.code == "UPDATE_INSTALL_NOT_STARTED"


def test_install_is_started_once_the_helper_wrote_its_marker(tmp_path, monkeypatch):
    install, _ = _hand_off(tmp_path, monkeypatch, lambda command: _Helper(command))
    assert install()["installed"] == "started"
    assert up.load_state()["last_install_started"]


def test_wait_for_helper_accepts_a_slow_start_but_not_an_exit(tmp_path):
    marker = tmp_path / up.HELPER_MARKER
    clock = iter(range(100)).__next__

    class Alive:
        def poll(self):
            return None
    assert up.wait_for_helper(Alive(), marker, timeout=3, sleep=lambda s: None, clock=clock) is True
    assert up.wait_for_helper(_Helper(["-InputPath", str(tmp_path / "run.json")], writes_marker=False, exit_code=0),
                              marker, timeout=3, sleep=lambda s: None, clock=clock) is False


def test_task_principal_is_the_sid_from_the_token_not_userdomain(tmp_path, monkeypatch):
    """Over OpenSSH USERDOMAIN is WORKGROUP, which Task Scheduler cannot map to the account."""
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(up, "require_installer_app_dir", lambda: Path(r"C:\Program Files\etch"))
    xml: list = []

    def run(command, **kw):
        if command[0].endswith("whoami.exe"):
            assert command[1:] == ["/user", "/fo", "csv", "/nh"]
            out = '"pc1\\ana","S-1-5-21-111-222-333-1001"\r\n'
            return type("Done", (), {"returncode": 0, "stdout": out, "stderr": ""})()
        if "/XML" in command:
            xml.append(Path(command[command.index("/XML") + 1]).read_text(encoding="utf-16"))
        return _Done()
    env = {"USERNAME": "ana", "USERDOMAIN": "WORKGROUP"}
    assert up.set_auto(True, env=env, run=run)["task"] == "created"
    root = ET.fromstring(xml[0].replace('encoding="UTF-16"', ""))
    ns = {"t": "http://schemas.microsoft.com/windows/2004/02/mit/task"}
    assert root.find("t:Principals/t:Principal/t:UserId", ns).text == "S-1-5-21-111-222-333-1001"
    assert root.find("t:Triggers/t:LogonTrigger/t:UserId", ns).text == "S-1-5-21-111-222-333-1001"
    assert "WORKGROUP" not in xml[0]


def test_task_is_not_created_without_a_sid(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(up, "require_installer_app_dir", lambda: Path(r"C:\Program Files\etch"))
    calls: list = []

    def run(command, **kw):
        calls.append(command)
        return type("Done", (), {"returncode": 1, "stdout": "", "stderr": "ERROR: access denied"})()
    with pytest.raises(UpdateError) as caught:
        up.set_auto(True, env={"USERNAME": "a"}, run=run)
    assert caught.value.code == "UPDATE_TASK_FAILED" and len(calls) == 1          # no schtasks call
    assert "auto" not in up.load_state()


def test_doctor_warns_when_auto_is_on_but_the_task_is_missing(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    monkeypatch.setattr(up, "installer_app_dir", lambda executable=None: tmp_path / "app")
    monkeypatch.setattr(up, "load_public_key", lambda text=None: PUBLIC)
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    up.save_state({"auto": True})
    status, name, detail, hint = up.doctor_row(run=lambda *a, **k: _Done(1))
    assert (status, name) == ("warn", "update") and "auto on, but the scheduled task is missing" in detail
    assert "etch update auto on" in hint
    status, _, detail, _ = up.doctor_row(run=lambda *a, **k: _Done(0))
    assert status == "ok" and detail.startswith("auto on;")
    up.save_state({"auto": False})
    assert up.doctor_row(run=lambda *a, **k: _Done(1))[0] == "ok"           # off: no task expected


def test_offline_check_error_is_plain_text(monkeypatch, tmp_path):
    import socket
    import urllib.error
    monkeypatch.setenv("HOME", str(tmp_path))

    def offline(url, accept, override):
        raise urllib.error.URLError(socket.gaierror(11001, "getaddrinfo failed"))
    with pytest.raises(UpdateError) as caught:
        up.fetch_latest(env={}, opener=offline)
    assert caught.value.code == "UPDATE_CHECK_FAILED"
    assert "urlopen" not in str(caught.value) and "<" not in str(caught.value)
    assert "could not be resolved" in str(caught.value)
    assert up.network_reason(urllib.error.HTTPError("u", 503, "x", {}, None)) == "GitHub answered HTTP 503"


def test_check_sweeps_old_download_folders_but_not_a_running_helper(tmp_path, monkeypatch):
    monkeypatch.setenv("HOME", str(tmp_path))
    root = up.update_dir() / "downloads"
    old, fresh, other = root / "etch-update-old1", root / "etch-update-new1", root / "keep-me"
    for folder in (old, fresh, other):
        folder.mkdir(parents=True)
        (folder / "etch-for-altium-setup-9.9.9.exe").write_bytes(b"x")
    (old / up.HELPER_MARKER).write_text("1")
    hours_ago = __import__("time").time() - 5 * 3600
    os.utime(old, (hours_ago, hours_ago))
    os.utime(other, (hours_ago, hours_ago))
    feed = json.dumps([]).encode()
    up.check(env={}, opener=_opener({"releases?per_page=30": feed}))
    assert not old.exists() and fresh.exists() and other.exists()
    # a helper that still runs holds its marker open (Windows refuses the delete): the folder stays
    held = root / "etch-update-held"
    held.mkdir()
    (held / up.HELPER_MARKER).write_text("2")
    os.utime(held, (hours_ago, hours_ago))
    real_unlink = Path.unlink

    def unlink(self, missing_ok=False):
        if self.parent == held:
            raise PermissionError(32, "being used by another process")
        return real_unlink(self, missing_ok=missing_ok)
    monkeypatch.setattr(Path, "unlink", unlink)
    assert up.sweep_downloads() == []
    assert held.exists()


def test_run_script_marks_its_start_deletes_the_download_and_names_a_declined_prompt():
    script = RUN_SCRIPT.read_text(encoding="utf-8")
    code = "\n".join(line for line in script.splitlines() if not line.lstrip().startswith("#"))
    # the marker is the first thing it does (before the slow WinForms load), kept open without delete sharing
    assert code.index("'helper.started'") < code.index("Add-Type")
    assert "[System.IO.FileShare]::Read)" in code
    # the download goes after every run that started, with retries; only a run that never started keeps it
    finish = code[code.index("function Finish"):code.index("$DeclinedText =")]
    assert "if (-not $KeepDownload) { Remove-Download }" in finish
    assert finish.index("Remove-Download") < finish.index("Show-Box")
    remove = code[code.index("function Remove-Download"):code.index("function Finish")]
    assert "$MarkerHandle.Dispose()" in remove and "for ($try = 0; $try -lt 30; $try++)" in remove
    # it steps out of the folder (PowerShell location AND process working directory) before deleting it
    assert remove.index("[System.IO.Directory]::SetCurrentDirectory($outside)") < remove.index("Remove-Item")
    assert remove.index("Set-Location -LiteralPath $outside") < remove.index("Remove-Item")
    keeps = [line for line in code.splitlines() if "-KeepDownload" in line]
    assert len(keeps) == 1 and "Finish 'not-started'" in keeps[0]
    # a declined administrator prompt: 1223, or exit 1 with no log (the old log is removed first)
    assert "The update was not installed: administrator permission was declined. etch will ask again later." in code
    assert code.index("Remove-Item -LiteralPath $LogPath") < code.index("Start-Process -FilePath $Installer")
    assert "($code -eq 1223) -or (($code -eq 1) -and -not (Test-Path -LiteralPath $LogPath))" in code
    assert "NativeErrorCode -eq 1223" in code
    assert code.index("Finish 'declined' $code") < code.index("switch ($code)")
    # the "still running" box names the processes
    assert "(pid $($_.ProcessId))" in code

