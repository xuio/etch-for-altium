"""Automatic updates for etch installed with the Windows installer, in the style of Sparkle on macOS.

Once a day a per-user scheduled task (created by the installer through ``etch update auto on``) runs
``pythonw -I -m etch_for_altium.etch_cli update check --background``. When GitHub lists a newer published,
non-prerelease release of etch-for-altium, a window shows its release notes and asks: Install Update,
Remind Me Later or Skip This Version.

Install downloads ``etch-for-altium-setup-X.Y.Z.exe`` and its ``.sig`` into a folder of the user's own profile, and
installs nothing unless BOTH checks pass:

1. the sha256 of the downloaded bytes equals the asset digest the GitHub API reports for that file;
2. the ``.sig`` (base64 of a 64-byte Ed25519 signature over the installer bytes) verifies with the public key shipped
   in this etch (``config/update-signing-key.pub``). A build that still carries the placeholder key refuses to
   install anything.

The verified installer then runs from a helper script outside the etch folder (``windows/etch-update-run.ps1``,
copied next to the download), because the installer swaps the folder this Python runs from. The helper waits for
Altium Designer to be closed (it never closes Altium itself), runs the installer silently with the choices of the
previous install (Windows asks for administrator rights), reports the result and deletes the download.

Network: GET requests to api.github.com (the release list) and to the release-asset download hosts, over HTTPS with
the default certificate checks, without credentials or cookies. ``ETCH_UPDATE_FEED_URL`` replaces the release-list URL
for tests; it must name a loopback address or a GitHub host, and the signature check with the shipped key still
applies to whatever it lists.

On a pip/wheel install (any OS) ``etch update check`` reports a newer release; nothing is installed.
"""
from __future__ import annotations

import base64
import binascii
import csv
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable, Mapping
from xml.sax.saxutils import escape as xml_escape

from . import __version__, ed25519_verify, etch_platform, etch_resources

REPOSITORY = "xuio/etch-for-altium"
RELEASES_URL = f"https://api.github.com/repos/{REPOSITORY}/releases?per_page=30"
RELEASES_PAGE = f"https://github.com/{REPOSITORY}/releases"
FEED_ENV = "ETCH_UPDATE_FEED_URL"
KEY_RESOURCE = "config/update-signing-key.pub"
KEY_PLACEHOLDER_MARK = "ETCH-UPDATE-KEY-PLACEHOLDER"
PROMPT_SCRIPT = "windows/etch-update-prompt.ps1"
RUN_SCRIPT = "windows/etch-update-run.ps1"
INSTALLER_PATTERN = "etch-for-altium-setup-{version}.exe"
SIGNATURE_SUFFIX = ".sig"
COMPAT_ASSET = "etch-altium-compat.json"   # etch_compat.LIST_ASSET
BINDINGS_ASSET = "etch-native-bindings.json"   # etch_native_bindings.ASSET
INSTALLER_APP_ID = "{6F0C9B52-3E1A-4C7D-9A8E-2B5D7E41C9A3}"
UNINSTALL_KEY = rf"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{INSTALLER_APP_ID}_is1"
TASK_PREFIX = "etch update check"
TASK_ARGUMENTS = "-I -m etch_for_altium.etch_cli update check --background"

#: Hosts a request (or a redirect) may go to: the API and GitHub's release-asset download hosts.
ALLOWED_HOSTS = frozenset({"api.github.com", "github.com", "objects.githubusercontent.com",
                           "release-assets.githubusercontent.com"})
CHECK_INTERVAL = 20 * 3600          # the task fires daily and at logon; one check per day
REMIND_DELAY = 24 * 3600            # "Remind Me Later": ask again after a day
MAX_FEED_BYTES = 4 << 20
MAX_SIGNATURE_BYTES = 1024
MAX_INSTALLER_BYTES = 1 << 30
TIMEOUT = 30
HELPER_MARKER = "helper.started"     # the run script writes it first; etch reports "started" only after it appears
HELPER_START_TIMEOUT = 20.0
STALE_DOWNLOAD_AGE = 3600           # the next check removes download folders older than this no helper still holds

# Win32 process creation flags for the hand-off helper (the values, so tests on any OS can pin them).
CREATE_NO_WINDOW = 0x08000000
CREATE_NEW_PROCESS_GROUP = 0x00000200
DETACHED_PROCESS = 0x00000008

_VERSION = re.compile(r"^v?(\d+)\.(\d+)\.(\d+)$")
_DIGEST = re.compile(r"^sha256:([0-9a-f]{64})$")


class UpdateError(Exception):
    """A refused or failed update step; ``code`` is the stable error code, ``hint`` the next step."""

    def __init__(self, code: str, message: str, hint: str = ""):
        super().__init__(message)
        self.code = code
        self.hint = hint


# --------------------------------------------------------------------------- versions and the release list

def parse_version(text: Any) -> tuple[int, int, int] | None:
    match = _VERSION.match(str(text or "").strip())
    return tuple(int(part) for part in match.groups()) if match else None  # type: ignore[return-value]


def format_version(version: tuple[int, ...]) -> str:
    return ".".join(str(part) for part in version)


def current_version() -> str:
    return __version__


@dataclass
class Release:
    version: str
    tag: str
    notes: str
    installer: dict | None
    signature: dict | None
    published_at: str = ""
    url: str = field(default="")
    compat: dict | None = None              # etch-altium-compat.json (maintainer known-good Altium builds)
    compat_signature: dict | None = None
    bindings: dict | None = None            # etch-native-bindings.json (signed build-specific data for new Altium builds)
    bindings_signature: dict | None = None


