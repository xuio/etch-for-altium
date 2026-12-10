"""Detect Altium dialogs that block host jobs, report them, and dismiss one only on explicit request.

Fail fast: a dialog the host latched is not admitted in its context, so by default etch only reports it
(``etch dialog dismiss`` closes it by hand; ``ETCH_AUTO_DISMISS_DIALOGS=1`` restores automatic dismissal).

The host's dialog guard latches ("operator-attention") when an unknown modal dialog appears and
refuses new jobs until it is gone. :class:`DialogWatch` checks the guard while etch waits for a job
(and when a submit is refused), and dismisses the dialog through the plugin API action
``system.dialog.dismiss`` (``POST /v1/dialog-policy/dismiss``, authenticated and signed): the plugin
runs its own shipped ``dismiss-altium-dialog.ps1`` in a separate helper process in Altium's desktop
session, which screenshots the exact process-owned dialog and posts only WM_CLOSE. It never
invokes buttons, sends keyboard/mouse input, or follows another dialog. Both local and remote mode
use the API (one path, no ssh, no scheduled task, nothing copied). Only a plugin too old to have the
route falls back to the previous helper path: run locally (local mode) or, for developers with a
configured ssh target, over ssh. Denied account/license forms are left to the in-process deny/cancel
policy and their latch is never cleared here. Recovery does not authorize or verify the failed action.
Screenshots land in ``<state_dir>/dialogs/``. ``ETCH_AUTO_DISMISS_DIALOGS``: unset = report only (default),
``1`` = dismiss automatically, ``0`` = neither watch nor report.
"""
from __future__ import annotations

import base64
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from datetime import datetime
from pathlib import Path
from typing import Any, Callable

from . import etch_platform, etch_resources, etch_site

TOOL_ROOT = Path(__file__).resolve().parents[2]
SCRIPTS = ("dismiss-altium-dialog.ps1", "dismiss-altium-dialog.vbs")
REMOTE_DIR = "C:/Etch/incoming/etch-dialog"
TASK = "etch-dismiss-dialog"
API_ACTION = "system.dialog.dismiss"
API_ROUTE = "/v1/dialog-policy/dismiss"
API_TIMEOUT_S = 30
DENIED_DIALOG = re.compile(r"license|licensing|sign[\s_-]*in|signin|account|altium[\s_-]*365|enterprise[\s_-]*login|workspace[\s_-]*(login|sign)", re.I)
# Recovery-only classes whose blocking window has NO title and may be closed by exact class alone (WM_CLOSE, same
# helper). Same list as DialogRecovery.UntitledClasses and dismiss-altium-dialog.ps1 (tests pin all three).
# TGoldenHintForm: Altium's benign hint popup, no controls; latched par2 as incident e8748067 (2026-12-10).
UNTITLED_RECOVERY_CLASSES = frozenset({"TGoldenHintForm"})


def enabled() -> bool:
    """The guard is watched (and reported) unless ``ETCH_AUTO_DISMISS_DIALOGS`` is 0/false/no."""
    return os.environ.get("ETCH_AUTO_DISMISS_DIALOGS", "") not in ("0", "false", "no")


def auto_dismiss() -> bool:
    """Automatic dismissal is opt-in (``ETCH_AUTO_DISMISS_DIALOGS=1``); the default only reports (fail fast)."""
    return os.environ.get("ETCH_AUTO_DISMISS_DIALOGS", "") in ("1", "true", "yes")


def _ssh_target() -> str:
    """ETCH_HOST_SSH > config host_ssh > site file host_ssh; raises ValueError when none is set."""
    return etch_site.host_ssh_target()


def _local() -> bool:
    from . import etch_daily
    return etch_daily.is_local_mode()


def _ssh(command: str, timeout: float = 90) -> str:
    """Run a PowerShell command on the host: over a developer ssh target or on this machine (local mode)."""
    if _local():
        return (etch_platform.run_powershell(command, timeout=timeout).stdout or "").strip()
    etch_platform.require_tool("ssh", "reach the host desktop")
    done = subprocess.run(["ssh", "-o", "BatchMode=yes", _ssh_target(), command], capture_output=True, text=True, timeout=timeout)
    return done.stdout.strip()


def _host_file(spec: str) -> str | None:
    """The host-side path of an scp spec ``user@host:C:/...`` (None for a client-side path)."""
    match = re.match(r"^[^\\/:]+@[^:]+:(.+)$", spec)
    return match.group(1) if match else None