def pick_latest(releases: Any) -> Release | None:
    """The newest published (not draft), non-prerelease release whose tag is vX.Y.Z; None when there is none."""
    best: tuple[tuple[int, int, int], dict] | None = None
    for item in releases if isinstance(releases, list) else []:
        if not isinstance(item, dict) or item.get("draft") is not False or item.get("prerelease") is not False:
            continue
        version = parse_version(item.get("tag_name"))
        if version is None or (best is not None and version <= best[0]):
            continue
        best = (version, item)
    if best is None:
        return None
    version, item = best
    text = format_version(version)
    name = INSTALLER_PATTERN.format(version=text)
    assets = {asset.get("name"): asset for asset in item.get("assets") or [] if isinstance(asset, dict)}
    return Release(version=text, tag=str(item["tag_name"]), notes=str(item.get("body") or ""),
                   installer=assets.get(name), signature=assets.get(name + SIGNATURE_SUFFIX),
                   published_at=str(item.get("published_at") or ""),
                   url=f"{RELEASES_PAGE}/tag/v{text}",
                   compat=assets.get(COMPAT_ASSET), compat_signature=assets.get(COMPAT_ASSET + SIGNATURE_SUFFIX),
                   bindings=assets.get(BINDINGS_ASSET), bindings_signature=assets.get(BINDINGS_ASSET + SIGNATURE_SUFFIX))


def is_newer(candidate: str, current: str) -> bool:
    new, old = parse_version(candidate), parse_version(current)
    return new is not None and old is not None and new > old


def plain_notes(text: str, limit: int = 6000) -> str:
    """Release notes as plain text for the prompt: CRLF line ends, no HTML comments, cut at ``limit`` characters."""
    text = re.sub(r"<!--.*?-->", "", text.replace("\r\n", "\n"), flags=re.S).strip()
    if len(text) > limit:
        text = text[:limit].rstrip() + "\n\n... (the full notes are on the release page)"
    return text.replace("\n", "\r\n")


# --------------------------------------------------------------------------- network

def feed_url(env: Mapping[str, str] | None = None) -> tuple[str, bool]:
    """(release-list URL, override active). The override must be a loopback or GitHub URL."""
    env = os.environ if env is None else env
    override = (env.get(FEED_ENV) or "").strip()
    if not override:
        return RELEASES_URL, False
    check_url(override, override=True)
    return override, True


def check_url(url: str, *, override: bool) -> None:
    """HTTPS to an allowed GitHub host; with the test feed override also http(s) to a loopback address."""
    parts = urllib.parse.urlsplit(url)
    host = (parts.hostname or "").lower()
    if parts.scheme == "https" and host in ALLOWED_HOSTS:
        return
    if override and parts.scheme in ("http", "https") and etch_platform.is_loopback_url(url):
        return
    raise UpdateError("UPDATE_URL_REFUSED", f"refused to fetch {parts.scheme}://{host}/...: etch updates only talk "
                      f"to {', '.join(sorted(ALLOWED_HOSTS))} over HTTPS",
                      f"unset {FEED_ENV}" if override else "")


class _CheckedRedirects(urllib.request.HTTPRedirectHandler):
    def __init__(self, override: bool):
        self.override = override

    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: D401 (urllib signature)
        check_url(newurl, override=self.override)
        return super().redirect_request(req, fp, code, msg, headers, newurl)


Opener = Callable[[str, str, bool], Any]


def default_opener(url: str, accept: str, override: bool) -> Any:
    """GET ``url`` (no credentials, no cookies); every redirect target is checked like the URL itself."""
    check_url(url, override=override)
    request = urllib.request.Request(url, headers={"Accept": accept, "User-Agent": f"etch/{current_version()}",
                                                   "X-GitHub-Api-Version": "2022-11-28"})
    opener = urllib.request.build_opener(_CheckedRedirects(override))
    return opener.open(request, timeout=TIMEOUT)


def _read_limited(response: Any, limit: int, what: str) -> bytes:
    data = response.read(limit + 1)
    if len(data) > limit:
        raise UpdateError("UPDATE_DOWNLOAD_TOO_LARGE", f"{what} is larger than {limit} bytes")
    return data


def network_reason(exc: BaseException) -> str:
    """A failed request in plain words (no ``<urlopen error ...>`` repr)."""
    if isinstance(exc, urllib.error.HTTPError):
        return f"GitHub answered HTTP {exc.code}"
    reason = exc.reason if isinstance(exc, urllib.error.URLError) else exc
    if isinstance(reason, socket.gaierror):
        return "the server name could not be resolved (no network, or DNS is down)"
    if isinstance(reason, (TimeoutError, socket.timeout)):
        return "the connection timed out"
    if isinstance(reason, ConnectionRefusedError):
        return "the connection was refused"
    if isinstance(reason, OSError) and reason.strerror:
        return str(reason.strerror)
    return str(reason) or type(reason).__name__


def fetch_latest(env: Mapping[str, str] | None = None, opener: Opener = default_opener) -> Release | None:
    url, override = feed_url(env)
    try:
        with opener(url, "application/vnd.github+json", override) as response:
            data = json.loads(_read_limited(response, MAX_FEED_BYTES, "the release list"))
    except UpdateError:
        raise
    except (urllib.error.URLError, OSError) as exc:
        raise UpdateError("UPDATE_CHECK_FAILED", f"could not read the release list: {network_reason(exc)}",
                          "check the network; etch tries again tomorrow") from None
    except ValueError as exc:
        raise UpdateError("UPDATE_CHECK_FAILED", f"could not read the release list: {exc}",
                          "check the network; etch tries again tomorrow") from None
    return pick_latest(data)


# --------------------------------------------------------------------------- state (per user)