def _scp(source: str, destination: str) -> bool:
    if _local():                      # same machine: a plain copy (host specs carry a dummy "local@host:")
        try:
            shutil.copyfile(_host_file(source) or source, _host_file(destination) or destination)
            return True
        except OSError:
            return False
    return subprocess.run(["scp", "-q", source, destination], capture_output=True, timeout=90).returncode == 0


def health(bridge: Any) -> dict:
    return bridge._request("GET", "/v1/dialog-policy")


def _target(incident: dict) -> dict:
    target = {"title": incident.get("dialogTitle") or "", "class": incident.get("dialogClass") or ""}
    title_ok = (target["class"] in UNTITLED_RECOVERY_CLASSES if target["title"] == ""
                else bool(target["title"].strip()))
    if (not title_ok or not target["class"] or target["class"] in ("TDocumentForm", "TApplication")
            or DENIED_DIALOG.search(target["class"] + "\n" + target["title"])):
        raise ValueError("DIALOG_RECOVERY_TARGET_INVALID_OR_DENIED: no input or latch clear")
    return target


def _route_missing(error: Exception) -> bool:
    payload = getattr(error, "payload", None) or {}
    code = (payload.get("error") or {}).get("code") if isinstance(payload, dict) else None
    return getattr(error, "status", None) == 404 and code == "ROUTE_NOT_FOUND"


def _legacy_available() -> bool:
    """The pre-API helper path: local mode, or a developer ssh target (never required from users)."""
    if _local():
        return True
    try:
        _ssh_target()
        return True
    except ValueError:
        return False


def dismiss(bridge: Any, incident: dict, state_dir: Path) -> dict:
    """Close only the incident's exact owned window; never acknowledge or follow re-prompts."""
    target = _target(incident)
    try:
        return _dismiss_api(bridge, target, incident, state_dir)
    except Exception as error:
        if not (_route_missing(error) and _legacy_available()):
            raise
    return _dismiss_legacy(bridge, target, incident, state_dir)


def _dismiss_api(bridge: Any, target: dict, incident: dict, state_dir: Path) -> dict:
    """``system.dialog.dismiss``: the plugin runs its shipped helper on its own machine (no ssh, no copy)."""
    params = {"title": target["title"], "class": target["class"], "timeout_s": API_TIMEOUT_S}
    reply = bridge._request("POST", API_ROUTE, {"action": API_ACTION, "params": params},
                            sign_action=API_ACTION, sign_params=params, timeout=API_TIMEOUT_S + 30)
    folder = state_dir / "dialogs"
    folder.mkdir(parents=True, exist_ok=True)
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    screenshots = []
    for key, suffix in (("screen_png_base64", "screen"), ("dialog_png_base64", "dialog")):
        data = (reply.get("screenshots") or {}).get(key)
        if isinstance(data, str) and data:
            local = folder / f"{stamp}-{suffix}.png"
            local.write_bytes(base64.b64decode(data))
            screenshots.append(str(local))
    result = str(reply.get("result") or "")
    cleared = _clear_when_gone(bridge, result)
    return {"title": target["title"], "class": target["class"], "observed_utc": incident.get("observedUtc"),
            "results": [result], "screenshots": screenshots, "cleared": cleared,
            "process_id": reply.get("process_id"), "via": "api",
            "authority": "recovery-only exact process/class/title WM_CLOSE; no buttons or global input"}


def _clear_when_gone(bridge: Any, result: str) -> bool:
    gone = result.startswith("found=0") or "closed=True" in result
    for _ in range(5 if gone else 0):                         # clear the latch only once the window is gone
        try:
            bridge._request("POST", "/v1/dialog-policy/clear", {})
        except Exception:
            pass
        time.sleep(2)
        if health(bridge).get("status") == "ready":
            return True
    return False


def _dismiss_legacy(bridge: Any, target: dict, incident: dict, state_dir: Path) -> dict:
    """Plugins without the API route: copy + scheduled task, locally or over a developer ssh target."""
    host_health = bridge._request("GET", "/v1/health")  # /ready intentionally returns 503 during a blocking modal
    process_id = host_health.get("process_id")
    if not isinstance(process_id, int) or isinstance(process_id, bool) or process_id <= 0:
        raise ValueError("DIALOG_RECOVERY_PROCESS_ID_REQUIRED: no remote input")
    target["process_id"] = process_id
    remote = "local@localhost" if _local() else _ssh_target()
    _ssh(f"New-Item -ItemType Directory -Force '{REMOTE_DIR}' | Out-Null")
    for name in SCRIPTS:
        _scp(str(etch_resources.path(f"windows/{name}")), f"{remote}:{REMOTE_DIR}/{name}")
    with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False) as handle:
        json.dump(target, handle)
    _scp(handle.name, f"{remote}:{REMOTE_DIR}/dialog-target.json")
    os.unlink(handle.name)
    windows_dir = REMOTE_DIR.replace("/", "\\")
    _ssh(f'schtasks /Create /F /TN {TASK} /TR "wscript.exe {windows_dir}\\dismiss-altium-dialog.vbs" /SC ONCE /ST 00:00 /IT | Out-Null')
    folder = state_dir / "dialogs"
    folder.mkdir(parents=True, exist_ok=True)
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    screenshots = []
    # One episode on the exact HWND only: a replacement modal is a new incident, never driven here.
    try:
        _ssh(f"Remove-Item -ErrorAction SilentlyContinue '{REMOTE_DIR}/dialog-result.txt'; schtasks /Run /TN {TASK} | Out-Null")
        result = ""
        for _ in range(20):                                   # the script needs ~5-10 s
            time.sleep(1.5)
            result = _ssh(f"if (Test-Path '{REMOTE_DIR}/dialog-result.txt') {{ Get-Content '{REMOTE_DIR}/dialog-result.txt' }}")
            if result:
                break
        for name, suffix in (("screen.png", "screen"), ("dialog.png", "dialog")):
            local = folder / f"{stamp}-{suffix}.png"
            if _scp(f"{remote}:{REMOTE_DIR}/{name}", str(local)):
                screenshots.append(str(local))
    finally:
        _ssh(f"schtasks /Delete /F /TN {TASK} | Out-Null")
    cleared = _clear_when_gone(bridge, result)
    return {"title": target["title"], "class": target["class"], "observed_utc": incident.get("observedUtc"),
            "results": [result], "screenshots": screenshots, "cleared": cleared, "process_id": process_id, "via": "legacy",
            "authority": "recovery-only exact process/class/title WM_CLOSE; no buttons or global input"}


class DialogWatch:
    """Bridge ``dialog_handler``: throttled guard check; dismiss a latched dialog once per incident."""

    def __init__(self, state_dir: Path, *, log: Callable[[str], None] | None = None, interval_s: float = 6.0,
                 dismiss: bool | None = None):
        self.bridge: Any = None
        self.dismiss = auto_dismiss() if dismiss is None else dismiss
        self.reported: set[str] = set()
        self.state_dir = state_dir
        self.log = log or (lambda line: print("etch: " + line, file=sys.stderr))
        self.interval_s = interval_s
        self.last_check = 0.0
        self.tries: dict[str, int] = {}
        self.handled: list[dict] = []

    def __call__(self, force: bool = False) -> dict | None:
        if self.bridge is None or (not force and time.monotonic() - self.last_check < self.interval_s):
            return None
        self.last_check = time.monotonic()
        state = health(self.bridge)
        if state.get("status") == "ready":
            return None
        incident = state.get("last_incident") or {}
        key = str(incident.get("receiptPath") or incident.get("observedUtc"))
        if not self.dismiss:
            # Report only: the dialog was not admitted in its context; etch never closes it on its own.
            if key not in self.reported:
                self.reported.add(key)
                self.log(f"Altium dialog '{incident.get('dialogTitle')}' ({incident.get('dialogClass')}) is blocking the host "
                         f"({incident.get('classification') or incident.get('code') or 'latched'}); etch does not close it. "
                         "Close it in Altium, or run `etch dialog dismiss`.")
            return None
        if self.tries.get(key, 0) >= 2:                       # do not loop on a dialog we cannot close
            return None
        self.tries[key] = self.tries.get(key, 0) + 1
        self.log(f"Altium dialog '{incident.get('dialogTitle')}' ({incident.get('dialogClass')}) is blocking the host; dismissing it")
        result = dismiss(self.bridge, incident, self.state_dir)
        self.handled.append(result)
        shots = ", ".join(result["screenshots"]) or "no screenshot"
        self.log(f"dialog '{result['title']}': {'; '.join(r for r in result['results'] if r)[:300]} "
                 f"(guard {'cleared' if result['cleared'] else 'still latched'}; {shots})")
        return result