def update_dir(env: Mapping[str, str] | None = None) -> Path:
    """Per-user folder of the updater: ``state.json``, ``downloads\\``, the last installer log and result."""
    return etch_platform.cache_dir(env) / "update"


def load_state(env: Mapping[str, str] | None = None) -> dict[str, Any]:
    try:
        data = json.loads((update_dir(env) / "state.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def save_state(state: Mapping[str, Any], env: Mapping[str, str] | None = None) -> None:
    folder = update_dir(env)
    folder.mkdir(parents=True, exist_ok=True)
    temp = folder / "state.json.tmp"
    temp.write_text(json.dumps(dict(state), indent=2, sort_keys=True), encoding="utf-8")
    os.replace(temp, folder / "state.json")


def auto_enabled(state: Mapping[str, Any]) -> bool:
    return state.get("auto", True) is not False


def should_prompt(release: Release | None, state: Mapping[str, Any], now: float, current: str | None = None) -> bool:
    """Ask only for a newer release the user has not skipped, and not before a "remind me later" has run out."""
    if release is None or not is_newer(release.version, current or current_version()):
        return False
    if state.get("skipped") == release.version:
        return False
    return float(state.get("remind_after") or 0) <= now


def check(env: Mapping[str, str] | None = None, opener: Opener = default_opener, now: float | None = None,
          *, background: bool = False) -> dict[str, Any]:
    """Look up the newest release and record the check. Never installs anything."""
    return _check(env, opener, now, background)[0]


def _check(env: Mapping[str, str] | None, opener: Opener, now: float | None,
           background: bool) -> tuple[dict[str, Any], Release | None]:
    now = time.time() if now is None else now
    state = load_state(env)
    try:
        release = fetch_latest(env, opener)
    except UpdateError as exc:
        state.update(last_check=now, last_error=f"{exc.code}: {exc}")
        if background:
            state["last_auto_check"] = now
        save_state(state, env)
        raise
    state.update(last_check=now, latest=release.version if release else None, last_error=None)
    if background:
        state["last_auto_check"] = now
    save_state(state, env)
    sweep_downloads(env, now=now)
    current = current_version()
    available = release is not None and is_newer(release.version, current)
    result: dict[str, Any] = {"current": current, "latest": release.version if release else None,
                              "available": available, "skipped": state.get("skipped"),
                              "auto": auto_enabled(state), "managed_install": installer_app_dir() is not None}
    if release is not None:
        result.update(url=release.url, published_at=release.published_at,
                      installer=(release.installer or {}).get("name"))
        result["altium_compat"] = refresh_compat(release, env, opener)
        result["native_bindings"] = refresh_bindings(release, env, opener)
    return result, release


def refresh_compat(release: Release, env: Mapping[str, str] | None = None,
                   opener: Opener = default_opener) -> dict[str, Any]:
    """Fetch the release's maintainer known-good Altium list, check the GitHub digest and the Ed25519 signature
    (update key) and cache it when its serial is not lower than the stored one. Never raises: the update check
    reports the outcome; `etch upgrade status` / `etch doctor` apply the cached list to the running Altium."""
    from . import etch_compat
    if not release.compat or not release.compat_signature:
        return {"status": "absent"}
    _, override = feed_url(env)
    try:
        key = load_public_key()
        expected = _asset_digest(release.compat)
        with opener(_asset_url(release.compat_signature), "application/octet-stream", override) as response:
            signature = decode_signature(_read_limited(response, MAX_SIGNATURE_BYTES, "the .sig file"))
        with opener(_asset_url(release.compat), "application/octet-stream", override) as response:
            data = _read_limited(response, etch_compat.MAX_LIST_BYTES, "the maintainer list")
        if hashlib.sha256(data).hexdigest() != expected:
            raise UpdateError("UPDATE_DIGEST_MISMATCH", "the maintainer list differs from the digest GitHub reports")
        return {"status": "cached", **etch_compat.accept_list(data, signature, key, env=env)}
    except (UpdateError, etch_compat.CompatError) as exc:
        return {"status": "refused", "code": exc.code, "message": str(exc)}
    except (urllib.error.URLError, OSError) as exc:
        return {"status": "failed", "message": network_reason(exc)}


def refresh_bindings(release: Release, env: Mapping[str, str] | None = None,
                     opener: Opener = default_opener) -> dict[str, Any]:
    """Fetch the release's signed binding update (build-specific data for Altium builds this etch does not embed),
    check the GitHub digest and the Ed25519 signature and cache it when its serial is higher than the stored one.
    Never raises; `etch upgrade status` / `etch doctor` hand the cached update to the plugin, which verifies it again."""
    from . import etch_native_bindings as bindings
    if not release.bindings or not release.bindings_signature:
        return {"status": "absent"}
    _, override = feed_url(env)
    try:
        key = load_public_key()
        expected = _asset_digest(release.bindings)
        with opener(_asset_url(release.bindings_signature), "application/octet-stream", override) as response:
            signature = decode_signature(_read_limited(response, MAX_SIGNATURE_BYTES, "the .sig file"))
        with opener(_asset_url(release.bindings), "application/octet-stream", override) as response:
            data = _read_limited(response, bindings.MAX_BYTES, "the binding update")
        if hashlib.sha256(data).hexdigest() != expected:
            raise UpdateError("UPDATE_DIGEST_MISMATCH", "the binding update differs from the digest GitHub reports")
        return bindings.accept(data, signature, key, env=env)
    except (UpdateError, bindings.BindingsError) as exc:
        return {"status": "refused", "code": exc.code, "message": str(exc)}
    except (urllib.error.URLError, OSError) as exc:
        return {"status": "failed", "message": network_reason(exc)}


# --------------------------------------------------------------------------- the installed etch

def installer_app_dir(executable: str | None = None) -> Path | None:
    """``C:\\Program Files\\etch`` when this etch runs from the Windows installer's bundled Python, else None."""
    if not etch_platform.is_windows():
        return None
    app = Path(executable or sys.executable).resolve().parent.parent
    if (app / "installer-inputs.json").is_file() and (app / "bin" / "etch.cmd").is_file():
        return app
    return None


def require_installer_app_dir() -> Path:
    app = installer_app_dir()
    if app is None:
        raise UpdateError("UPDATE_NOT_INSTALLER", "automatic updates install only an etch installed with the Windows "
                          "installer; this etch is a Python package install",
                          f"upgrade it like you installed it (pip / the release wheel), see {RELEASES_PAGE}")
    return app


def load_public_key(text: str | None = None) -> bytes:
    """The shipped Ed25519 update key. Refuses while the file still holds the placeholder."""
    if text is None:
        try:
            text = etch_resources.path(KEY_RESOURCE).read_text(encoding="utf-8")
        except (OSError, KeyError) as exc:
            raise UpdateError("UPDATE_KEY_MISSING", f"the update signing key is missing: {exc}",
                              "reinstall etch") from None
    if KEY_PLACEHOLDER_MARK in text:
        raise UpdateError("UPDATE_KEY_PLACEHOLDER", "this etch build carries no update signing key (placeholder), so "
                          "it installs no updates", f"download the new installer from {RELEASES_PAGE}")
    try:
        return ed25519_verify.public_key_from_pem(text)
    except ValueError as exc:
        raise UpdateError("UPDATE_KEY_INVALID", f"the shipped update signing key is unusable: {exc}",
                          "reinstall etch") from None


def previous_choices(reader: Callable[[str], str | None] | None = None) -> dict[str, str]:
    """The MCP / skills choices of the previous install, as Inno Setup stored them in the uninstall key."""
    if reader is None:
        reader = _read_uninstall_value
    choices = {}
    for name, switch in (("Mcp", "MCP"), ("Skills", "SKILLS")):
        value = reader(f"Inno Setup CodeFile: {name}")
        if value in ("0", "1"):
            choices[switch] = value
    return choices


def _read_uninstall_value(name: str) -> str | None:
    if not etch_platform.is_windows():
        return None
    import winreg  # type: ignore[import-not-found]
    try:
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, UNINSTALL_KEY, 0,
                            winreg.KEY_READ | getattr(winreg, "KEY_WOW64_64KEY", 0)) as key:
            value, _ = winreg.QueryValueEx(key, name)
    except OSError:
        return None
    return str(value)


def installer_arguments(log_path: Path | str, choices: Mapping[str, str], auto: bool) -> list[str]:
    """Silent upgrade with the previous choices. No /ACCESS= (a silent upgrade keeps the agent access mode set now)
    and no /RUNTIMEUSER= (etch setup chooses the runtime user as before)."""
    arguments = ["/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", f'/LOG="{log_path}"']
    arguments += [f"/{switch}={choices[switch]}" for switch in ("MCP", "SKILLS") if switch in choices]
    arguments.append(f"/AUTOUPDATE={1 if auto else 0}")
    return arguments


# --------------------------------------------------------------------------- download and verification

def private_download_dir(env: Mapping[str, str] | None = None) -> Path:
    """A fresh folder in the user's own profile (``%LOCALAPPDATA%``: the user, SYSTEM and Administrators only;
    on POSIX mode 0700). The installer never runs from a folder another user can write."""
    root = update_dir(env) / "downloads"
    root.mkdir(parents=True, exist_ok=True)
    return Path(tempfile.mkdtemp(prefix="etch-update-", dir=root))


def sweep_downloads(env: Mapping[str, str] | None = None, *, now: float | None = None,
                    min_age: float = STALE_DOWNLOAD_AGE) -> list[str]:
    """Remove ``downloads\\etch-update-*`` folders left by earlier runs (a helper that never started, a delete that
    failed). Skipped: folders younger than ``min_age`` (a download or hand-off in progress) and folders whose helper
    still runs (it holds ``helper.started`` open without delete sharing, so deleting that file fails on Windows).
    Returns the names removed."""
    now = time.time() if now is None else now
    root = update_dir(env) / "downloads"
    removed = []
    try:
        folders = sorted(root.glob("etch-update-*"))
    except OSError:
        return removed
    for folder in folders:
        try:
            if not folder.is_dir() or now - folder.stat().st_mtime < min_age:
                continue
            (folder / HELPER_MARKER).unlink(missing_ok=True)
        except OSError:
            continue                                     # a running helper holds its marker: leave the folder
        shutil.rmtree(folder, ignore_errors=True)
        if not folder.exists():
            removed.append(folder.name)
    return removed


def _asset_digest(asset: Mapping[str, Any]) -> str:
    match = _DIGEST.match(str(asset.get("digest") or ""))
    if not match:
        raise UpdateError("UPDATE_DIGEST_MISSING", f"GitHub reports no sha256 digest for {asset.get('name')}; "
                          "nothing was installed")
    return match.group(1)


def _asset_url(asset: Mapping[str, Any]) -> str:
    url = str(asset.get("browser_download_url") or "")
    if not url:
        raise UpdateError("UPDATE_ASSET_MISSING", f"{asset.get('name')} has no download URL")
    return url


def decode_signature(data: bytes) -> bytes:
    """The ``.sig`` asset: base64 (one line) of the raw 64-byte Ed25519 signature."""
    try:
        raw = base64.b64decode(b"".join(data.split()), validate=True)
    except (binascii.Error, ValueError):
        raw = b""
    if len(raw) != ed25519_verify.SIGNATURE_BYTES:
        raise UpdateError("UPDATE_SIGNATURE_INVALID", "the .sig file is not a base64 Ed25519 signature; nothing was "
                          "installed")
    return raw


def file_sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _file_chunks(path: Path):
    with path.open("rb") as handle:
        yield from iter(lambda: handle.read(1 << 20), b"")


def download_verified(release: Release, key: bytes, folder: Path, *, env: Mapping[str, str] | None = None,
                      opener: Opener = default_opener) -> tuple[Path, str]:
    """Download the installer into ``folder`` and return (path, sha256) only when its digest equals the one GitHub
    reports AND its Ed25519 signature verifies with ``key``. On any refusal the file is deleted."""
    _, override = feed_url(env)
    installer, signature_asset = release.installer, release.signature
    if not installer:
        raise UpdateError("UPDATE_ASSET_MISSING", f"release v{release.version} has no "
                          f"{INSTALLER_PATTERN.format(version=release.version)}")
    if not signature_asset:
        raise UpdateError("UPDATE_SIGNATURE_MISSING", f"release v{release.version} has no {installer.get('name')}"
                          f"{SIGNATURE_SUFFIX}; nothing was installed")
    expected = _asset_digest(installer)
    size = int(installer.get("size") or 0)
    if not 0 < size <= MAX_INSTALLER_BYTES:
        raise UpdateError("UPDATE_DOWNLOAD_TOO_LARGE", f"{installer.get('name')} reports size {size}")
    try:
        with opener(_asset_url(signature_asset), "application/octet-stream", override) as response:
            signature = decode_signature(_read_limited(response, MAX_SIGNATURE_BYTES, "the .sig file"))
    except (urllib.error.URLError, OSError) as exc:
        raise UpdateError("UPDATE_DOWNLOAD_FAILED",
                          f"could not download the .sig file: {network_reason(exc)}") from None
    name = Path(str(installer.get("name"))).name
    target = folder / name
    digest, written = hashlib.sha256(), 0
    try:
        with opener(_asset_url(installer), "application/octet-stream", override) as response, target.open("xb") as out:
            for chunk in iter(lambda: response.read(1 << 20), b""):
                written += len(chunk)
                if written > size:
                    raise UpdateError("UPDATE_DIGEST_MISMATCH", f"{name} is larger than the {size} bytes GitHub "
                                      "reports; nothing was installed")
                digest.update(chunk)
                out.write(chunk)
        if digest.hexdigest() != expected:
            raise UpdateError("UPDATE_DIGEST_MISMATCH", f"the sha256 of the downloaded {name} ({digest.hexdigest()}) "
                              f"differs from the digest GitHub reports ({expected}); nothing was installed")
        if not ed25519_verify.verify_chunks(key, _file_chunks(target), signature):
            raise UpdateError("UPDATE_SIGNATURE_INVALID", f"the Ed25519 signature of {name} does not verify with the "
                              "update key shipped in this etch; nothing was installed",
                              "report it: https://github.com/" + REPOSITORY + "/security")
    except (urllib.error.URLError, OSError) as exc:
        target.unlink(missing_ok=True)
        raise UpdateError("UPDATE_DOWNLOAD_FAILED", f"could not download {name}: {network_reason(exc)}; nothing was "
                          "installed") from None
    except BaseException:
        target.unlink(missing_ok=True)
        raise
    return target, expected


# --------------------------------------------------------------------------- hand-off to the installer

def _no_window() -> int:
    return getattr(subprocess, "CREATE_NO_WINDOW", 0)


def helper_creation_flags() -> int:
    """No console window, its own process group, so the helper outlives this process. Never ``DETACHED_PROCESS``:
    Windows PowerShell 5.1 started without a console exits at once with code 0 and runs nothing."""
    return CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP if etch_platform.is_windows() else 0


def wait_for_helper(process: Any, marker: Path, *, timeout: float = HELPER_START_TIMEOUT,
                    sleep: Callable[[float], None] = time.sleep, clock: Callable[[], float] = time.monotonic) -> bool:
    """True once the helper wrote its marker, or is still running when ``timeout`` ends (a slow start). False when it
    exited without writing the marker."""
    deadline = clock() + timeout
    while True:
        if marker.is_file():
            return True
        poll = getattr(process, "poll", None)
        if poll is not None and poll() is not None:
            return marker.is_file()
        if clock() >= deadline:
            return poll is not None
        sleep(0.2)


def start_install(installer: Path, sha256: str, version: str, *, app: Path, env: Mapping[str, str] | None = None,
                  popen: Callable[..., Any] = subprocess.Popen, start_timeout: float = HELPER_START_TIMEOUT
                  ) -> dict[str, Any]:
    """Start the helper that waits for Altium to close, runs the installer and reports the result. It is copied next
    to the download (outside the etch folder that the installer swaps); this process should exit right after.
    Raises ``UPDATE_INSTALL_NOT_STARTED`` when the helper does not come up."""
    state = load_state(env)
    folder = installer.parent
    script = folder / Path(RUN_SCRIPT).name
    shutil.copyfile(etch_resources.path(RUN_SCRIPT), script)
    log = update_dir(env) / "last-install.log"
    result = update_dir(env) / "last-install.json"
    arguments = installer_arguments(log, previous_choices(), auto_enabled(state))
    run_input = folder / "run.json"
    run_input.write_text(json.dumps({"installer": str(installer), "sha256": sha256, "arguments": " ".join(arguments),
                                     "app": str(app), "version": version, "result_path": str(result),
                                     "log_path": str(log), "wait_pid": os.getpid()}), encoding="utf-8")
    command = [etch_platform.powershell_executable(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
               "-WindowStyle", "Hidden", "-File", str(script), "-InputPath", str(run_input)]
    not_started = ("the update helper (Windows PowerShell) did not start, so nothing was installed",
                   f"run `etch update install` again; if it repeats, download the installer from {RELEASES_PAGE}")
    try:
        # The working directory is the downloads folder, NOT the download itself: Windows refuses to remove a folder
        # that is a running process's working directory, so the helper could never delete its own download.
        process = popen(command, cwd=str(folder.parent), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL, close_fds=True, creationflags=helper_creation_flags())
    except OSError as exc:
        raise UpdateError("UPDATE_INSTALL_NOT_STARTED", f"{not_started[0]}: {exc}", not_started[1]) from None
    if not wait_for_helper(process, folder / HELPER_MARKER, timeout=start_timeout):
        code = getattr(process, "returncode", None)
        raise UpdateError("UPDATE_INSTALL_NOT_STARTED",
                          f"{not_started[0]} (it exited with code {code} before its first step)", not_started[1])
    return {"version": version, "installer": str(installer), "sha256": sha256, "signature": "verified",
            "arguments": arguments, "log": str(log), "result": str(result)}


def install(*, env: Mapping[str, str] | None = None, opener: Opener = default_opener,
            confirm: Callable[[Release], bool] | None = None, popen: Callable[..., Any] = subprocess.Popen,
            release: Release | None = None) -> dict[str, Any]:
    """Verify and hand off the newest release. Refuses before any download on a non-installer install or while the
    shipped key is the placeholder."""
    app = require_installer_app_dir()
    key = load_public_key()
    if release is None:
        release = fetch_latest(env, opener)
    if release is None or not is_newer(release.version, current_version()):
        return {"installed": False, "current": current_version(), "latest": release.version if release else None,
                "message": "etch is up to date"}
    if confirm is not None and not confirm(release):
        return {"installed": False, "current": current_version(), "latest": release.version, "message": "cancelled"}
    folder = private_download_dir(env)
    try:
        path, sha256 = download_verified(release, key, folder, env=env, opener=opener)
        started = start_install(path, sha256, release.version, app=app, env=env, popen=popen)
    except BaseException:
        shutil.rmtree(folder, ignore_errors=True)
        raise
    state = load_state(env)
    state.update(remind_after=None, last_install_started=time.time(), last_install_version=release.version)
    save_state(state, env)
    return {"installed": "started", "current": current_version(), "latest": release.version} | started


# --------------------------------------------------------------------------- the daily task

def task_name(env: Mapping[str, str] | None = None) -> str:
    env = os.environ if env is None else env
    user = re.sub(r"[^A-Za-z0-9._ -]", "_", env.get("USERNAME") or "user")
    return f"{TASK_PREFIX} ({user})"


def task_xml(pythonw: str, user_id: str) -> str:
    """Daily (random 4 h delay) and at logon (10 min delay), as the user, without elevation, no console window."""
    return f"""<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>etch</Author>
    <Description>Checks once a day whether a newer etch release exists and asks before installing it. Turn it off with: etch update auto off</Description>
  </RegistrationInfo>
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>2026-01-01T10:00:00</StartBoundary>
      <RandomDelay>PT4H</RandomDelay>
      <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
    </CalendarTrigger>
    <LogonTrigger>
      <UserId>{xml_escape(user_id)}</UserId>
      <Delay>PT10M</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{xml_escape(user_id)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>
    <ExecutionTimeLimit>PT12H</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{xml_escape(pythonw)}</Command>
      <Arguments>{xml_escape(TASK_ARGUMENTS)}</Arguments>
    </Exec>
  </Actions>
</Task>
"""


def _schtasks() -> str:
    return str(Path(os.environ.get("SystemRoot") or r"C:\Windows") / "System32" / "schtasks.exe")


_SID = re.compile(r"^S-1-\d+(-\d+)+$")


def current_user_sid(run: Callable[..., Any] = subprocess.run) -> str:
    """The SID of the account this process runs as, from its token (``whoami /user``). Not ``USERDOMAIN``: over an
    OpenSSH logon that is ``WORKGROUP``, which Task Scheduler cannot map to the account."""
    whoami = Path(os.environ.get("SystemRoot") or r"C:\Windows") / "System32" / "whoami.exe"
    try:
        done = run([str(whoami), "/user", "/fo", "csv", "/nh"], capture_output=True, text=True,
                   creationflags=_no_window())
        rows = [row for row in csv.reader((done.stdout or "").splitlines()) if row]
    except (OSError, csv.Error) as exc:
        raise UpdateError("UPDATE_TASK_FAILED", f"could not read the current account's SID: {exc}") from None
    sid = rows[0][-1].strip() if rows else ""
    if done.returncode != 0 or not _SID.match(sid):
        raise UpdateError("UPDATE_TASK_FAILED", "could not read the current account's SID (whoami /user: "
                          f"{(done.stderr or done.stdout or '').strip() or done.returncode})")
    return sid


def set_auto(enabled: bool, *, forget: bool = False, env: Mapping[str, str] | None = None,
             run: Callable[..., Any] = subprocess.run) -> dict[str, Any]:
    """``etch update auto on|off``: the per-user task and the ``auto`` flag. ``forget`` (uninstall) also deletes the
    updater's state and downloads of this account."""
    env = os.environ if env is None else env
    name, task = task_name(env), "unchanged"
    if enabled:
        app = require_installer_app_dir()
        pythonw = app / "python" / "pythonw.exe"
        user_id = current_user_sid(run)
        with tempfile.TemporaryDirectory() as scratch:
            xml_file = Path(scratch) / "task.xml"
            xml_file.write_text(task_xml(str(pythonw), user_id), encoding="utf-16")
            done = run([_schtasks(), "/Create", "/TN", name, "/XML", str(xml_file), "/F"], capture_output=True,
                       text=True, creationflags=_no_window())
        if done.returncode != 0:
            raise UpdateError("UPDATE_TASK_FAILED", f"could not create the scheduled task {name!r}: "
                              f"{(done.stderr or done.stdout or '').strip()}")
        task = "created"
    elif etch_platform.is_windows():
        done = run([_schtasks(), "/Delete", "/TN", name, "/F"], capture_output=True, text=True,
                   creationflags=_no_window())
        task = "deleted" if done.returncode == 0 else "absent"
    if forget:
        shutil.rmtree(update_dir(env), ignore_errors=True)
        return {"auto": False, "task": task, "task_name": name, "state": "removed"}
    state = load_state(env)
    state["auto"] = enabled
    if enabled:
        state.pop("last_auto_check", None)      # turning it on checks at the next run
    save_state(state, env)
    return {"auto": enabled, "task": task, "task_name": name}


def auto_status(env: Mapping[str, str] | None = None, run: Callable[..., Any] = subprocess.run) -> dict[str, Any]:
    state = load_state(env)
    result: dict[str, Any] = {"auto": auto_enabled(state), "managed_install": installer_app_dir() is not None,
                              "last_check": state.get("last_check"), "latest": state.get("latest"),
                              "skipped": state.get("skipped"), "remind_after": state.get("remind_after"),
                              "last_error": state.get("last_error")}
    if etch_platform.is_windows():
        name = task_name(env)
        done = run([_schtasks(), "/Query", "/TN", name], capture_output=True, text=True, creationflags=_no_window())
        result.update(task_name=name, task_present=done.returncode == 0)
    return result


def skip(version: str, env: Mapping[str, str] | None = None) -> dict[str, Any]:
    parsed = parse_version(version)
    if parsed is None:
        raise UpdateError("UPDATE_BAD_VERSION", f"{version!r} is not a version X.Y.Z")
    state = load_state(env)
    state["skipped"] = format_version(parsed)
    save_state(state, env)
    return {"skipped": state["skipped"]}


# --------------------------------------------------------------------------- the background run (pythonw)

def _message(text: str, *, error: bool = False) -> None:
    if not etch_platform.is_windows():
        return
    import ctypes
    flags = 0x10 if error else 0x40                             # MB_ICONERROR / MB_ICONINFORMATION
    ctypes.windll.user32.MessageBoxW(None, text, "etch update", flags | 0x10000)  # MB_SETFOREGROUND


def prompt(release: Release, env: Mapping[str, str] | None = None,
           run: Callable[..., Any] = subprocess.run) -> str:
    """Show the release notes window; returns install, later or skip (closing the window counts as later)."""
    with tempfile.TemporaryDirectory(dir=_ensure(update_dir(env))) as scratch:
        data = Path(scratch) / "prompt.json"
        data.write_text(json.dumps({"current": current_version(), "latest": release.version, "url": release.url,
                                    "notes": plain_notes(release.notes)}), encoding="utf-8")
        done = run([etch_platform.powershell_executable(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-WindowStyle", "Hidden", "-File", str(etch_resources.path(PROMPT_SCRIPT)), "-InputPath", str(data)],
                   capture_output=True, text=True, creationflags=_no_window())
    choice = (done.stdout or "").strip().splitlines()[-1:] or ["later"]
    return choice[0] if choice[0] in ("install", "later", "skip") else "later"


def _ensure(folder: Path) -> Path:
    folder.mkdir(parents=True, exist_ok=True)
    return folder


def background(env: Mapping[str, str] | None = None, opener: Opener = default_opener, now: float | None = None,
               ask: Callable[[Release], str] | None = None,
               installer: Callable[..., dict[str, Any]] | None = None) -> str:
    """The scheduled run: at most one check a day, a prompt only when there is something to install. Returns what
    happened (for tests and the log); never raises."""
    now = time.time() if now is None else now
    state = load_state(env)
    if not auto_enabled(state):
        return "off"
    if now - float(state.get("last_auto_check") or 0) < CHECK_INTERVAL:
        return "not-due"
    lock_path = _ensure(update_dir(env)) / "background.lock"
    with open(lock_path, "a+b") as handle:
        try:
            etch_platform.lock_file(handle, blocking=False)
        except OSError:
            return "busy"
        try:
            try:
                release = _check(env, opener, now, True)[1]
            except UpdateError:
                return "check-failed"
            state = load_state(env)
            if not should_prompt(release, state, now):
                return "nothing"
            assert release is not None
            choice = (ask or (lambda item: prompt(item, env)))(release)
            if choice == "skip":
                state["skipped"] = release.version
                save_state(state, env)
                return "skip"
            if choice != "install":
                state["remind_after"] = now + REMIND_DELAY
                save_state(state, env)
                return "later"
            try:
                (installer or install)(env=env, opener=opener, release=release)
            except UpdateError as exc:
                state = load_state(env)
                state["last_error"] = f"{exc.code}: {exc}"
                save_state(state, env)
                _message(f"etch could not install v{release.version}.\n\n{exc.code}: {exc}\n\n{exc.hint}".rstrip(),
                         error=True)
                return "install-refused"
            except Exception as exc:                                    # unexpected: tell the user who clicked
                _message(f"etch could not install v{release.version}: {exc}", error=True)
                raise
            return "install"
        finally:
            etch_platform.unlock_file(handle)


# --------------------------------------------------------------------------- doctor and CLI

def task_present(env: Mapping[str, str] | None = None, run: Callable[..., Any] = subprocess.run) -> bool | None:
    """Whether this account's update task exists; None off Windows or when schtasks cannot run."""
    if not etch_platform.is_windows():
        return None
    try:
        done = run([_schtasks(), "/Query", "/TN", task_name(env)], capture_output=True, text=True,
                   creationflags=_no_window())
    except OSError:
        return None
    return done.returncode == 0


def doctor_row(env: Mapping[str, str] | None = None,
               run: Callable[..., Any] = subprocess.run) -> tuple[str, str, str, str]:
    """`etch doctor` row (no network): auto-update on/off, last check, a newer version found by it. "auto on" only
    with the scheduled task in place."""
    state = load_state(env)
    last = state.get("last_check")
    when = time.strftime("%Y-%m-%d %H:%M", time.localtime(float(last))) if last else "never"
    latest = state.get("latest")
    found = f"v{latest} available" if latest and is_newer(str(latest), current_version()) else "up to date"
    if installer_app_dir() is None:
        return ("ok", "update", f"package install: `etch update check` reports new releases (last check {when}; "
                f"{found})", "")
    try:
        load_public_key()
        key_problem = ""
    except UpdateError as exc:
        key_problem = exc.code
    auto = auto_enabled(state)
    missing = auto and task_present(env, run) is False
    mode = "on, but the scheduled task is missing" if missing else "on" if auto else "off"
    detail = f"auto {mode}; last check {when}; {found}"
    if state.get("last_error"):
        detail += f"; last error {state['last_error']}"
    if key_problem:
        return ("warn", "update", detail + f"; {key_problem}", f"this build installs no updates; download new "
                f"releases from {RELEASES_PAGE}")
    if missing:
        return ("warn", "update", detail, "`etch update auto on` (creates the daily check task for this account)")
    hint = "`etch update install`" if found != "up to date" else ("" if auto_enabled(state) else "`etch update auto on`")
    return ("ok", "update", detail, hint)


def run_cli(args: Any, *, emit: Callable[[Any], None], ask: Callable[[str], str]) -> int:
    """``etch update check|install|auto|skip``. Returns the exit code; UpdateError is the caller's."""
    action = args.update_action
    if action == "check" and getattr(args, "background", False):
        try:
            background()
        except Exception:                       # pythonw: nowhere to print; the state file keeps the last error
            return 1
        return 0
    if action == "check":
        result = check()
        if args.json:
            emit(result)
            return 0
        if result["available"]:
            how = ("`etch update install`" if result["managed_install"]
                   else f"upgrade the package (pip / the release wheel): {result.get('url')}")
            print(f"etch v{result['latest']} is available (you have v{result['current']}): {how}")
        else:
            print(f"etch v{result['current']} is up to date (newest release: "
                  f"{'v' + result['latest'] if result['latest'] else 'none found'})")
        compat = result.get("altium_compat") or {}
        if compat.get("status") == "cached":
            print(f"maintainer list of known-good Altium builds: serial {compat['serial']} "
                  "(`etch upgrade status` shows what it qualifies on your Altium)")
        elif compat.get("status") in ("refused", "failed"):
            print(f"maintainer list of known-good Altium builds not used: {compat.get('message')}")
        bindings = result.get("native_bindings") or {}
        if bindings.get("status") == "cached":
            print(f"signed binding update: serial {bindings['serial']} (handed to the plugin by `etch upgrade status`)")
        elif bindings.get("status") in ("refused", "failed"):
            print(f"signed binding update not used: {bindings.get('message')}")
        return 0
    if action == "bindings":
        from . import etch_native_bindings as bindings
        if not args.version:
            raise UpdateError("NATIVE_BINDINGS_FILE_REQUIRED", "give the downloaded etch-native-bindings.json "
                              "(its .sig next to it)")
        try:
            result = bindings.install_file(Path(args.version).expanduser())
        except bindings.BindingsError as exc:
            raise UpdateError(exc.code, str(exc)) from None
        emit(result) if args.json else print(f"signed binding update serial {result['serial']}: {result['status']}")
        return 0
    if action == "install":
        def confirm(release: Release) -> bool:
            if args.yes:
                return True
            print(f"etch v{release.version} is available (you have v{current_version()}): {release.url}")
            return ask(f"Download, verify and install etch v{release.version}? [y/N] ").strip().lower() in ("y", "yes")
        result = install(confirm=confirm)
        if args.json:
            emit(result)
        elif result.get("installed") == "started":
            print(f"etch v{result['latest']}: digest and signature verified. The installer starts in its own window "
                  "(Windows asks for administrator rights); it waits until Altium Designer is closed and reports the "
                  f"result. Log: {result['log']}")
        else:
            print(result["message"])
        return 0
    if action == "skip":
        if not args.version:
            raise UpdateError("UPDATE_BAD_VERSION", "name the version to skip: etch update skip X.Y.Z")
        emit(skip(args.version))
        return 0
    if action == "auto":
        mode = args.version or "status"
        if mode == "status":
            emit(auto_status())
            return 0
        if mode not in ("on", "off"):
            raise UpdateError("UPDATE_BAD_ARGUMENT", "etch update auto on|off|status")
        if mode == "on" and getattr(args, "forget", False):
            raise UpdateError("UPDATE_BAD_ARGUMENT", "--forget goes with `etch update auto off`")
        emit(set_auto(mode == "on", forget=getattr(args, "forget", False)))
        return 0
    raise UpdateError("UPDATE_BAD_ARGUMENT", f"unknown update action {action!r}")
