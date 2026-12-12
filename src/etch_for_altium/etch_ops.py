"""Operator verbs for daily use: dialog latch, raw action calls, dev deploy and a host selftest."""
from __future__ import annotations

import dataclasses
import hashlib
import io
import json
from datetime import datetime, timezone
from urllib.parse import urlencode, urlsplit
import math
import ntpath
import os
import re
import secrets
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
from pathlib import Path
from typing import Any, Callable

from . import __version__, etch_daily, etch_design, etch_platform, etch_resources, etch_site, managed_bridge
from .managed_bridge import ManagedBridge, ManagedBridgeError

TOOL_ROOT = Path(__file__).resolve().parents[2]
SELFTEST_LIBRARY = "native/managed-plugin/fixtures/provider-pad-mask-seeds.PcbLib"   # etch_resources.SHIPPED
DEV_SOURCES = ("native", "windows", "config", "vendor/nuget", "fixtures/ipc/ad26-template-schema.json",
               "pyproject.toml")   # the plugin build reads its version from it (Directory.Build.props)
HOST_INCOMING = "C:/Etch/incoming"



def warm_up_row(warm: dict) -> tuple[str, str, str, str]:
    """`etch doctor` row for the plugin's engine warm-up at Altium start (/v1/health warm_up)."""
    status = warm.get("status")
    if not warm.get("enabled") or status == "off":
        return ("ok", "warm-up", "engine warm-up at Altium start is off (server.json warmUpAtStart)", "")
    servers = ", ".join(f"{item.get('server')} {item.get('outcome')}" for item in warm.get("servers") or [] if isinstance(item, dict))
    if status == "done":
        return ("ok", "warm-up", f"engines ready after Altium start ({servers})", "")
    if status == "failed":
        return ("warn", "warm-up", f"engine warm-up finished with errors ({servers})",
                "the first job starts the engine itself; check the plugin's engine-warm-up.txt on the host")
    return ("ok", "warm-up", "waits for Altium to be idle after start" if status == "pending" else "starting engines", "")

def dialog(bridge: ManagedBridge, action: str) -> dict:
    """``status`` reads the dialog policy health; ``clear`` resets the hard-stop latch;
    ``dismiss`` closes a blocking Altium dialog on the host desktop and clears the latch."""
    if action == "clear":
        return bridge._request("POST", "/v1/dialog-policy/clear", {})
    if action == "dismiss":
        from . import etch_dialogs
        watch = etch_dialogs.DialogWatch(etch_daily.load_settings().state_dir, log=lambda line: None, dismiss=True)
        watch.bridge = bridge
        result = watch(True)
        return result or {"status": "no blocking dialog"}
    return bridge._request("GET", "/v1/dialog-policy")


def host_ssh_target() -> str:
    """ETCH_HOST_SSH > config host_ssh > site file host_ssh; raises ValueError when none is set."""
    return etch_site.host_ssh_target()


def _run(command: list[str]) -> str:
    result = subprocess.run(command, capture_output=True, text=True)
    output = "\n".join(line for line in (result.stdout + result.stderr).splitlines()
                       if "post-quantum" not in line and "store now" not in line and "openssh.com/pq" not in line)
    if result.returncode != 0:
        tail = output[-4000:]
        # build-plugin.ps1's error/log lines survive the truncation (VM-BUILD-SILENT), bounded like the rest
        head = [line.lstrip() for line in output[:-4000].splitlines()]
        marks = ([line for line in head if line.startswith(_BUILD_ERROR_MARK)][:_BUILD_ERRORS_SHOWN]
                 + [line for line in head if line.startswith(_BUILD_LOG_MARK)][-1:])
        kept = "\n".join(line[:300] for line in marks)
        raise RuntimeError(f"{' '.join(command[:2])} failed ({result.returncode}):\n{kept + chr(10) if kept else ''}{tail}")
    return output


#: Lines windows/build-plugin.ps1 prints (Write-Host, so no caller's capture drops them) when the dotnet build fails.
_BUILD_ERROR_MARK = "ETCH_BUILD_ERROR: "
_BUILD_LOG_MARK = "ETCH_BUILD_LOG: "
_BUILD_ERRORS_SHOWN = 20


def _host_build_failure(output: str) -> str | None:
    """A compact message for a failed host-side plugin build (first compiler errors + the kept log path), or None
    when ``output`` shows no build failure."""
    errors: list[str] = []
    log = ""
    for line in output.splitlines():
        line = line.strip()
        if line.startswith(_BUILD_ERROR_MARK):
            error = line[len(_BUILD_ERROR_MARK):].strip()[:300]
            if error not in errors:
                errors.append(error)
        elif line.startswith(_BUILD_LOG_MARK):
            log = line[len(_BUILD_LOG_MARK):].strip()
    if not errors and not log:
        return None
    shown = errors[:_BUILD_ERRORS_SHOWN]
    more = f"\n... {len(errors) - len(shown)} more" if len(errors) > len(shown) else ""
    return ("managed plugin build failed on the host; first compiler errors:\n" + ("\n".join(shown) or "(none parsed)")
            + more + f"\nbuild log (host): {log or 'not kept'}")


def re_overlay_root() -> Path | None:
    """The directory holding etch-overlay.props (a private overlay), or None (public build).
    ETCH_OVERLAY_DIR names that directory explicitly (like MSBuild -p:EtchOverlayProps=); otherwise it is the
    parent of this tree. ETCH_RE_OVERLAY_DISCOVERY=0 forces a public build."""
    if os.environ.get("ETCH_RE_OVERLAY_DISCOVERY") == "0":
        return None
    explicit = os.environ.get("ETCH_OVERLAY_DIR", "").strip()
    # exactly <tree>/../etch-overlay.props by default, like EtchReOverlay.targets
    parent = Path(explicit).expanduser().resolve() if explicit else TOOL_ROOT.parent
    overlay = parent / "etch-re-overlay"
    usable = ((parent / "etch-overlay.props").is_file() and (overlay / "src").is_dir()
              and (overlay / "config" / "native-bindings.re.json").is_file())
    return parent if usable else None


class OverlayPairMismatch(RuntimeError):
    """OVERLAY_PAIR_MISMATCH: the private overlay is paired with an etch commit this tree does not contain."""


_PAIR_SUBJECT = re.compile(r"^Pair etch ([0-9a-f]{7,40})\b")


def _overlay_pair_tree() -> Path:
    return TOOL_ROOT


def _git_out(repo: Path, *args: str) -> tuple[int, str]:
    try:
        done = subprocess.run(["git", "-C", str(repo), *args], capture_output=True, text=True, timeout=20)
    except (OSError, subprocess.TimeoutExpired):
        return -1, ""
    return done.returncode, done.stdout.strip()


def check_overlay_pair(overlay: Path, tree: Path) -> str | None:
    """Fail fast when the private overlay does not match this etch tree (VM-BUILD-SILENT2).

    The pair line lives in the overlay checkout's git history: the latest commit whose subject is
    ``Pair etch <sha>`` names the etch commit the overlay was built against. That commit must be this tree's
    HEAD or an ancestor of it; otherwise the host build fails late with interface errors (CS0535). Returns
    the paired sha, or None when nothing can be checked (no git, overlay not a checkout, no Pair commit,
    tree not a checkout) or ETCH_OVERLAY_PAIR_CHECK=0."""
    if os.environ.get("ETCH_OVERLAY_PAIR_CHECK") == "0" or shutil.which("git") is None:
        return None
    rc, line = _git_out(overlay, "log", "-1", "--format=%h %s", "--grep=^Pair etch ", "HEAD")
    match = _PAIR_SUBJECT.match(line.partition(" ")[2]) if rc == 0 and line else None
    if match is None:
        return None
    paired, pair_commit = match.group(1), line.partition(" ")[0]
    rc, head = _git_out(tree, "rev-parse", "--short=8", "HEAD")
    if rc != 0 or not head:
        return None
    rc, _ = _git_out(tree, "merge-base", "--is-ancestor", paired, "HEAD")
    if rc != 0:
        why = "is not this etch tree's HEAD or an ancestor of it" if rc == 1 else "is unknown to this etch tree (fetch?)"
        raise OverlayPairMismatch(
            f"OVERLAY_PAIR_MISMATCH: the private overlay {overlay} is paired with etch {paired} (overlay commit "
            f"{pair_commit} \"Pair etch {paired}\"), which {why}; etch tree {tree} is at {head}. Check out the overlay "
            f"commit paired with this tree (git log --grep='^Pair etch'), or set ETCH_OVERLAY_PAIR_CHECK=0 to build anyway")
    return paired


def dev_deploy(mode: str, *, target: str | None = None, instance_id: str = "default",
               health: dict | None = None, previous: bool = False) -> dict:
    """Ship native/, windows/, config/ to the host and run the matching host script.

    ``reload`` rebuilds and hot-reloads the worker (worker-only changes, ~25 s);
    ``install`` rebuilds, installs a new host release and restarts Altium (~50 s).
    ``install`` on the default instance installs the shared host release (every secondary closed, all restart).
    ``install`` on a named instance installs a host build for that instance only (a host pin): only its Altium
    restarts, the other instances keep running on their own builds. ``previous`` (install, named instance only)
    puts the instance back on its previous pinned build, or on the shared build when it has none.
    """
    from .etch_instances import validate_instance
    instance_id = validate_instance(instance_id)
    if previous and (mode != "install" or instance_id == "default"):
        raise ValueError("--previous goes with `etch dev install` for a named instance (--instance <id>)")
    script = {"reload": "etch-dev-reload.ps1", "install": "etch-dev-install-host.ps1"}[mode]
    if mode == "reload":
        refusal = dev_reload_refusal(_target_health() if health is None else health)
        if refusal:
            raise RuntimeError(refusal)
    host_incoming = HOST_INCOMING if instance_id == "default" else f"{HOST_INCOMING}-instances/{instance_id}"
    if target is None and etch_daily.is_local_mode():
        return _dev_deploy_local(script, host_incoming, instance_id, previous=previous)
    target = target or host_ssh_target()
    etch_platform.require_tool("ssh", "deploy to the host")
    started = time.monotonic()
    # The entry script and archive run elevated, so they are staged in a fresh folder under the ssh user's
    # own profile (owner-only), never in C:\Etch\incoming where the runtime user can swap them first.
    created = _run(["ssh", "-o", "BatchMode=yes", target,
                    "powershell -NoProfile -NonInteractive -Command \"'ETCH_STAGING=' + (New-Item -ItemType Directory "
                    "-Path (Join-Path ([Environment]::GetFolderPath('UserProfile')) "
                    f"'.etch-dev-staging\\{secrets.token_hex(8)}')).FullName\""])
    staging = next((line.strip()[len("ETCH_STAGING="):] for line in created.splitlines()
                    if line.strip().startswith("ETCH_STAGING=")), "")
    if not ntpath.isabs(staging):
        raise RuntimeError(f"could not create a private staging folder on {target}:\n{created[-2000:]}")
    remote = staging.replace("\\", "/")
    try:
        with tempfile.TemporaryDirectory() as scratch:
            archive = Path(scratch) / "etch-dev.tar.gz"
            _dev_archive(archive)
            _run(["scp", "-q", "-o", "BatchMode=yes", str(archive), f"{target}:{remote}/etch-dev.tar.gz"])
            _run(["scp", "-q", "-o", "BatchMode=yes", str(TOOL_ROOT / "windows" / script), f"{target}:{remote}/{script}"])
        # No -WorkRoot: the script picks it (admin-only %ProgramData%\\Etch\\receipts when elevated, never C:\\Etch).
        selected = "" if instance_id == "default" else f" -InstanceId {instance_id}"
        if previous:
            selected += " -Previous"
        if mode == "install":   # the health check after the install probes the client's target URL
            host = target.rsplit("@", 1)[-1]
            selected += f" -BaseUri {_instance_base_uri(_settings_url() or f'https://{host}:8766', instance_id)}"
        try:
            output = _run(["ssh", "-o", "BatchMode=yes", target,
                           f"powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{staging}\\{script}\" "
                           f"-Archive \"{staging}\\etch-dev.tar.gz\"{selected}"])
        except RuntimeError as failure:
            # VM-BUILD-SILENT: name the compiler errors instead of only "build failed with exit code 1".
            build = _host_build_failure(str(failure))
            if build:
                raise RuntimeError(build) from None
            raise
    finally:
        try:
            _run(["ssh", "-o", "BatchMode=yes", target,
                  f"powershell -NoProfile -NonInteractive -Command \"Remove-Item -LiteralPath '{staging}' -Recurse -Force\""])
        except RuntimeError:
            pass
    result = dev_deploy_result(output)
    result["wall_seconds"] = round(time.monotonic() - started, 1)
    return result


def dev_deploy_result(output: str) -> dict:
    """The host script's summary from its stdout (INSTALL-CLIENT-MULTIJSON): the LAST top-level JSON object.

    The summary is pretty-printed with nested objects (``host_build.instance_pins``), so it is never parsed from the
    last ``{``. Earlier JSON values go to ``remote_events``, non-JSON lines (tail) to ``remote_diagnostics``. Without
    any JSON object the script still exited 0: the result keeps the output tail and names the missing summary in
    ``summary_error`` instead of raising (rc unchanged)."""
    values, stray = etch_platform.json_values(output)
    last = max((index for index, value in enumerate(values) if isinstance(value, dict)), default=None)
    if last is None:
        return {"output": output[-2000:], "summary_error": {
            "code": "DEV_DEPLOY_NO_SUMMARY",
            "message": f"the host script printed no JSON summary object on stdout ({len(values)} other JSON value(s), "
                       f"{len(stray)} text line(s)); see output"}}
    result = dict(values[last])
    events = values[:last] + values[last + 1:]
    if events:
        result["remote_events"] = events
    if stray:
        result["remote_diagnostics"] = stray[-50:]
    return result


def host_build_check(health: dict) -> tuple[str, str, str, str] | None:
    """The `etch doctor` host-build row from ``/v1/health`` ``host_build`` (None for plugins without it): fail when
    this instance has a host pin that is not loaded (it silently runs another build), warn when instances run
    different host builds (allowed: per-instance install) or a pin cannot be read, else ok."""
    build = health.get("host_build") if isinstance(health, dict) else None
    if not isinstance(build, dict):
        return None
    loaded, registered = build.get("release_id"), build.get("registered_release_id")
    pin = build.get("pin") if isinstance(build.get("pin"), dict) else None
    pins = build.get("instance_pins") if isinstance(build.get("instance_pins"), dict) else {}
    if pin is not None and (pin.get("error") or not pin.get("loaded")):
        return ("fail", "host build", f"instance pin {pin.get('release_id') or '(unreadable)'} not loaded"
                f"{': ' + str(pin['error']) if pin.get('error') else ''}; running {build.get('source')} build {loaded}",
                "re-run `etch dev install --instance <id>`, or `etch dev install --instance <id> --previous` to go back")
    unreadable = sorted(str(name) for name, release in pins.items() if not release)
    if unreadable:
        return ("warn", "host build", f"{loaded} ({build.get('source')}); unreadable host pin(s): {', '.join(unreadable)}",
                "re-install those instances with `etch dev install --instance <id>` or `--previous` (an unreadable pin is set aside)")
    differing = {str(name): str(release) for name, release in sorted(pins.items()) if release != registered}
    if differing:
        return ("warn", "host build", f"{loaded} ({build.get('source')}); instances on their own build: "
                + ", ".join(f"{name} {release}" for name, release in differing.items()) + f"; shared {registered}",
                "allowed (per-instance install); `etch dev install --instance <id> --previous` returns one")
    return ("ok", "host build", f"{loaded} ({build.get('source') or 'shared'})", "")


def worker_check(worker: dict) -> tuple[str, str, str, str]:
    """The `etch doctor` worker row (status, name, detail, hint) from ``/v1/health`` ``worker``."""
    remaining = int(worker.get("reload_budget") or 0) - int(worker.get("retained_context_count") or 0)
    if not worker.get("ready"):
        return "fail", "worker", "action worker not loaded", "restart Altium; if it stays unloaded, re-run `etch setup` on the host"
    if worker.get("reload_enabled") is False:   # absent (older plugin) = the old hot-reload budget rows
        return "ok", "worker", f"generation {worker.get('generation')} (hot reload off: release install)", ""
    if worker.get("restart_required") or remaining <= 1:
        return ("warn", "worker", f"generation {worker.get('generation')}, {remaining} hot reload(s) left",
                "restart Altium soon")
    return "ok", "worker", f"generation {worker.get('generation')}, {remaining} hot reloads left", ""


def _version_tuple(value: Any) -> tuple[int, ...] | None:
    parts = re.findall(r"\d+", str(value or ""))
    return tuple(int(part) for part in parts[:4]) + (0,) * (4 - min(len(parts), 4)) if parts else None


def worker_build_check(worker: dict, *, local_release: str | None = None) -> tuple[str, str, str, str] | None:
    """The `etch doctor` worker-build row: fail when the loaded worker is a per-instance dev worker (staged by
    `etch dev reload`) older than the installed release, warn when any other dev worker shadows an installed release. From ``/v1/health`` ``worker.build`` (plugin 1.8.2+);
    an older plugin reports only ``worker.version``, which local doctor compares with this etch (the installed
    release on the host). None when there is nothing to report."""
    build = worker.get("build") if isinstance(worker.get("build"), dict) else None
    hint = ("run `etch setup` on the host (it renames stale per-instance dev workers out of the way) and restart "
            "Altium, or `etch dev reload` a current build")
    if build is not None:
        if build.get("older_than_host"):
            return ("fail", "worker build", f"per-instance dev worker {build.get('worker_version')} is older than the "
                    f"installed release {build.get('host_version')}", hint)
        if build.get("source") == "instance-dev":
            if build.get("host_version"):
                return ("warn", "worker build", f"per-instance dev worker {build.get('worker_version')} shadows the "
                        f"installed release {build.get('host_version')} (staged by `etch dev reload`)",
                        "fine while developing; otherwise run `etch setup` on the host (it renames dev workers that "
                        "differ from the release worker out of the way) and restart Altium")
            return ("ok", "worker build", f"per-instance dev worker {build.get('worker_version')}", "")
        return "ok", "worker build", f"release worker {build.get('worker_version')}", ""
    loaded, release = _version_tuple(worker.get("version")), _version_tuple(local_release)
    if loaded and release and loaded < release:
        return ("fail", "worker build", f"the loaded worker {worker.get('version')} is older than this etch "
                f"{local_release}", hint)
    return None


def export_on_save_check(bridge) -> tuple[str, str, str, str]:
    """The `etch doctor` export-on-save row from ``/v1/etch/status`` ``export_on_save`` (absent = older plugin)."""
    try:
        setting = (bridge.sync_status() or {}).get("export_on_save")
    except Exception as exc:          # an old or partial host must not stop the rest of doctor
        return "warn", "export-on-save", f"cannot read the sync status ({exc})", ""
    if not isinstance(setting, dict):
        return "ok", "export-on-save", "not reported (older plugin: a GUI save only marks the document stale)", ""
    key = setting.get("key") or "exportOnSave"
    if setting.get("source") in ("default-invalid-value", "default-unreadable"):
        return ("warn", "export-on-save", f"server.json {key} is unusable ({setting.get('source')}); the plugin falls back to on",
                f'set "{key}": true or false (a JSON boolean) in the host server.json')
    state = "on: a GUI save queues a background export" if setting.get("enabled") else "off: a GUI save only marks the document stale"
    return "ok", "export-on-save", f"{state} (server.json {key}, {setting.get('source')})", ""


def pause_check(health: dict | None) -> tuple[str, str, str, str]:
    """The `etch doctor` pause row from ``/v1/health`` ``etch_pause`` (absent = older plugin without the etch panel)."""
    pause = health.get("etch_pause") if isinstance(health, dict) else None
    if not isinstance(pause, dict):
        return "ok", "pause", "not reported (older plugin without the etch panel pause switch)", ""
    if pause.get("paused"):
        return ("warn", "pause", "changes by agents are PAUSED in Altium's etch panel; reads still work",
                "only the user can turn it off: in Altium open View > Panels > etch and untick 'Pause changes by agents'")
    return "ok", "pause", "off: agents may change designs (within the MCP access mode)", ""


def dev_reload_refusal(health: dict | None) -> str | None:
    """Why `etch dev reload` must not run against this target, or None. Only an explicit
    ``reload_enabled: false`` refuses; an unreachable target or an older plugin goes ahead."""
    worker = health.get("worker") if isinstance(health, dict) else None
    if isinstance(worker, dict) and worker.get("reload_enabled") is False:
        return ("etch dev reload refused: the target reports hot reload off (release install, server.json "
                "developmentWorkerReload is not true). Run `etch dev install` once on a dev host (it sets the key "
                "and restarts Altium); a release install updates by reinstalling and restarting Altium.")
    return None


def _instance_base_uri(url: str, instance_id: str) -> str:
    """The URL the dev install probes for ``instance_id``: a named instance answers below ``/instances/<id>``, the host
    root is the default instance (whatever instance path the client's settings URL names)."""
    base = url.split("/instances/", 1)[0]
    return base if instance_id == "default" else f"{base}/instances/{instance_id}"


def _settings_url() -> str | None:
    """The selected target's base URL from the client settings, or None."""
    try:
        url = str(etch_daily.load_settings().url or "").rstrip("/")
    except Exception:  # noqa: BLE001 - settings are optional here; the script keeps its default
        return None
    return url if re.fullmatch(r"https?://[A-Za-z0-9.\-\[\]:]+(/instances/[a-z][a-z0-9-]{0,31})?", url) else None


def _target_health() -> dict | None:
    """``/v1/health`` of the selected target; None when it cannot be read (the host script then decides)."""
    from .managed_bridge import urlopen  # no proxy for loopback (F3)
    try:
        settings = etch_daily.load_settings()
        with urlopen(settings.url.rstrip("/") + "/v1/health", timeout=5,
                     context=etch_platform.ssl_context(settings.ca_file) if settings.ca_file else None) as response:
            value = json.loads(response.read())
        return value if isinstance(value, dict) else None
    except Exception:  # best effort: settings missing, unreachable, TLS, bad JSON
        return None


def _build_identity() -> dict | None:
    """Commit, dirty flag and build time of the tool tree for the host build stamp (etch-build-identity.json;
    worker.build).

    Read here, on the developer machine, at pack time; the host build and the worker never call git. None when
    TOOL_ROOT is not a git checkout or git is missing (the build then reports commit null / kind as passed).
    OBS2: ``built_at`` is the committer time of that commit in UTC (``YYYY-MM-DDTHH:MM:SSZ``), not the wall
    clock: the same source still builds the same bytes (DET-BUILD1). Null when git cannot tell.
    """
    try:
        head = subprocess.run(["git", "-C", str(TOOL_ROOT), "rev-parse", "HEAD"], capture_output=True, text=True,
                              timeout=20, check=True).stdout.strip()
        status = subprocess.run(["git", "-C", str(TOOL_ROOT), "status", "--porcelain"],
                                capture_output=True, text=True, timeout=60, check=True).stdout
        epoch = subprocess.run(["git", "-C", str(TOOL_ROOT), "log", "-1", "--format=%ct", "HEAD"],
                               capture_output=True, text=True, timeout=20, check=True).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        return None
    if not re.fullmatch(r"[0-9a-f]{40}", head):
        return None
    built_at = (datetime.fromtimestamp(int(epoch), timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
                if epoch.isdigit() else None)
    return {"commit": head, "dirty": bool(status.strip()), "built_at": built_at}


def _dev_archive(archive: Path) -> None:
    """Pack DEV_SOURCES, plus the private RE overlay when one is found above the tree (remote and local deploy)."""
    overlay = re_overlay_root()
    if overlay is not None:  # a stale overlay only fails late on the host (CS0535): refuse before packing
        check_overlay_pair(overlay, _overlay_pair_tree())
    with tarfile.open(archive, "w:gz") as tar:
        for name in DEV_SOURCES:
            tar.add(TOOL_ROOT / name, arcname=name,
                    filter=lambda info: None if Path(info.name).name in {"bin", "obj", ".DS_Store"} else info)
        identity = _build_identity()
        if identity is not None:  # build stamp (build-plugin.ps1 reads it): system.ping / health worker.build
            data = json.dumps(identity, sort_keys=True).encode()
            info = tarfile.TarInfo("etch-build-identity.json")
            info.size = len(data)
            tar.addfile(info, io.BytesIO(data))
        keys = etch_site.dev_server_keys()
        if keys is not None:  # site policy keys (dev_server_keys): the host script applies them before Altium starts
            if not keys.is_file():
                raise RuntimeError(f"dev_server_keys file not found: {keys}")
            tar.add(keys, arcname="etch-dev-server-keys.json")
        if overlay is not None:  # private overlay found above the tree: stage it so the host build includes it
            tar.add(overlay / "etch-overlay.props", arcname="etch-overlay/etch-overlay.props")
            tar.add(overlay / "etch-re-overlay", arcname="etch-overlay/etch-re-overlay",
                    filter=lambda info: None if Path(info.name).name in {"bin", "obj", ".DS_Store", "__pycache__", "tests"} else info)


def _dev_deploy_local(script: str, host_incoming: str, instance_id: str, *, previous: bool = False) -> dict:
    """Local mode: the same host script, run by PowerShell on this machine (no ssh/scp)."""
    started = time.monotonic()
    missing = [name for name in DEV_SOURCES if not (TOOL_ROOT / name).exists()]
    if missing:
        raise RuntimeError(f"etch dev needs the full tool source tree ({', '.join(missing)} missing under {TOOL_ROOT})")
    # The entry script and archive may run elevated: stage them in this user's own fresh temp folder, made
    # owner-only before anything is written (etch_setup.private_temp_dir; TemporaryDirectory is not owner-only on
    # Python < 3.12.4 or as SYSTEM), not in C:\Etch\incoming where the runtime user could swap them first.
    from .etch_setup import private_temp_dir
    staging = private_temp_dir("etch-dev-")
    try:
        _dev_archive(staging / "etch-dev.tar.gz")
        shutil.copyfile(TOOL_ROOT / "windows" / script, staging / script)
        arguments = ["-Archive", str(staging / "etch-dev.tar.gz")]
        if instance_id != "default":   # no -WorkRoot: the script picks an admin-only one when elevated
            arguments += ["-InstanceId", instance_id]
        if previous:
            arguments.append("-Previous")
        if script == "etch-dev-install-host.ps1" and ((settings := _settings_url()) or instance_id != "default"):
            # Local listener from the settings URL (the script's default http://127.0.0.1:8766 otherwise), with the
            # same instance path as the remote mode: the host root answers as 'default'.
            arguments += ["-BaseUri", _instance_base_uri(settings or "http://127.0.0.1:8766", instance_id)]
        done = etch_platform.run_powershell(str(staging / script), file=True, arguments=arguments)
    finally:
        shutil.rmtree(staging, ignore_errors=True)
    if done.returncode != 0:
        raise RuntimeError(f"{script} failed ({done.returncode}):\n{((done.stdout or '') + (done.stderr or ''))[-4000:]}")
    try:
        result = etch_platform.last_json(done.stdout or "")      # stdout only; stderr is diagnostics
    except ValueError:
        raise RuntimeError(f"{script} printed no JSON result (not treated as success):\n"
                           f"{(done.stdout or '')[-2000:]}\n{(done.stderr or '')[-2000:]}") from None
    result["wall_seconds"] = round(time.monotonic() - started, 1)
    return result


#: OBS1: how /v1/health worker.generation counts (reply field description of ``loaded_build.worker_generation``).
WORKER_GENERATION_RULE = (
    "per Altium process: the host plugin counts worker load attempts from 1 (first load at startup, then +1 per hot "
    "reload, a candidate that fails validation included); the counter lives in the Altium process, so an Altium "
    "restart (instance restart, host install) starts again at 1. A lower number than before means Altium restarted.")


def loaded_build(health: dict | None, error: str | None = None) -> dict:
    """OBS1: which Plugin build Altium has loaded, read from /v1/health ``worker`` (the host reads it from the loaded
    worker assembly's BuildIdentity metadata, never from the install folder). ``stamp`` is null with ``reason`` set
    when it cannot be read; nothing is inferred."""
    out: dict = {"stamp": None, "worker_generation": None, "reason": None, "generation_rule": WORKER_GENERATION_RULE}
    worker = health.get("worker") if isinstance(health, dict) else None
    if not isinstance(health, dict):
        out["reason"] = f"health unreachable: {error or 'no reply'}"
        return out
    if not isinstance(worker, dict):
        out["reason"] = "the health reply has no worker block (plugin older than the reloadable worker)"
        return out
    generation = worker.get("generation")
    out["worker_generation"] = generation if isinstance(generation, int) and not isinstance(generation, bool) else None
    build = worker.get("build")
    if not worker.get("ready"):
        out["reason"] = "no worker is loaded (worker.ready false)"
    elif not isinstance(build, dict):
        out["reason"] = "the health reply has no worker.build (plugin older than WORKER-BUILD-SHA)"
    elif build.get("commit") in (None, "", "unknown"):
        out["reason"] = "the loaded worker carries no build commit (built without EtchBuildCommit)"
    else:
        out["stamp"] = {"commit": build.get("commit"), "dirty": build.get("dirty"), "kind": build.get("kind"),
                        "built_at": build.get("built_at"), "source": build.get("source"),
                        "worker_version": build.get("worker_version"), "host_version": build.get("host_version"),
                        "sha256": worker.get("sha256"), "loaded_utc": worker.get("loaded_utc")}
    return out


def loaded_build_of(bridge: ManagedBridge) -> dict:
    """loaded_build() of a live health read; an unreachable host is a reason, never an exception.

    OBS2: the /v1/health worker block (host brief status) has no ``loaded_utc``; when the stamp lacks it, it is
    read from ``system.worker.status`` (the same value the ``etch dev reload`` reply carries). A failing read
    leaves it null and names the cause in ``stamp.loaded_utc_reason``."""
    try:
        value = loaded_build(bridge.health())
    except Exception as exc:  # noqa: BLE001 - reported as the reason
        return loaded_build(None, f"{type(exc).__name__}: {exc}")
    stamp = value.get("stamp")
    if isinstance(stamp, dict) and not stamp.get("loaded_utc"):
        try:
            status = bridge.call("system.worker.status", {})
            loaded = status.get("loaded_utc") if isinstance(status, dict) else None
            if loaded and (status.get("sha256") in (None, stamp.get("sha256"))):
                stamp["loaded_utc"] = loaded
            else:
                stamp["loaded_utc_reason"] = "system.worker.status has no loaded_utc for this worker"
        except Exception as exc:  # noqa: BLE001 - reported, the stamp itself stays
            stamp["loaded_utc_reason"] = f"system.worker.status: {type(exc).__name__}: {exc}"
    return value


def loaded_build_line(value: dict) -> str:
    stamp = value.get("stamp")
    generation = value.get("worker_generation")
    if isinstance(stamp, dict):
        dirty = "+dirty" if stamp.get("dirty") else ""
        return (f"loaded build: {stamp.get('commit')}{dirty} ({stamp.get('kind')}, {stamp.get('source')}), "
                f"worker generation {generation}")
    return f"loaded build: unknown ({value.get('reason')}), worker generation {generation}"


#: OBS2: live maturity of actions the host registers only under its test flag (test.host.*; never in generated/).
TEST_ONLY_MATURITY = "available-test-only"


def catalog_parity(live_rows: list, generated_rows: list) -> str:
    """Selftest step "catalog parity": the live action list (GET /v1/capabilities) equals generated/actions.json.

    OBS2: a live action with maturity ``available-test-only`` or a ``test.host.`` name exists only on a host with
    the test flag set; it is counted as test-only, never as live-only. Any other action on one side only fails."""
    live = {str(row["action"]) for row in live_rows if isinstance(row, dict) and row.get("action")}
    test_only = {str(row["action"]) for row in live_rows if isinstance(row, dict) and row.get("action")
                 and (row.get("maturity") == TEST_ONLY_MATURITY or str(row["action"]).startswith("test.host."))}
    generated = {str(row["action"]) for row in generated_rows}
    live_only, generated_only = sorted(live - generated - test_only), sorted(generated - live)
    if live_only or generated_only:
        raise RuntimeError(f"live-only {live_only[:5]}, generated-only {generated_only[:5]}")
    extra = f" (+{len(test_only - generated)} test-only)" if test_only - generated else ""
    return f"{len(live & generated)} actions match generated/actions.json{extra}"


def selftest(bridge: ManagedBridge, settings: etch_daily.EtchSettings,
             log: Callable[[str], None]) -> dict:
    """Live host smoke test standing in for C# unit tests.

    Checks health/readiness, dialog latch, action-catalog parity with
    generated/actions.json, then a disposable library round trip: stage the
    seed fixture, refresh it, no-op converge it (exercises the mutation gate and
    transaction), and render one footprint.
    """
    steps: list[dict] = []

    def step(name: str, check: Callable[[], str]) -> None:
        started = time.monotonic()
        try:
            detail, ok = check(), True
        except Exception as error:  # a failing step is reported, later steps still run
            detail, ok = f"{type(error).__name__}: {error}", False
        entry = {"step": name, "ok": ok, "seconds": round(time.monotonic() - started, 2), "detail": detail}
        steps.append(entry)
        log(f"{'PASS' if ok else 'FAIL'}  {name:<22} {entry['seconds']:>6.2f}s  {detail}")

    def ready() -> str:
        # /v1/ready means "idle right now"; give a just-restarted or busy Altium time to settle.
        deadline = time.monotonic() + 30
        while True:
            health, state = bridge.health(), bridge.ready()
            if health.get("status") == "ok" and state.get("status") == "ready":
                return f"process {state.get('process_id')}"
            if time.monotonic() > deadline:
                raise RuntimeError(f"health={health.get('status')} ready={state.get('status')} after 30 s")
            time.sleep(1)

    def dialogs() -> str:
        health = dialog(bridge, "status")
        if health.get("hard_stop"):
            raise RuntimeError("dialog hard stop is latched; close the dialog in Altium, then `etch dialog clear`")
        return str(health.get("status"))

    def catalog() -> str:
        generated = etch_resources.read_json("generated/actions.json")["actions"]
        return catalog_parity(bridge.capabilities().get("actions", []), generated)

    step("ready", ready)
    step("dialog policy", dialogs)
    step("catalog parity", catalog)

    stager = etch_daily.Stager(bridge, settings, overwrite_host=True, log=lambda message: None)
    library = etch_resources.path(SELFTEST_LIBRARY)
    native = etch_daily.slot_path(settings, library)
    observed = native.rsplit(".", 1)[0] + ".selftest-observed.json"
    state: dict = {}

    def stage() -> str:
        staged = stager.push_library(library, native)
        return f"{native} ({'uploaded' if staged.uploaded else 'unchanged'})"

    def refresh() -> str:
        result = bridge.refresh_library_state(native, observed)
        state["resources"] = result.get("resource_count")
        return f"{state['resources']} footprints observed"

    def converge() -> str:
        result = bridge.converge_library_state(native, observed)
        if result.get("status") != "converged" or result.get("changed"):
            raise RuntimeError(f"expected a no-op converge, got {result.get('status')} changed={result.get('changed')}")
        return "no-op converge through the mutation gate"

    def render() -> str:
        result = bridge.render_library(native, native.rsplit("\\", 1)[0] + "\\.etch-selftest-render")
        count = result.get("capture_count")
        if not count:
            raise RuntimeError("render produced no captures")
        return f"{count} capture(s)"

    step("stage fixture", stage)
    step("refresh", refresh)
    step("no-op converge", converge)
    step("render", render)
    return {"passed": all(entry["ok"] for entry in steps), "steps": steps, "loaded_build": loaded_build_of(bridge)}


# --------------------------------------------------------------------------- daily project verbs

_LEVELS = {0: "info", 1: "warning", 2: "error", 3: "fatal"}
_SEVERITY = ("info", "warning", "error", "fatal")
_DIAGNOSTICS_PAGE = 5000      # the native page maximum


def _native_project(stager: etch_daily.Stager, project: str, *,
                    allow_missing_libraries: bool = False) -> tuple[str, str, Path | None]:
    """(host project path, host project dir, local project dir) for a local or host project path."""
    if etch_daily.is_local_file(project):
        staged = etch_daily.stage_project(stager, Path(project), allow_missing_libraries=allow_missing_libraries)
        return staged["project"], staged["directory"], Path(project).expanduser().resolve().parent
    return project, project.rsplit("\\", 1)[0], None


def _listed_pcbdocs(project_file: Path) -> tuple[list[Path], list[Path]]:
    """(listed, missing): the PcbDocs a local .PrjPcb lists (``DocumentPath=``, nested folders included), never a
    sibling it does not list (BATCHA R1)."""
    folder = project_file.parent
    listed = [folder / rel for rel in etch_daily._project_documents(project_file) if rel.lower().endswith(".pcbdoc")]
    return listed, [path for path in listed if not path.is_file()]


def _require_listed_pcbdocs(project_file: Path, verb: str) -> list[Path]:
    """The listed PcbDocs of a local project; none listed or a listed one missing is an error, never an empty pass."""
    listed, missing = _listed_pcbdocs(project_file)
    if not listed:
        raise etch_daily.InputError("ARGUMENT_REQUIRED", f"{verb}: {project_file.name} lists no PcbDoc "
                                    "(add the board to the project or pass --pcb / pcb=[...])")
    if missing:
        raise etch_daily.InputError("FILE_NOT_FOUND", f"{verb}: {project_file.name} lists "
                                    + ", ".join(path.relative_to(project_file.parent).as_posix() for path in missing)
                                    + ", which does not exist")
    return listed


def check(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, drc: bool,
          pcbs: list[str] | None = None) -> dict:
    """Compile (ERC messages) and optionally run native batch DRC; returns a summary dict."""
    native, directory, local_dir = _native_project(stager, project)
    compiled, violations = _compile_violations(bridge, native)
    messages = [{"severity": str(item.get("message_class", "")).strip("[]").lower(), "document": _file_name(item.get("document")),
                 "text": item.get("text")} for item in compiled.get("messages") or []]
    # Altium's own verdict ("Compile successful, no errors found.") ignores violations that a No-ERC
    # directive or the project's error-reporting setup suppresses; count those apart, never as errors.
    active = [item for item in violations if not item.get("suppressed")]
    levels = [_LEVELS.get(int(item.get("error_level", 0)), "info") for item in active]
    suppressed = [_LEVELS.get(int(item.get("error_level", 0)), "info") for item in violations if item.get("suppressed")]
    for item, level in zip(active, levels):        # every counted violation is listed, once
        text = ": ".join(part for part in (item.get("descriptor"), item.get("detail")) if part)
        if level == "info":
            continue
        document = _file_name(item.get("document"))
        # Altium repeats a compile message as "<descriptor>: <message>": one row per (document, text), at the higher
        # severity of the two (a violation without a document matches the message on any document).
        same = next((row for row in messages if str(row["text"]) in (text, str(item.get("detail") or "\0"))
                     and (document is None or row["document"] == document)), None)
        if same is None:
            messages.append({"severity": level, "document": document, "text": text})
        elif _SEVERITY.index(level) > _SEVERITY.index(same["severity"] if same["severity"] in _SEVERITY else "info"):
            same["severity"] = level
    summary = {"project": _file_name(native), "compiled": compiled.get("success"),
               "errors": sum(level in ("error", "fatal") for level in levels),
               "warnings": levels.count("warning"),
               "suppressed": {"errors": sum(level in ("error", "fatal") for level in suppressed),
                              "warnings": suppressed.count("warning")},
               "messages": messages, "drc": []}
    inferred: list[str] = []
    if drc:
        if pcbs is None:
            if local_dir is None:
                pcbs = inferred = _project_pcbdocs(bridge, native)
            else:
                listed = _require_listed_pcbdocs(Path(project).expanduser().resolve(), "etch check --drc")
                pcbs = [etch_daily.slot_path(stager.settings, path) for path in listed]
        if not pcbs:
            raise etch_daily.InputError("ARGUMENT_REQUIRED", "etch check --drc: no PcbDoc to check")
        for pcb in pcbs:
            stem = pcb.rsplit("\\", 1)[-1].rsplit(".", 1)[0]
            try:
                result = bridge.call("pcb.drc", {"path": pcb, "report_path": f"{directory}\\{stem}.drc.html"})
            except ManagedBridgeError as exc:
                code = str(((exc.payload or {}).get("error") or {}).get("code") or "") if isinstance(exc.payload, dict) else ""
                if inferred and (code == "FILE_NOT_FOUND" or code.startswith("PCBDOC_")):
                    error = etch_daily.InputError(code, f"DRC on {_file_name(pcb)}, the PcbDoc the project lists, "
                                                        f"failed ({exc}): pass --pcb / pcb=[<host PcbDoc path>]")
                    error.pcb_inferred = [_file_name(path) for path in inferred]
                    raise error from exc
                raise
            result = result.get("result", result)
            by_rule: dict[str, int] = {}
            for violation in result.get("violations") or []:
                rule = str(violation.get("short_descriptor") or violation.get("description") or "?").split(" (")[0].strip()
                by_rule[rule] = by_rule.get(rule, 0) + 1
            summary["drc"].append({"pcb": _file_name(pcb), "passed": bool(result.get("drc_passed")),
                                   "violations": int(result.get("native_violation_count") or len(result.get("violations") or [])),
                                   "by_rule": dict(sorted(by_rule.items(), key=lambda pair: -pair[1])),
                                   "rows": [_drc_row(violation) for violation in result.get("violations") or []
                                            if isinstance(violation, dict)],
                                   "report": _file_name(result.get("report_path"))})
    if inferred:
        summary["pcb_inferred"] = [_file_name(path) for path in inferred]
    summary["passed"] = bool(summary["compiled"]) and summary["errors"] == 0 and all(item["passed"] for item in summary["drc"])
    return summary


def _file_name(path: Any) -> Any:
    """The file name of a host or local path: etch output that agents read carries no host paths."""
    return str(path).replace("\\", "/").rsplit("/", 1)[-1] if isinstance(path, str) and path else path


_HOST_PATH = re.compile(r"^(?:[A-Za-z]:\\|\\\\)")


def _without_host_paths(value: Any) -> Any:
    """``value`` with every Windows host path (``C:\\…``, ``\\\\server\\…``) cut to its file name."""
    if isinstance(value, dict):
        return {key: _without_host_paths(item) for key, item in value.items()}
    if isinstance(value, list):
        return [_without_host_paths(item) for item in value]
    return _file_name(value) if isinstance(value, str) and _HOST_PATH.match(value) else value


def _shortest_mm(value: Any) -> Any:
    """A host mm float (``72.37751843999999``) as the shortest decimal naming the same Altium coordinate (72.377518)."""
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
        return value
    from decimal import Decimal
    from . import library_form
    coords = int((Decimal(repr(value)) / library_form._MM_PER_COORD).to_integral_value())
    number = Decimal(library_form.coords_to_mm(coords)[:-2])
    return int(number) if number == number.to_integral_value() else float(number)


def _drc_object(primitive: Any) -> dict | None:
    if not isinstance(primitive, dict):
        return None
    family = re.sub(r"^e(.+?)(Object)?$", r"\1", str(primitive.get("family") or ""))
    owner = (primitive.get("owner_component") or {}).get("designator") if isinstance(primitive.get("owner_component"), dict) else None
    row = {"kind": family or None, "designator": primitive.get("designator") or owner or None,
           "net": primitive.get("net") or None, "bounds_mm": [_shortest_mm(value) for value in primitive["bounds_mm"]]
           if isinstance(primitive.get("bounds_mm"), list) else primitive.get("bounds_mm")}
    return {key: value for key, value in row.items() if value not in (None, "", [])}


def _drc_row(violation: dict) -> dict:
    """One DRC violation as Altium reports it: rule, message, the objects involved and where they are (mm, absolute)."""
    rule = violation.get("rule") if isinstance(violation.get("rule"), dict) else {}
    message = violation.get("short_descriptor") or violation.get("description")
    row = {"rule": rule.get("name") or str(message or "?").split(" (")[0].strip(), "message": message,
           "objects": [item for item in (_drc_object(violation.get("primitive1")), _drc_object(violation.get("primitive2"))) if item]}
    return {key: value for key, value in row.items() if value not in (None, "", [])}


def _project_pcbdocs(bridge: ManagedBridge, native: str, *, verb: str = "etch check --drc") -> list[str]:
    """The PcbDocs a host project lists (project.inspect after the compile loaded it): one is used; none or several
    refuse with the list, because DRC on a guessed board is worse than asking."""
    def listed() -> list[str] | None:
        inspected = bridge.call("project.inspect", {})
        inspected = inspected.get("result", inspected)
        project = next((item for item in inspected.get("projects") or []
                        if str(item.get("path") or item.get("project_path") or "").lower() == native.lower()), None)
        if project is None:
            return None
        return [str(item["path"]) for item in project.get("documents") or []
                if item.get("path") and str(item["path"]).lower().endswith(".pcbdoc")]
    boards = listed()
    if boards is None:
        from . import etch_live
        etch_live.open_project(bridge, native, compile=False)
        boards = listed() or []
    if len(boards) != 1:
        raise etch_daily.InputError("ARGUMENT_REQUIRED", f"{verb} on a host project needs --pcb (MCP: pcb=[...]): "
                                    f"the project lists {len(boards)} PcbDocs" + (f": {', '.join(boards)}" if boards else ""))
    return boards


def _compile_violations(bridge: ManagedBridge, native: str) -> tuple[dict, list[dict]]:
    """Compile once and collect every violation row; a project with more rows than one page is paged.

    Each page is a fresh native compile, so the total has to stay the same from page to page."""
    compiled = bridge.call("project.compile_diagnostics", {"project_path": native, "page_limit": _DIAGNOSTICS_PAGE})
    compiled = compiled.get("result", compiled)
    violations = list(compiled.get("violations") or [])
    total = compiled.get("violation_count")
    offset = (compiled.get("diagnostics_page") or {}).get("violations_next_offset")
    while offset is not None:
        page = bridge.call("project.compile_diagnostics",
                           {"project_path": native, "page_offset": offset, "page_limit": _DIAGNOSTICS_PAGE})
        page = page.get("result", page)
        if page.get("violation_count") != total:
            raise RuntimeError(f"compile violation count changed while paging ({total} -> {page.get('violation_count')})")
        violations += page.get("violations") or []
        offset = (page.get("diagnostics_page") or {}).get("violations_next_offset")
    if total is not None and len(violations) != int(total):
        raise RuntimeError(f"compile returned {len(violations)} of {total} violations")
    return compiled, violations


def eco(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, pcb: str | None = None,
        apply: bool = False, only: list[str] | None = None, deny_kinds: list[str] | None = None,
        to: str = "pcb", log: Callable[[str], None], expected_plan_hash: str | None = None) -> dict:
    """Daily ``etch eco``: plan schematic -> PCB changes; with ``apply`` execute that exact plan.

    An apply always re-plans. With ``expected_plan_hash`` (the hash a reviewed ``etch eco`` printed, same
    ``--only``/``--deny-kind``/``--to``) the host compares that hash, not the fresh one, so a schematic or PCB
    changed since the review refuses ECO_PLAN_STALE.

    ``to="schematic"`` plans the other direction (back-annotation: PCB -> schematics), e.g.
    after re-annotating or swapping on the board.

    A local project is staged into its host slot; after an apply the changed PcbDoc (and
    anything else the ECO touched) is pulled back, never over local edits. In the daily
    work root the reviewed plan is applied without an approval ledger; the host refuses
    that anywhere else.
    """
    native, directory, local_dir = _native_project(stager, project)
    if pcb is None:
        if local_dir is None:
            raise ValueError("etch eco on a host project needs --pcb <host PcbDoc path>")
        found = _require_listed_pcbdocs(Path(project).expanduser().resolve(), "etch eco")
        if len(found) != 1:
            raise ValueError(f"the project lists {len(found)} PcbDoc files; pick one with --pcb NAME.PcbDoc")
        pcb = directory + "\\" + found[0].relative_to(local_dir).as_posix().replace("/", "\\")
    native_pcb = pcb if "\\" in pcb else f"{directory}\\{pcb}"
    stem = native.rsplit("\\", 1)[-1].rsplit(".", 1)[0]
    parent, slot = directory.rsplit("\\", 1)
    receipts = f"{parent}\\.etch-eco\\{slot}\\{stem}"      # beside the project, not inside it
    hashes = {}
    for path in (native, native_pcb):
        digest = stager.remote_sha256(path)
        if digest is None:
            raise ValueError(f"{path} is not on the host")
        hashes[path] = digest
    params: dict = {"project_path": native, "pcb_path": native_pcb, "expected_project_sha256": hashes[native],
                    "expected_pcb_sha256": hashes[native_pcb], "plan_path": f"{receipts}\\plan.json",
                    "report_path": f"{receipts}\\compare.txt"}
    if deny_kinds:
        params["denied_difference_kinds"] = [kind if kind.startswith("eDifference_") else "eDifference_" + kind for kind in deny_kinds]
    if to not in ("pcb", "schematic"):
        raise ValueError("--to is pcb or schematic")
    if to == "schematic":
        params["policy"] = {"default_action": "update-source"}

    def read_plan(path: str) -> dict:
        raw, _ = bridge._request_bytes("/v1/artifacts/content?" + urlencode({"path": path, "sha256": stager.remote_sha256(path)}))
        return json.loads(raw)

    def summarize(plan: dict) -> dict:
        return {"project": _file_name(native), "pcb": _file_name(native_pcb), "to": to, "plan_hash": plan.get("content_hash"),
                "operations": [{"id": op.get("difference_id"), "kind": str(op.get("kind") or "").removeprefix("eDifference_"),
                                "decision": op.get("decision"), "descriptor": op.get("descriptor"),
                                "object": _eco_object(op.get("semantic_fields") or {})}
                               for op in plan.get("operations") or []],
                "blockers": _without_host_paths(plan.get("blockers") or []),
                "selected": sum(op.get("decision") in ("update-target", "update-source") for op in plan.get("operations") or []),
                "applied": False, "receipts": f".etch-eco\\{slot}\\{stem} beside the host project folder"}

    apply_paths = {"journal_path": f"{receipts}\\journal.json", "receipt_path": f"{receipts}\\receipt.json",
                   "second_report_path": f"{receipts}\\second-compare.txt"}
    reviewed = expected_plan_hash.strip().lower() if expected_plan_hash else None
    if apply and not reviewed and local_dir is not None and all(len(value) == 64 for value in only or []):
        # One job: the apply plans from its own fresh comparison (plan_now, daily work root) instead
        # of a separate pcb.eco.plan job whose native comparison it would repeat.
        request = {**params, **apply_paths, "plan_now": True, **({"selected_difference_ids": list(only)} if only else {})}
        try:
            applied = bridge.call("pcb.eco_from_schematic", request)
            applied = applied.get("result", applied)
        except ManagedBridgeError as exc:
            error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
            if not isinstance(error, dict) or error.get("code") != "ECO_PLAN_BLOCKED":
                raise
            applied = None
        summary = summarize(read_plan(params["plan_path"]))
        if applied is not None and applied.get("status") == "converged":
            summary["applied"] = True
            summary["result"] = _without_host_paths(applied)
            _pull_after_eco(stager, local_dir, native, summary, log)
        return summary

    def run_plan(selected: list[str] | None) -> dict:
        request = {**params, **({"selected_difference_ids": selected} if selected else {})}
        result = bridge.call("pcb.eco.plan", request)
        result = result.get("result", result)
        return {**read_plan(result["plan_path"]), "content_hash": result["plan_hash"]}

    plan = run_plan(None)
    if only:
        ids = [str(op.get("difference_id")) for op in plan.get("operations") or []]
        selected = []
        for prefix in only:
            matches = [value for value in ids if value.startswith(prefix.lower())]
            if len(matches) != 1:
                raise ValueError(f"--only {prefix} matches {len(matches)} difference(s)")
            selected.append(matches[0])
        plan = run_plan(selected)
    summary = summarize(plan)
    summary["expected_plan_hash"] = reviewed
    if not apply or summary["blockers"] or not summary["selected"]:
        return summary
    applied = bridge.call("pcb.eco_from_schematic", {
        # The reviewed hash when given, so a change since the reviewed `etch eco` is refused (ECO_PLAN_STALE).
        "project_path": native, "pcb_path": native_pcb, "plan_path": params["plan_path"],
        "expected_plan_hash": reviewed or plan["content_hash"],
        "report_path": f"{receipts}\\apply-compare.txt", **apply_paths})
    applied = applied.get("result", applied)
    summary["applied"] = applied.get("status") == "converged"
    summary["result"] = _without_host_paths(applied)
    if local_dir is not None:
        _pull_after_eco(stager, local_dir, native, summary, log)
    return summary


def _pull_after_eco(stager: etch_daily.Stager, local_dir: Path, native: str, summary: dict, log: Callable[[str], None]) -> None:
    pulled = etch_daily.pull_project(stager, local_dir / native.rsplit("\\", 1)[-1])
    summary["pulled"] = pulled
    log(f"pulled {len(pulled['downloaded'])} changed file(s) into {local_dir}"
        + (f"; left {len(pulled['conflicts'])} locally edited file(s) alone" if pulled.get("conflicts") else ""))


def _eco_object(fields: dict) -> str:
    """The designator/net/name an ECO difference is about, from Altium's semantic fields."""
    for key in ("object1_designator", "object2_designator", "object1_name", "object2_name", "object1_net", "object2_net"):
        if fields.get(key):
            return str(fields[key])
    return ""


def format_eco(summary: dict, *, limit: int = 60) -> list[str]:
    operations = summary["operations"]
    lines = [f"eco {summary['pcb'].rsplit(chr(92), 1)[-1]}: {len(operations)} difference(s), "
             f"{summary['selected']} selected, {len(summary['blockers'])} blocker(s)"]
    for op in operations[:limit]:
        mark = "+" if op["decision"] in ("update-target", "update-source") else " "
        lines.append(f"  {mark} {str(op['id'])[:12]}  {op['kind']:<26} {op['object'] or '-':<14} {op['descriptor'] or ''}")
    if len(operations) > limit:
        lines.append(f"  ... {len(operations) - limit} more (--json for all)")
    for blocker in summary["blockers"]:
        lines.append(f"  BLOCKED {blocker.get('code')} {blocker.get('difference_id') or blocker.get('id') or ''}")
    target = "schematics" if summary.get("to") == "schematic" else "PCB"
    if summary["applied"]:
        if summary.get("plan_hash"):
            lines.append(f"  applied plan hash {summary['plan_hash']}")
        lines.append(f"  reviewed plan hash {summary['expected_plan_hash']} checked" if summary.get("expected_plan_hash") else
                     "  note: no reviewed plan hash checked (pass --expected-plan-hash from `etch eco`)")
    elif summary.get("plan_hash") and summary["selected"] and not summary["blockers"]:
        lines.append(f"  plan hash {summary['plan_hash']}")
    if summary["applied"]:
        lines.append(f"applied {summary['selected']} change(s) to the {target}; the applied differences are gone")
    elif summary["blockers"]:
        lines.append("not applied: resolve the blockers first")
    elif not summary["selected"]:
        lines.append("schematic and PCB are in sync" if not operations else f"nothing to apply to the {target}")
    else:
        lines.append(f"plan only; rerun with --apply to update the {target}")
    return lines


def unique_slots(inventory: dict) -> list[dict]:
    """work.inventory slots, each path once (Windows paths compare case-insensitively). Hosts up to 1.8.0 list the
    slots of the work root's own _results twice."""
    seen: set[str] = set()
    slots = []
    for slot in inventory.get("slots") or []:
        key = str(slot.get("path", "")).rstrip("\\").lower()
        if key not in seen:
            seen.add(key)
            slots.append(slot)
    return slots


def clean(bridge: ManagedBridge, stager: etch_daily.Stager, *, older_than_days: float = 14.0, yes: bool = False,
          force: bool = False) -> dict:
    """``etch clean``: remove stale host work-root slots (only listed unless ``yes``).

    A slot is kept when it has a document open in Altium, was written within ``older_than_days``,
    or (unless ``force``) holds a design document whose host bytes differ from what this client last
    synced (unpulled host-side edits) or that this client never synced.
    """
    inventory = bridge.call("work.inventory", {})
    inventory = inventory.get("result", inventory)
    now = datetime.now(timezone.utc)
    remove, keep = [], []
    for slot in unique_slots(inventory):
        age = (now - datetime.fromisoformat(str(slot["newest_utc"]).replace("Z", "+00:00"))).total_seconds() / 86400
        row = {"path": slot["path"], "kind": slot["kind"], "age_days": round(age, 1), "size_bytes": slot["size_bytes"]}
        reason = None
        if slot.get("open_documents"):
            reason = "open in Altium"
        elif age < older_than_days:
            reason = f"used {age:.1f} days ago"
        elif not force:
            for document in slot.get("design_documents") or []:
                synced = stager.manifest.get(f"{slot['path']}\\{document['name']}")
                if synced is None:
                    reason = f"{document['name']} was never synced from this client (--force to remove)"
                    break
                if synced.lower() != str(document["sha256"]).lower():
                    reason = f"{document['name']} changed on the host and was not pulled (--force to remove)"
                    break
        (keep if reason else remove).append({**row, **({"reason": reason} if reason else {})})
    summary = {"removed" if yes else "would_remove": remove, "kept": keep,
               "bytes": sum(row["size_bytes"] for row in remove), "applied": bool(yes and remove)}
    if yes and remove:
        bridge.call("work.remove", {"paths": [row["path"] for row in remove]})
        for row in remove:
            stager.manifest.forget_under(row["path"])
    return summary


def protected_backups(files: list[str] | None) -> list[str]:
    """Backup paths named by local receipts or copper states (``<state>.checkpoints/index.json``): every string value
    ending in ``.bak``. The host keeps those (``kept_referenced``) on top of the sidecar receipts/journals it reads."""
    found: list[str] = []

    def walk(node) -> None:
        if isinstance(node, dict):
            for value in node.values():
                walk(value)
        elif isinstance(node, list):
            for value in node:
                walk(value)
        elif isinstance(node, str) and node.lower().endswith(".bak") and node not in found:
            found.append(node)

    for name in files or []:
        sources = [Path(name)]
        index = Path(str(name) + ".checkpoints") / "index.json"
        if index.is_file():
            sources.append(index)
        for source in sources:
            try:
                walk(json.loads(source.read_text(encoding="utf-8")))
            except (OSError, ValueError) as error:
                if source == index or source.suffix.lower() == ".json":
                    raise ValueError(f"--protect {source}: cannot read it as JSON ({error})") from error
    return found


def clean_backups(bridge: ManagedBridge, path: str, *, keep: int = 1, yes: bool = False,
                  protect: list[str] | None = None) -> dict:
    """``etch clean --backups PATH``: list (or with ``yes`` delete) older ``.etch-backups`` copies beside one host
    design file or folder, keeping the newest ``keep`` per document (work.backups.run). Never automatic: a deleted
    backup can no longer serve ``etch receipt restore`` or a checkpoint rollback that needs it, so a backup that a
    sidecar receipt/journal or a ``protect`` file names is never deleted (``kept_referenced``)."""
    if keep < 1:
        raise ValueError("--keep must be 1 or more")
    params: dict = {"path": path, "keep": keep, "delete": bool(yes)}
    names = protected_backups(protect)
    if names:
        params["protect"] = names
    reply = bridge.call("work.backups.run", params)
    return reply.get("result", reply)


def format_clean_backups(summary: dict) -> list[str]:
    deleted = summary.get("delete")
    verb = "deleted" if deleted else "would delete"
    count = summary.get("deleted_count", 0) if deleted else summary.get("candidate_count", 0)
    lines = [f"{verb} {count} backup(s), {summary.get('candidate_bytes', 0) / 1e6:.1f} MB in {summary.get('root')}; "
             f"keep {summary.get('keep')} per document"]
    for document in summary.get("documents", []):
        lines += [f"  - {row['name']}" for row in document.get("remove", [])]
        lines += [f"  = {name}" for name in document.get("kept", [])]
        lines += [f"  = {name} (still named by a receipt/checkpoint/journal)" for name in document.get("kept_referenced", [])]
    if summary.get("other"):
        lines.append(f"  untouched (not <file>.<timestamp>.bak): {len(summary['other'])}")
    lines += [f"  ! {row['name']}: {row['error']}" for row in summary.get("failed", [])]
    if not deleted and summary.get("candidate_count"):
        lines.append("rerun with --yes to delete them")
    return lines


def format_clean(summary: dict) -> list[str]:
    rows = summary.get("removed", summary.get("would_remove", []))
    verb = "removed" if "removed" in summary else "would remove"
    lines = [f"{verb} {len(rows)} slot(s), {summary['bytes'] / 1e6:.1f} MB; kept {len(summary['kept'])}"]
    lines += [f"  - {row['path']}  ({row['age_days']} d, {row['size_bytes'] / 1e6:.1f} MB)" for row in rows]
    lines += [f"  = {row['path']}  {row['reason']}" for row in summary["kept"]]
    if "would_remove" in summary and rows:
        lines.append("rerun with --yes to remove them")
    return lines


def _catalog_id(names: set[str]) -> str:
    return hashlib.sha256("\n".join(sorted(names)).encode()).hexdigest()[:12]


def version_check(bridge: ManagedBridge, health: dict | None = None, capabilities: dict | None = None) -> dict:
    """Compare this client's action catalogue (generated/actions.json) with the host's live one.

    ``status``: ``match``; ``host-older`` (the client knows actions the host lacks: `etch dev install`);
    ``client-older`` (the host serves actions this client lacks: install the matching etch package);
    ``diverged`` (both); ``state-drift`` (same names, but the host serves some in another maturity state, e.g.
    ``unavailable-altium-incompatible``: listed in ``state_drift``). ``detail`` names both versions, ``hint`` the fix.
    """
    health = health if health is not None else bridge.health()
    capabilities = capabilities if capabilities is not None else bridge.capabilities()
    # Test-only diagnostics of monorepo host builds (maturity "available-test-only") are not part of the shipped catalogue.
    host_rows = {str(entry["action"]): entry for entry in capabilities.get("actions", [])
                 if isinstance(entry, dict) and entry.get("action") and entry.get("maturity") != "available-test-only"}
    host_names = set(host_rows)
    client_rows = {str(entry["action"]): entry for entry in etch_resources.read_json("generated/actions.json")["actions"]}
    client_names = set(client_rows)
    # Same names can still hide a state change (an action the host serves as unavailable-altium-incompatible).
    # Hosts that send no maturity (old plugins) are compared by name only.
    state_drift = [{"action": name, "host": str(host_rows[name]["maturity"]), "client": client_rows[name].get("maturity")}
                   for name in sorted(host_names & client_names)
                   if host_rows[name].get("maturity") and host_rows[name]["maturity"] != client_rows[name].get("maturity")]
    client_only, host_only = sorted(client_names - host_names), sorted(host_names - client_names)
    worker = health.get("worker") if isinstance(health.get("worker"), dict) else {}
    try:
        commit = subprocess.run(["git", "-C", str(TOOL_ROOT), "rev-parse", "--short", "HEAD"], capture_output=True,
                                text=True, timeout=5, check=False).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        commit = ""
    client = f"client catalogue {_catalog_id(client_names)} ({len(client_names)} actions{', git ' + commit if commit else ''})"
    host = (f"host catalogue {_catalog_id(host_names)} ({len(host_names)} actions, worker {worker.get('version') or '?'} "
           f"{str(worker.get('sha256') or '?')[:12]})")
    status = ("state-drift" if not client_only and not host_only and state_drift
              else "match" if not client_only and not host_only else "host-older" if not host_only
              else "client-older" if not client_only else "diverged")
    drift_names = ", ".join(f"{row['action']} host {row['host']}, client {row['client']}" for row in state_drift[:3])
    hints = {"match": "",
             "state-drift": f"same actions, {len(state_drift)} in another state on the host ({drift_names}"
                            f"{' ...' if len(state_drift) > 3 else ''}): run `etch actions --live` for the reasons",
             "host-older": f"the host plugin is older (lacks {', '.join(client_only[:3])}{' ...' if len(client_only) > 3 else ''}): re-run `etch setup` on the host (installs the matching plugin)",
             "client-older": f"this client is older (lacks {', '.join(host_only[:3])}{' ...' if len(host_only) > 3 else ''}): install the etch package that matches the host plugin (or update your source checkout)",
             "diverged": f"client and host differ both ways ({len(client_only)} client-only, {len(host_only)} host-only actions): "
                         "update the client (install the matching etch package), then re-run `etch setup` on the host if it is still behind"}
    return {"status": status, "client": client, "host": host, "client_only": client_only, "host_only": host_only,
            "state_drift": state_drift,
            "detail": f"{client}; {host}" if status != "match" else f"{client} = host", "hint": hints[status]}


def version_warning(bridge: ManagedBridge, state_dir: Path) -> str | None:
    """One WARNING line when client and host versions differ. Runs before every ordinary CLI command, so the
    result is cached per host worker build + client catalogue + host process identity from ``/v1/health``
    (instance, process_id, worker generation and load time): a hit makes no ``/v1/capabilities`` call; a new
    Altium process or worker generation fetches the capabilities once, so a host state change (e.g. after an
    Altium update) warns again. A state change inside one process + generation is out of scope here:
    ``etch doctor`` and ``etch actions --live`` always re-check."""
    health = bridge.health()
    worker = health.get("worker") if isinstance(health.get("worker"), dict) else {}
    client_id = _catalog_id({str(entry["action"]) for entry in etch_resources.read_json("generated/actions.json")["actions"]})
    process = ":".join(str(value if value is not None else "") for value in (
        health.get("instance_id"), health.get("process_id"), worker.get("generation"), worker.get("loaded_utc")))
    key = f"{worker.get('sha256')}:{client_id}:{process}"
    cache = state_dir / "version-check.json"
    try:
        known = json.loads(cache.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        known = {}
    if worker.get("sha256") and isinstance(known, dict) and known.get("key") == key:
        return known.get("line")
    capabilities = bridge.capabilities()
    host_states = {f"{entry['action']}={entry.get('maturity') or ''}" for entry in capabilities.get("actions", [])
                   if isinstance(entry, dict) and entry.get("action")}
    result = version_check(bridge, health, capabilities)
    line = None if result["status"] == "match" else f"etch: WARNING: version mismatch: {result['detail']}; {result['hint']}"
    if worker.get("sha256"):
        cache.parent.mkdir(parents=True, exist_ok=True)
        cache.write_text(json.dumps({"key": key, "states": _catalog_id(host_states), "line": line}), encoding="utf-8")
    return line


def default_port(url) -> int:
    """The port a split URL connects to: its own, else 443 for https and 80 for http."""
    return url.port or (80 if url.scheme == "http" else 443)


def server_proof_row(bridge_factory: Callable[[], ManagedBridge], settings, add) -> ManagedBridge | None | bool:
    """The same server identity check `etch status` runs before it sends the token (F4): an open port is not
    enough, the listener must prove it holds this client's token. Returns the bridge, None when the check does
    not apply (https with a pinned CA; an ok row says so) or the client cannot be built yet, False after a red row."""
    if not managed_bridge.server_proof_needed(settings.url, settings.ca_file):
        add("ok", "server proof", "not needed: https with the pinned host certificate, so TLS already proves the "
            "listener (the token proof is for other URLs)")
        return None
    try:
        bridge = bridge_factory()
    except (OSError, ValueError):
        return None                             # the config row already names what is missing
    try:
        cap = managed_bridge.HEALTH_PRECHECK_TIMEOUT_CAP_S
        managed_bridge._check_server_proof(bridge.base_url.rstrip("/"), bridge.token,
                                           instance_id=bridge.instance_id, ca_file=bridge.ca_file,
                                           timeout=min(getattr(bridge, "timeout_s", cap), cap))
    except ManagedBridgeError as exc:
        error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
        error = error if isinstance(error, dict) else {}
        loopback = (etch_platform.unregistered_loopback_hint(settings.url, settings.server_config)
                    if settings.local and exc.status in (0, 503) else None)
        if loopback:
            add("fail", "listener", f"{error.get('code')}: {error.get('message')} on the loopback prefix", loopback)
            return False
        add("fail", "server proof", f"{error.get('code')}: {error.get('message')}",
            "another program may hold the port, or the plugin is older or its server.json invalid: close that "
            "program or start Altium with the etch plugin (`etch setup` repairs)")
        return False
    add("ok", "server proof", "the listener proved it holds this client's token")
    return bridge


def instance_mismatch_hint(profile_url: str, instance_id: str, actual_instance: Any) -> str:
    """The `etch doctor` hint when ``/v1/health`` names another instance than the selected profile. A named
    instance's url without its ``/instances/<id>`` path (profiles stored by `etch setup --connect -` before 1.8.3)
    reaches the host's default listener: say exactly that and give the url to use."""
    if instance_id != "default" and "/instances/" not in (urlsplit(profile_url).path or ""):
        return (f"the profile url {profile_url} has no /instances/{instance_id} path, so it reaches the host's "
                f"{actual_instance or 'default'} instance; set url to {profile_url.rstrip('/')}/instances/{instance_id} "
                "in this instance's config.json (or re-run `etch setup --connect -` with this etch); no jobs submitted")
    return "check --instance and its configured URL; no jobs submitted"


def ignored_work_roots_check(plugin_config: Any) -> tuple[str, str, str, str] | None:
    """`etch doctor` row when the plugin ignored additionalWorkRoots entries (outside allowedRoots or not a plain
    folder): they are never granted and the plugin keeps serving; the host diagnostic names each one."""
    count = plugin_config.get("ignored_work_roots") if isinstance(plugin_config, dict) else None
    if not isinstance(count, int) or isinstance(count, bool) or count <= 0:
        return None
    return ("warn", "work roots", f"the plugin ignores {count} additionalWorkRoots entr{'y' if count == 1 else 'ies'} "
            "of server.json (not a plain folder inside allowedRoots); they are never granted",
            "see server-config-ignored-work-roots.txt in the instance's plugin folder on the host, then remove the "
            "entry from server.json or add its folder to allowedRoots")


def doctor(bridge_factory: Callable[[], ManagedBridge]) -> list[dict]:
    """``etch doctor``: connection, TLS, auth/signing, host readiness and hygiene, each with a hint."""
    import socket
    import ssl
    from urllib.parse import urlsplit
    from email.utils import parsedate_to_datetime
    from .managed_bridge import urlopen  # no proxy for loopback (F3)

    checks: list[dict] = []

    def add(status: str, name: str, detail: str, hint: str = "") -> None:
        checks.append({"status": status, "check": name, "detail": detail, "hint": hint})

    settings = etch_daily.load_settings()
    config_hint = f"run `etch setup`, or see docs/CLIENTS-AND-MCP.md \"Configuration\" (config {settings.config_path})"
    platform_rows(settings, add)
    from .etch_mcp_config import access_check, roots_check
    add(*roots_check())
    add(*access_check())
    from .etch_update import doctor_row as update_row
    add(*update_row())
    from .etch_setup import path_check
    if row := path_check():
        add(*row)
    if not settings.url:
        add("fail", "config", "no host url" if not settings.local else f"no listener url ({settings.server_config})",
            "run `etch setup`" if settings.local else config_hint)
        return checks
    if settings.local:
        server = local_server_facts(settings)
        if server:
            from .etch_host_config import allowed_roots_check
            add(*allowed_roots_check(server.get("allowed_roots") or []))
        from .etch_setup import plugin_registration_check
        if row := plugin_registration_check():
            add(*row)
        missing = [] if settings.token_file or server.get("has_token") else ["token (server.json bearerToken)"]
        if settings.url.startswith("https:") and not settings.ca_file:
            missing.append(f"CA ({etch_platform.LOCAL_CERTIFICATE} or ETCH_CA_FILE)")
    else:
        missing = [label for label, path in (("token", settings.token_file), ("hmac secret", settings.hmac_secret_file),
                                             ("CA", settings.ca_file)) if not path or not Path(path).expanduser().is_file()]
    add("fail" if missing else "ok", "config", f"url {settings.url}" + (f"; missing {', '.join(missing)}" if missing else ""),
        config_hint if missing else "")
    url = urlsplit(settings.url)
    port = default_port(url)
    try:
        socket.create_connection((url.hostname, port), timeout=3).close()
        add("ok", "network", f"{url.hostname}:{port} reachable")
    except OSError as exc:
        if settings.local and (loopback := etch_platform.unregistered_loopback_hint(settings.url, settings.server_config)):
            add("fail", "listener", f"{url.hostname}:{port} unreachable ({exc}) on the loopback prefix", loopback)
            return checks
        add("fail", "network", f"{url.hostname}:{port} unreachable ({exc})",
            "is Altium running here with the etch plugin loaded? (`etch setup` repairs)" if settings.local else
            "is the host running Altium with the etch plugin, and is this client on its network and in its client allowlist (`etch setup --allow-remote`)?")
        return checks
    if url.scheme == "https" and settings.ca_file:
        try:
            context = etch_platform.ssl_context(settings.ca_file)
            with socket.create_connection((url.hostname, port), timeout=5) as raw, \
                    context.wrap_socket(raw, server_hostname=url.hostname) as tls:
                expires = datetime.fromtimestamp(ssl.cert_time_to_seconds(tls.getpeercert()["notAfter"]), timezone.utc)
            days = (expires - datetime.now(timezone.utc)).days
            add("warn" if days < 30 else "ok", "tls", f"certificate verified, expires in {days} days",
                "renew the host listener certificate and copy the new CA to ~/.config/etch/host-ca.pem" if days < 30 else "")
        except (OSError, ssl.SSLError, KeyError) as exc:
            mismatch = local_tls_mismatch(settings, url.hostname, port) if settings.local else None
            add("fail", "tls", *(mismatch or (str(exc), "the host certificate does not match ~/.config/etch/host-ca.pem; "
                                                       "copy the current CA")))
            return checks
    bridge = server_proof_row(bridge_factory, settings, add)
    if bridge is False:
        return checks
    try:
        with urlopen(settings.url.rstrip("/") + "/v1/health", timeout=5,
                     context=etch_platform.ssl_context(settings.ca_file) if settings.ca_file else None) as response:
            health = json.loads(response.read())
            server_time = response.headers.get("Date")
        actual_instance = health.get("instance_id")
        if actual_instance != settings.instance_id and not (actual_instance is None and settings.instance_id == "default"):
            add("fail", "instance", "endpoint identity does not match selected profile",
                instance_mismatch_hint(settings.url, settings.instance_id, actual_instance))
            return checks
        add(*worker_check(health.get("worker") or {}))
        if row := worker_build_check(health.get("worker") or {},
                                     local_release=__version__ if etch_daily.is_local_mode() else None):
            add(*row)
        if row := host_build_check(health):
            add(*row)
        add(*pause_check(health))
        plugin_config = health.get("config")
        if isinstance(plugin_config, dict) and plugin_config.get("status") == "invalid":
            add("fail", "plugin config", f"{plugin_config.get('error_code')}: {plugin_config.get('error')}; the plugin refuses "
                "authenticated requests", "fix server.json on the host (see the `roots` row), or restore its backup")
        if row := ignored_work_roots_check(plugin_config):
            add(*row)
        notifications = health.get("notifications")
        if isinstance(notifications, dict):
            if notifications.get("subscribed"):
                add("ok", "notifications", f"subscribed; {notifications.get('received')} received, {notifications.get('saves_routed')} save(s) routed")
            else:
                add("warn", "notifications", f"not subscribed ({notifications.get('last_error') or 'pending'}); saves fall back to polling",
                    "wait a few seconds after an Altium start, then run etch doctor again")
        warm = health.get("warm_up")
        if isinstance(warm, dict):
            add(*warm_up_row(warm))
        recycle = health.get("idle_recycle")
        if isinstance(recycle, dict):
            add("ok", "restart", (f"nightly restart on ({recycle.get('window')}); last check: {recycle.get('last_decision')}"
                                  if recycle.get("enabled") else "nightly Altium restart off (server.json idleRecycleEnabled)"))
        if server_time:
            skew = abs((parsedate_to_datetime(server_time) - datetime.now(timezone.utc)).total_seconds())
            add("warn" if skew > 60 else "ok", "clock", f"host clock differs by {skew:.0f} s",
                "sync the host and client clocks; signed requests are rejected when clocks drift apart" if skew > 60 else "")
    except (OSError, ValueError) as exc:
        add("fail", "health", str(exc), "the listener is down: is Altium running? (watchdog task EtchPluginLaunch)")
        return checks
    bridge = bridge or bridge_factory()
    try:
        versions = version_check(bridge, health)
        add("ok" if versions["status"] == "match" else "warn", "versions", versions["detail"], versions["hint"])
    except Exception as exc:          # an old host without /v1/capabilities must not stop the rest of doctor
        add("warn", "versions", f"cannot compare client and host catalogues ({exc})", "re-run `etch setup` on the host (installs the matching plugin) if the host is old")
    ready = bridge.ready()
    policy = ready.get("dialog_policy") or {}
    if ready.get("status") != "ready":
        add("fail", "ready", f"Altium is {ready.get('status')}", "wait for startup or check the Altium screen on the host")
    elif policy.get("hard_stop") or policy.get("requires_operator_attention"):
        add("fail", "dialogs", "a dialog latched automation", "look at the Altium screen on the host, then: etch dialog clear")
    else:
        add("ok", "ready", "Altium ready, no dialog latched")
    add(*export_on_save_check(bridge))
    try:
        inventory = bridge.call("work.inventory", {})
        inventory = inventory.get("result", inventory)
        size = sum(slot["size_bytes"] for slot in unique_slots(inventory))
        add("ok", "auth", "token and request signing accepted (work.inventory job)")
        add("warn" if size > 20e9 else "ok", "work root", f"{len(unique_slots(inventory))} slot(s), {size / 1e9:.1f} GB",
            "etch clean --yes" if size > 20e9 else "")
    except ManagedBridgeError as exc:
        error = exc.payload.get("error") if isinstance(exc.payload, dict) else {}
        code = (error or {}).get("code")
        if code == "UNKNOWN_ACTION":
            add("fail", "version", "the host runs an older etch build without work.inventory", "re-run `etch setup` on the host (installs the matching plugin)")
        else:
            add("fail", "auth", f"{exc.status} {code}",
                "token or hmac-secret in ~/.config/etch does not match the host's server.json")
        return checks
    # The Altium build: which actions its API still serves, and which write families are qualified on it
    # (self test, maintainer list or manual). Replaces the whole-build byte gate of earlier versions.
    from . import etch_compat
    add(*etch_compat.doctor_check(bridge))
    re_overlay_check(bridge, add)
    return checks


def local_tls_mismatch(settings: etch_daily.EtchSettings, host: str, port: int, *,
                       fetch: Callable[[str, int], bytes] | None = None) -> tuple[str, str] | None:
    """Local mode, failed TLS check: (detail, hint) naming the thumbprint the listener serves and the one in the
    certificate file, or None when they agree or either cannot be read."""
    import ssl

    from . import etch_remote
    try:
        served = etch_remote.certificate_thumbprint((fetch or etch_remote.fetch_certificate)(host, port))
        on_file = etch_remote.certificate_thumbprint(Path(settings.ca_file).expanduser().read_bytes())
    except (OSError, ValueError, ssl.SSLError, etch_remote.RemoteSetupError):
        return None
    if served == on_file:
        return None
    clients = [str(entry).strip() for entry in local_server_facts(settings).get("allowed_clients") or []
               if str(entry).strip() and not loopback_only_entry(str(entry))]
    allow = " ".join(f"--allow-remote {entry}" for entry in clients) or "--allow-remote <client address>"
    return (f"the listener on {host}:{port} serves certificate {served}, but {settings.ca_file} holds {on_file}",
            f"from an administrator terminal on this host run `etch setup {allow}`: it rewrites {settings.ca_file} and "
            f"its receipt from the bound certificate {served} (no new certificate; remote clients keep their pin)")


def local_server_facts(settings: etch_daily.EtchSettings) -> dict:
    """Non-secret facts of the local plugin server.json ({} when unreadable)."""
    try:
        return etch_platform.listener_facts(Path(settings.server_config)) if settings.server_config else {}
    except (OSError, ValueError):
        return {}


def remote_clients_without_signing(facts: dict) -> list[str]:
    """Non-loopback allowedClientAddresses of a server.json that does not require signed requests ([] when fine).
    Mirrors the plugin's RequestSignatureCore.RemoteWithoutSigningProblem; an entry that does not parse counts."""
    if facts.get("signed"):
        return []
    return [str(entry).strip() for entry in facts.get("allowed_clients") or []
            if str(entry).strip() and not loopback_only_entry(str(entry))]


def loopback_only_entry(entry: str) -> bool:
    """Whether every address an allowedClientAddresses entry admits is loopback (RequestSignatureCore.IsLoopbackOnlyEntry):
    IPv4 127.x.y.z with no prefix or /8../32, or ::1 with no prefix or /128. ``127.0.0.1/1`` admits half of IPv4 and
    is remote; a malformed entry or prefix is remote too (fail closed)."""
    import ipaddress
    text = entry.strip()
    host, slash, digits = text.partition("/")
    try:
        address = ipaddress.ip_address(host)
    except ValueError:
        return False
    if slash:
        if not (digits.isascii() and digits.isdigit()) or len(digits) > 3 or not 1 <= int(digits) <= address.max_prefixlen:
            return False
        prefix = int(digits)
    else:
        prefix = None
    if address.version == 4:
        return address.packed[0] == 127 and (prefix is None or prefix >= 8)
    return address == ipaddress.IPv6Address("::1") and prefix in (None, 128)


def platform_rows(settings: etch_daily.EtchSettings, add: Callable[..., None]) -> None:
    """Doctor rows for the connection mode and OS-specific prerequisites (additive, before `config`)."""
    import platform
    import sys
    os_name = {"darwin": "macOS", "win32": "Windows", "linux": "Linux"}.get(sys.platform, sys.platform)
    add("ok", "mode", f"{settings.mode} - {settings.mode_reason} ({os_name}, Python {platform.python_version()}; "
                      f"config {etch_platform.display_path(settings.config_path.parent)})")
    if settings.local:
        if not etch_platform.is_windows():
            add("fail", "platform", "local mode needs the Windows machine running Altium",
                "unset ETCH_MODE / config \"mode\", or set ETCH_MODE=remote")
            return
        server = Path(settings.server_config or "")
        if not server.is_file():
            add("fail", "plugin", f"no plugin config at {server}", "install the plugin: etch setup")
            return
        try:
            facts = etch_platform.listener_facts(server)
        except (OSError, ValueError) as exc:
            add("fail", "plugin", f"cannot read {server} ({type(exc).__name__})",
                "run etch as the user Altium runs as, or grant it read access to that file")
            return
        roots = ", ".join(facts.get("allowed_roots") or []) or "none"
        add("ok", "plugin", f"listener {facts.get('url')}; allowed roots {roots}",
            "projects must live under an allowed root (server.json allowedRoots)")
        remote = remote_clients_without_signing(facts)
        if remote:
            add("fail", "signing", f"remote clients are allowed ({', '.join(remote)}) but signed requests are off: the bearer "
                "token alone would authorize them, and the plugin refuses this server.json (CONFIG_INVALID)",
                "re-run `etch setup --allow-remote <addresses>` on the host (turns signing on) or "
                "`etch setup --revoke-remote --all`")
        return
    if settings.url and settings.url.startswith("https://") and not (
            settings.hmac_secret_file or os.environ.get("ETCH_HMAC_SECRET")):
        add("fail", "signing", "remote https listener but no signing secret configured: the host requires signed requests",
            "paste the host's etch-connect/1 line into `etch setup --connect -` (it carries the signing secret)")
    if settings.url and not settings.url.startswith(("http://127.0.0.1", "http://localhost", "https://")):
        add("warn", "transport", f"{settings.url} is plain http to another host", "use the host's https listener")
    if etch_site.host_ssh_configured() and etch_platform.find_tool("ssh") is None:
        # Developer-only row: shown only when an ssh target (host_ssh) is configured.
        add("warn", "ssh", "a developer ssh target is configured but no ssh client is on PATH: etch dev / tunnels unavailable",
            "install the OpenSSH client" + (" (Windows: Settings > Optional features)" if etch_platform.is_windows() else ""))


def native_bindings_row(status: dict, add: Callable[..., None]) -> None:
    """Row native_bindings, only on an Altium build newer than this etch's table: what resolved automatically,
    what the plugin found and proved itself, what came from a signed update, and what stays off."""
    if status.get("table_source") != "automatic":
        return
    summary = status.get("summary") or {}
    sources = summary.get("sources") or {}
    update = status.get("signed_update") or {}
    off, pending = status.get("off") or {}, status.get("pending_validation") or []
    detail = (f"Altium {status.get('altium_version')} is newer than this etch: {sources.get('automatic', 0)} resolved by name, "
              f"{sources.get('self-discovered', 0)} self-discovered, {sources.get('signed-update', 0)} from the signed update"
              + (f" (serial {update.get('serial')})" if update.get("serial") else "") + f", {len(off)} off")
    if pending:
        detail += f" ({len(pending)} awaiting live validation)"
    add("ok" if not off else "warn", "native_bindings", detail,
        "" if not off else "run `etch update check`, then `etch upgrade check` (finds and proves what it can on this build)")


def re_overlay_check(bridge: ManagedBridge, add: Callable[..., None]) -> None:
    """Row re_overlay: the worker's private-overlay state. Absent is normal for a public build; with
    ETCH_EXPECT_RE_OVERLAY=1, config or site "expect_re_overlay": true (owner hosts) absence fails, which catches
    a public build on such a host."""
    expect = etch_site.expect_re_overlay()
    try:
        status = bridge.call("system.native_bindings.status", {"operations": []})
        overlay = status.get("result", status).get("re_overlay")
        native_bindings_row(status.get("result", status), add)
    except ManagedBridgeError as exc:
        add("fail" if expect else "warn", "re_overlay", f"unknown ({exc.status})", "re-run `etch setup` on the host (installs the matching plugin)")
        return
    if not isinstance(overlay, dict):
        add("fail" if expect else "warn", "re_overlay", "unknown (the host build predates re_overlay reporting)", "re-run `etch setup` on the host (installs the matching plugin)")
    elif overlay.get("present"):
        add("ok", "re_overlay", f"present (version {overlay.get('version')}, contract {overlay.get('contract')})")
    else:
        unavailable, degraded = len(overlay.get("unavailable_actions") or []), len(overlay.get("degraded_actions") or [])
        reason = f"; {overlay['rejected_reason']}" if overlay.get("rejected_reason") else ""
        add("fail" if expect else "ok", "re_overlay",
            f"absent (public build): {unavailable} actions unavailable, {degraded} degraded{reason}",
            "this machine expects the RE overlay (ETCH_EXPECT_RE_OVERLAY / expect_re_overlay) but the worker has none: deploy the overlay build" if expect else "")
        add("warn", ACTIVE_BAR_CHECK, ACTIVE_BAR_DETAIL, ACTIVE_BAR_HINT)


#: Public builds render whole SchDoc sheets from the editor canvas, which refuses while Altium's Active Bar covers it
#: (RENDER_CANVAS_OBSCURED). Advisory only: etch never changes the Active Bar or other user preferences.
ACTIVE_BAR_CHECK = "render_canvas_active_bar"
ACTIVE_BAR_DETAIL = ("public build: whole-sheet schematic renders are canvas captures and refuse (RENDER_CANVAS_OBSCURED) "
                     "while Altium's Active Bar is visible over the schematic canvas")
ACTIVE_BAR_HINT = "hide the Active Bar in the Schematic editor (View menu -> Toolbars, or right-click the toolbar area)"


def active_bar_advisory(checks: list[dict]) -> str | None:
    """The one-line Active Bar advisory for `etch setup`, when doctor raised it."""
    row = next((check for check in checks if check.get("check") == ACTIVE_BAR_CHECK), None)
    return None if row is None else f"advisory: {row['detail']}; {row['hint']}"


def format_doctor(checks: list[dict]) -> list[str]:
    lines = [f"{check['status']:<4}  {check['check']:<10} {check['detail']}" + (f"\n      -> {check['hint']}" if check["hint"] else "")
             for check in checks]
    from .etch_cli_ux import doctor_summary
    lines.append("doctor: " + doctor_summary(checks))
    return lines


def sync(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, drc: bool = False,
         apply_eco: bool = False, outputs_package: str | None = None, destination: Path | None = None,
         log: Callable[[str], None], allow_project_changes: bool = False) -> dict:
    """``etch sync``: the daily project round trip in one call.

    1. pull host-side changes into the project folder (local edits are kept, conflicts reported),
    2. schematic -> PCB ECO preview (applied with ``apply_eco``), 3. compile/ERC (and DRC with
    ``drc``, on the updated PCB), 4. optional output package. Returns one summary; ``passed`` is false when the
    compile/DRC fails, differences remain unapplied, or the copper-layer check fails.
    """
    local = Path(project).expanduser().resolve()
    if not local.is_file():
        raise ValueError("etch sync needs a local .PrjPcb")
    summary: dict = {"project": local.name}
    if stager.remote_sha256(etch_daily.slot_path(stager.settings, local)) is not None:
        pulled = etch_daily.pull_project(stager, local)
        summary["pull"] = {"downloaded": pulled.get("downloaded"), "conflicts": pulled.get("conflicts")}
        if pulled.get("conflicts"):
            log(f"sync: {len(pulled['conflicts'])} file(s) changed both here and on the host; kept the local copy: "
                + ", ".join(pulled["conflicts"]))
    # ECO before the check, so DRC sees the updated PCB. The ECO plan compiles by itself; a
    # compile failure is recorded and the check below shows the ERC messages.
    pcbs, missing = _listed_pcbdocs(local)
    if len(pcbs) == 1 and not missing:
        try:
            planned = eco(bridge, stager, str(local), apply=apply_eco, log=log)
            summary["eco"] = {"differences": len(planned["operations"]), "selected": planned["selected"],
                              "blockers": len(planned["blockers"]), "applied": planned["applied"]}
        except ManagedBridgeError as exc:
            error = exc.payload.get("error") if isinstance(exc.payload, dict) else {}
            summary["eco"] = {"differences": 0, "selected": 0, "blockers": 1, "applied": False,
                              "error": (error or {}).get("code") or str(exc.status)}
    else:
        log(f"sync: ECO skipped (the project lists {len(pcbs)} PcbDoc files, {len(missing)} missing; "
            "run etch eco --pcb NAME)")
    checked = check(bridge, stager, str(local), drc=drc)
    summary["check"] = {"passed": checked["passed"], "errors": checked["errors"], "warnings": checked["warnings"],
                        "drc": [{key: item[key] for key in ("pcb", "passed", "violations")} for item in checked["drc"]]}
    if outputs_package:
        produced = output_package(bridge, stager, str(local), outputs_package,
                                  destination=destination or etch_daily.caller_path(Path("etch-outputs") / local.stem), log=log,
                                  allow_project_changes=allow_project_changes)
        summary["outputs"] = {"files": produced["files"], "passed": produced["passed"],
                              "media": [run["medium"] for run in produced["outputs"]]}
    pending = summary.get("eco", {})
    summary["passed"] = (checked["passed"] and not pending.get("blockers")
                         and (not pending.get("selected") or pending.get("applied"))
                         and summary.get("outputs", {}).get("passed", True))
    return summary


def format_sync(summary: dict) -> list[str]:
    lines = []
    if "pull" in summary:
        pull = summary["pull"]
        lines.append(f"pull:    {len(pull['downloaded'] or [])} file(s) from the host"
                     + (f", {len(pull['conflicts'])} conflict(s) kept local" if pull.get("conflicts") else ""))
    if "eco" in summary:
        eco_ = summary["eco"]
        state = (f"FAILED ({eco_['error']})" if eco_.get("error") else "applied" if eco_["applied"]
                 else "in sync" if not eco_["selected"] else "pending: etch eco --apply")
        lines.append(f"eco:     {eco_['differences']} difference(s), {eco_['selected']} to apply, {state}")
    check_ = summary["check"]
    lines.append(f"check:   {'ok' if check_['passed'] else 'FAILED'}  {check_['errors']} error(s), {check_['warnings']} warning(s)"
                 + "".join(f"; DRC {item['pcb'].rsplit(chr(92), 1)[-1]} {item['violations']} violation(s)" for item in check_["drc"]))
    if "outputs" in summary:
        out = summary["outputs"]
        lines.append(f"outputs: {out['files']} file(s) ({', '.join(out['media'])})" + ("" if out["passed"] else "  COPPER CHECK FAILED"))
    lines.append("sync " + ("ok" if summary["passed"] else "needs attention"))
    return lines


def format_check(summary: dict, *, limit: int = 40) -> list[str]:
    lines = [f"compile: {'ok' if summary['compiled'] else 'FAILED'}  {summary['errors']} error(s), {summary['warnings']} warning(s)"]
    hidden = summary.get("suppressed") or {}
    if hidden.get("errors") or hidden.get("warnings"):
        lines[0] += f"  (suppressed: {hidden.get('errors', 0)} error(s), {hidden.get('warnings', 0)} warning(s))"
    for message in summary["messages"][:limit]:
        lines.append(f"  {message['severity']:<8} {str(message['document'] or '-'):<28} {message['text']}")
    if len(summary["messages"]) > limit:
        lines.append(f"  ... {len(summary['messages']) - limit} more (--json for all)")
    for item in summary["drc"]:
        name = item["pcb"].rsplit("\\", 1)[-1]
        lines.append(f"drc {name}: {'passed' if item['passed'] else 'FAILED'}  {item['violations']} violation(s)")
        for rule, count in list(item["by_rule"].items())[:limit]:
            lines.append(f"  {count:>5}  {rule}")
    lines.append("check " + ("passed" if summary["passed"] else "FAILED"))
    return lines


def outputs(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, outjob: str, *,
            medium: str | None, kind: str, destination: Path, strict: bool = False,
            log: Callable[[str], None] | None = None) -> dict:
    """Run one OutJob container on the host and download the freshly generated files.

    An output whose installed Altium exporter is broken (today: Altium's IPC-2581 extension on some builds) is
    skipped by the plugin with a warning; the warnings are returned and logged loudly. ``strict`` fails instead."""
    native, directory, _ = _native_project(stager, project)
    if _bare_name(outjob):
        # A bare name is the project's own OutJob: resolve it in the project's directory (staged with a local
        # project, already on the host otherwise), never against the client's or the host worker's cwd.
        native_outjob = f"{directory}\\{outjob}"
    elif etch_daily.is_local_file(outjob):
        local_outjob = Path(outjob).expanduser().resolve()
        native_outjob = etch_daily.slot_path(stager.settings, local_outjob)
        stager.push_input(local_outjob, native_outjob)
    else:
        native_outjob = outjob
    stem = native_outjob.rsplit("\\", 1)[-1].rsplit(".", 1)[0]
    output_directory = f"{directory}\\.etch-outputs\\{stem}"
    result = bridge.run_outjob(native, native_outjob, output_directory, output_kind=kind, output_medium=medium,
                               strict_outputs=strict)
    result = result.get("result", result)
    warnings = output_warnings(result)
    for line in format_output_warnings(warnings):
        (log or (lambda text: print(text, file=sys.stderr)))(line)
    downloaded = []
    for item in result.get("files") or []:
        path = str(item.get("path") if isinstance(item, dict) else item)
        digest = item.get("sha256") if isinstance(item, dict) else None
        if not digest:
            continue
        digest = str(digest).split(":")[-1]
        relative = path[len(output_directory):].lstrip("\\") if path.lower().startswith(output_directory.lower()) else path.rsplit("\\", 1)[-1]
        target = destination / Path(*relative.split("\\"))
        bridge.download_artifact(path, digest, target)
        downloaded.append({"file": str(target), "bytes": target.stat().st_size})
    return {"project": native, "outjob": native_outjob, "medium": medium, "output_directory": output_directory,
            "files": downloaded, "warnings": warnings, "bom_report_outputs": list(result.get("bom_report_outputs") or [])}


def _bare_name(path: str) -> bool:
    """True for a plain file name (no directory part, no drive): ``etch outputs --outjob Fab.OutJob``."""
    return bool(path) and not any(sep in path for sep in ("/", "\\", ":")) and path not in (".", "..")


def output_warnings(result: dict) -> list[dict]:
    """The plugin's skipped-output warnings of one ``outjob.run`` result (older plugins send none)."""
    rows = result.get("warnings") or []
    return [row for row in rows if isinstance(row, dict) and row.get("code")]


def format_output_warnings(warnings: list[dict]) -> list[str]:
    """Loud, one-block text for skipped outputs (stderr)."""
    lines = []
    for row in warnings:
        module = row.get("exporter_module") or {}
        where = f" (exporter {module.get('path')}, file date {module.get('file_date_utc')})" if module.get("path") else ""
        lines.append(f"WARNING {row['code']}: output '{row.get('output')}' was SKIPPED, no file was written{where}.")
        lines.append(f"  {row.get('message') or ''} Missing: {row.get('missing') or '?'}")
        lines.append("  Use --strict-outputs to fail instead.")
    return lines


#: `etch outputs --package`: (OutJob role, medium, container kind, optional) per package. An optional medium runs
#: only when the OutJob declares it (etch's own package OutJobs do; a template may not).
OUTPUT_PACKAGES = {
    "fab": (("Fabrication", "Fabrication", "folder", False), ("Fabrication", "ODB", "folder", True),
            ("Fabrication", "IPC2581", "folder", True)),
    "assembly": (("Assembly", "AssemblyData", "folder", False), ("Assembly", "BOM", "folder", False)),
    "docs": (("Assembly", "Documentation", "pdf", False), ("Assembly", "AssemblyDrawing", "pdf", False),
             ("Fabrication", "PDF", "pdf", False)),
}
#: Packages made of other packages.
PACKAGE_GROUPS = {"manufacturing": ("fab", "assembly"), "all": ("fab", "assembly", "docs")}
#: Outputs of the OutJob etch makes through Altium (outjob.outputs.apply) when the project has none for a role.
#: IPC-2581 sits in its own container: outjob.run refuses it for boards with negative planes and skips it while
#: Altium's installed exporter cannot run, and neither may stop the Gerber/drill container.
NATIVE_PACKAGE_OUTPUTS = {
    "Fabrication": ({"kind": "gerber", "container": "Fabrication"}, {"kind": "nc-drill", "container": "Fabrication"},
                    {"kind": "odb", "container": "ODB"}, {"kind": "ipc-2581", "container": "IPC2581"}),
    "Assembly": ({"kind": "pick-place", "container": "AssemblyData"}, {"kind": "step", "container": "AssemblyData"},
                 {"kind": "bom-report", "container": "BOM"}, {"kind": "bom-report-xlsx", "container": "BOM"},
                 {"kind": "bom", "container": "BOM"}),
}
#: Output names of the BOM report etch makes; used only when the run did not name its BOM report outputs.
_BOM_REPORT_NAMES = ("Bill of Materials", "Bill of Materials (Excel)")
#: Error codes of an optional medium that are reported as a loud warning instead of failing the package.
_OPTIONAL_MEDIUM_SKIPS = ("OUTPUT_MEDIUM_NOT_DECLARED", "IPC2581_")
#: Altium's copper Gerber extensions: top, bottom, mid signal layers, internal planes.
_COPPER_GERBER = re.compile(r"\.(GTL|GBL|G\d+|GP\d+)$", re.IGNORECASE)
#: Template OutJobs (<role>.OutJob, e.g. Fabrication.OutJob) are optional and explicit: `etch outputs --templates DIR`
#: or ETCH_OUTJOB_TEMPLATES. Without one, etch makes a missing package OutJob through Altium itself.
OUTJOB_TEMPLATES: Path | None = None


def outjob_templates(explicit: str | Path | None = None) -> Path | None:
    value = explicit or OUTJOB_TEMPLATES or os.environ.get("ETCH_OUTJOB_TEMPLATES")
    return Path(value).expanduser() if value else None


def output_package(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, package: str, *,
                   destination: Path, log: Callable[[str], None], allow_project_changes: bool = False,
                   templates: str | Path | None = None, strict: bool = False) -> dict:
    """Run a project's fabrication and/or assembly OutJob media and download the files.

    ``project`` is a local .PrjPcb (staged to the host) or a host .PrjPcb path. Both steps that change the
    project need ``allow_project_changes`` and are refused otherwise, before anything is written: a missing OutJob
    is copied in from the template folder when one is given (``templates``, see ``outjob_templates``; local projects
    only), else Altium makes it (``outjob.outputs.apply``: <project>-<role>.OutJob with Gerber, NC drill, ODB++ and
    IPC-2581, or pick and place, STEP, the assembly BOM report (CSV and Excel) and the Simple BOM); an OutJob whose medium is not yet bound to the project is attached and
    bound on the host once. For a local project the updated OutJob and project file are pulled back (review them in
    git like any other project change).
    """
    local: Path | None = None
    if etch_daily.is_local_file(project):
        local = Path(project).expanduser().resolve()
    elif not project.lower().endswith(".prjpcb"):
        raise ValueError("etch outputs --package needs a local or host .PrjPcb")
    runs = []
    copper = None
    bom = None
    names = PACKAGE_GROUPS.get(package, (package,))
    template_dir = outjob_templates(templates)
    outjobs = _project_outjobs(bridge, stager, project, local)
    for role, medium, kind, optional in (item for name in names for item in OUTPUT_PACKAGES[name]):
        found = sorted(name for name in outjobs if role.lower() in name.lower())
        if len(found) > 1:
            raise ValueError(f"the project has several *{role}*.OutJob files ({', '.join(found)}); "
                             "run one with --outjob NAME --medium M")
        template = template_dir / f"{role}.OutJob" if template_dir and local else None
        if not found and not allow_project_changes:
            how = f"add {template} to it" if template and template.is_file() else \
                f"make {_stem(project)}-{role}.OutJob through Altium (outjob.outputs.apply)"
            raise ValueError(f"the project has no *{role}*.OutJob: `etch outputs --package {package}` would {how} and "
                             "bind it (changing the .PrjPcb). Rerun with --allow-project-changes, or run an existing "
                             "OutJob with --outjob NAME --medium M")
        if not found and template is not None and template.is_file():
            target = local.parent / f"{local.stem}-{role}.OutJob"
            shutil.copyfile(template, target)
            log(f"added {target.name} from {template} (review it before ordering boards)")
            found = [target.name]
        elif not found:
            found = [_native_package_outjob(bridge, stager, project, local, role, log)]
        outjobs = sorted(set(outjobs) | set(found))
        try:
            run = _bound_output(bridge, stager, local or project, found[0], medium, kind, destination / medium, log,
                                allow_project_changes=allow_project_changes, strict=strict)
        except ManagedBridgeError as exc:
            error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
            code = str(error.get("code") or "") if isinstance(error, dict) else ""
            if not optional or not code.startswith(_OPTIONAL_MEDIUM_SKIPS):
                raise
            if code != "OUTPUT_MEDIUM_NOT_DECLARED":
                log(f"WARNING {code}: medium '{medium}' of {found[0]} was SKIPPED, no file was written. "
                    f"{error.get('message') or ''}")
            runs.append({"project": project, "outjob": found[0], "medium": medium, "files": [],
                         "skipped": code, "warnings": [{"code": code, "output": medium, "message": error.get("message")}]
                         if code != "OUTPUT_MEDIUM_NOT_DECLARED" else []})
            continue
        runs.append(run)
        if (role, medium) == ("Fabrication", "Fabrication"):
            copper = _copper_check(bridge, stager, local or project, run, log)
        if (role, medium) == ("Assembly", "BOM"):
            bom = bom_check(run["files"], log, run.get("bom_report_outputs"))
            run.setdefault("warnings", []).extend(bom.pop("warnings"))
    return {"project": str(local or project), "package": package, "outputs": runs, "copper_check": copper,
            "bom_check": bom,
            "files": sum(len(run["files"]) for run in runs),
            "warnings": [row for run in runs for row in run.get("warnings") or []],
            "passed": copper is None or copper["passed"]}


def _stem(project: str) -> str:
    return ntpath.splitext(ntpath.basename(project.replace("/", "\\")))[0]


def _project_outjobs(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, local: Path | None) -> list[str]:
    """OutJob file names of the project: the local folder's, or the host project's attached OutJobs."""
    if local is not None:
        if not local.is_file():
            raise ValueError("etch outputs --package needs a local .PrjPcb")
        return sorted(path.name for path in local.parent.glob("*.OutJob"))
    found = bridge.call("outjob.discover", {"project_path": project, "generator_names": ["Gerber"]})
    found = found.get("result", found)
    return sorted(ntpath.basename(str(row.get("path"))) for row in found.get("documents") or [] if row.get("path"))


def _native_package_outjob(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, local: Path | None,
                           role: str, log: Callable[[str], None]) -> str:
    """Make <project>-<role>.OutJob through Altium (outjob.outputs.plan/apply: native new document, outputer factory,
    project binding, save and reopen readback); returns its file name."""
    native, directory, _ = _native_project(stager, project)
    name = f"{_stem(native)}-{role}.OutJob"
    path = f"{directory}\\{name}"
    outputs = [dict(row) for row in NATIVE_PACKAGE_OUTPUTS[role]]
    plan = bridge.call("outjob.outputs.plan", {"project_path": native, "path": path, "outputs": outputs})
    plan = plan.get("result", plan)
    params = {"project_path": native, "path": path, "outputs": outputs, "expected_plan_sha256": plan["plan_sha256"],
              "expected_project_sha256": stager.remote_sha256(native)}
    if plan.get("outjob_exists"):
        params["expected_sha256"] = stager.remote_sha256(path)
    applied = bridge.call("outjob.outputs.apply", params)
    applied = applied.get("result", applied)
    for warning in applied.get("warnings") or []:
        log(f"WARNING {warning}")
    if local is not None:
        etch_daily.pull_project(stager, local)
    log(f"made {name} through Altium ({', '.join(row['kind'] for row in outputs)}); "
        + ("the OutJob and project file were pulled back" if local is not None else "on the host"))
    return name


def bom_check(files: list[dict], log: Callable[[str], None], report_outputs: list[str] | None = None) -> dict:
    """Which BOM the assembly package carries: the assembly BOM report (CSV/Excel, one line per value, footprint and
    part number) or only Altium's Simple BOM (the fallback, reported with a BOM_REPORT_MISSING warning).

    ``report_outputs`` are the names of the run's BOM report outputs (outjob.run ``bom_report_outputs``); a report
    writes "<output name>-<project>.<ext>", so a renamed report output is found and a Simple BOM is never taken for it."""
    names = [Path(str(item.get("file") or "")).name for item in files]
    outputs = [name for name in (report_outputs if report_outputs is not None else _BOM_REPORT_NAMES) if name]
    report = sorted(name for name in names if any(name.lower().startswith(output.lower() + "-") for output in outputs))
    simple = sorted(name for name in names if name not in report and Path(name).suffix.lower() in (".csv", ".txt", ".xlsx", ".xls", ".bom")
                    and not name.lower().startswith("status report"))
    check = {"report_files": report, "simple_bom_files": simple, "assembly_grade": bool(report), "warnings": []}
    if not report:
        message = ("the assembly BOM report was not written; only Altium's Simple BOM is in the package"
                   if simple else "no BOM file was written")
        log(f"WARNING BOM_REPORT_MISSING: {message}. Add a 'bom-report' output (outjob.outputs.apply) to the "
            "Assembly OutJob for a BOM with manufacturer and part number columns.")
        check["warnings"].append({"code": "BOM_REPORT_MISSING", "output": "BOM", "message": message})
    return check


def _copper_check(bridge: ManagedBridge, stager: etch_daily.Stager, project: Path | str, run: dict,
                  log: Callable[[str], None]) -> dict | None:
    """Every copper layer of the board must have a Gerber (the stock template plots only four)."""
    if isinstance(project, Path):
        listed, missing = _listed_pcbdocs(project)
        pcbs = [etch_daily.slot_path(stager.settings, path) for path in listed if path not in missing]
        if missing:
            log("copper-layer check: listed PcbDoc missing: "
                + ", ".join(path.relative_to(project.parent).as_posix() for path in missing))
    else:
        guess = f"{ntpath.dirname(project)}\\{_stem(project)}.PcbDoc"
        pcbs = [guess] if stager.remote_sha256(guess) else []
    if len(pcbs) != 1:
        log(f"copper-layer check skipped: {len(pcbs)} listed PcbDoc files found for {project}")
        return None
    pcb_name = ntpath.basename(pcbs[0])
    inspected = bridge.call("pcb.inspect", {"path": pcbs[0]})
    inspected = inspected.get("result", inspected)
    layers = [str(layer.get("name")) for layer in inspected.get("layers") or []]
    gerbers = sorted({Path(item["file"]).suffix.upper() for item in run["files"] if _COPPER_GERBER.search(item["file"])})
    check = {"pcb": pcb_name, "copper_layers": layers, "copper_gerbers": gerbers,
             "passed": len(gerbers) == len(layers)}
    if not check["passed"]:
        log(f"FABRICATION OUTPUT INCOMPLETE: {pcb_name} has {len(layers)} copper layer(s) but only "
            f"{len(gerbers)} copper Gerber(s) were generated ({', '.join(gerbers) or 'none'}). Fix the Gerber "
            "layer set in the project's Fabrication OutJob before ordering.")
    return check


def _bound_output(bridge: ManagedBridge, stager: etch_daily.Stager, project: Path | str, outjob: str, medium: str,
                  kind: str, destination: Path, log: Callable[[str], None], *, allow_project_changes: bool = False,
                  strict: bool = False) -> dict:
    try:
        return outputs(bridge, stager, str(project), outjob, medium=medium, kind=kind, destination=destination,
                       strict=strict, log=log)
    except ManagedBridgeError as exc:
        error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
        if not isinstance(error, dict) or error.get("code") != "OUTJOB_PROJECT_BINDING_MISMATCH":
            raise
    if not allow_project_changes:
        # Binding rewrites the OutJob and the .PrjPcb on the host and pulls both into the local project.
        raise ValueError(f"{outjob} medium {medium} is not bound to {_stem(str(project))}: binding it would change the "
                         "OutJob and the .PrjPcb (on the host and in the local project). Rerun with "
                         "--allow-project-changes, or bind it in Altium")
    native = etch_daily.slot_path(stager.settings, project) if isinstance(project, Path) else project
    native_outjob = f"{ntpath.dirname(native)}\\{outjob}"
    bridge.call("outjob.attach", {"project_path": native, "path": native_outjob,
                                  "expected_project_sha256": stager.remote_sha256(native)})
    bridge.call("outjob.apply", {"project_path": native, "path": native_outjob, "target_medium": medium,
                                 "expected_sha256": stager.remote_sha256(native_outjob), "outputs": []})
    if isinstance(project, Path):
        etch_daily.pull_project(stager, project)
    log(f"bound {outjob} medium {medium} to the project"
        + ("; the updated OutJob and project file were pulled back" if isinstance(project, Path) else ""))
    return outputs(bridge, stager, str(project), outjob, medium=medium, kind=kind, destination=destination,
                   strict=strict, log=log)


def ipc(bridge: ManagedBridge, stager: etch_daily.Stager, inputs: list[str], *, destination: Path,
        per_footprint: bool, no_3d: bool, log: Callable[[str], None], probe: bool = False,
        poll_s: float = 2.0, pad_shape: str = "profile") -> dict:
    """Run Altium's IPC footprint batch generator on the host and download the new PcbLibs.

    ``pad_shape="profile"`` (the default) then gives the generated footprints the drawing profile's pad shape
    (``footprint.pad_shape``, owner H196: rounded lands on IC lead families and QFN/DFN signal pins, rectangular on every
    other SMD package and the exposed pad; unknown names by land aspect ratio).
    Altium's batch generator has no pad-shape input, so etch pulls each library, rewrites the governed pads and
    applies the result natively; ``pad_shape="wizard"`` keeps the generator's lands.
    """
    if pad_shape not in ("profile", "wizard"):
        raise ValueError(f"pad_shape must be profile or wizard, not {pad_shape!r}")
    natives = []
    for item in inputs:
        if etch_daily.is_local_file(item):
            local = Path(item).expanduser().resolve()
            native = etch_daily.slot_path(stager.settings, local)
            stager.push_input(local, native)
            natives.append(native)
        else:
            natives.append(item)
    first = natives[0]
    output_directory = f"{first.rsplit(chr(92), 1)[0]}\\.etch-ipc\\{first.rsplit(chr(92), 1)[-1].rsplit('.', 1)[0]}"
    # The action defaults to probe_only=true (open and close the dialog); daily use generates.
    params = {"input_files": natives, "output_directory": output_directory, "probe_only": probe,
              "output_mode": "per-footprint" if per_footprint else "per-input-file"}
    if no_3d:
        params["no_3d_model"] = True
    started = bridge.call("ipc_footprint.batch", params)
    started = started.get("result", started)
    session = started.get("session_id")
    if not session:
        raise RuntimeError(f"IPC batch returned no session: {json.dumps(started)[:300]}")
    log(f"etch: IPC session {session} running")
    while True:
        state = bridge._request("GET", f"/v1/ipc-sessions/{session}")
        status = str(state.get("status", "")).lower()
        if status not in ("", "queued", "running", "starting"):
            break
        time.sleep(poll_s)
    if status != "succeeded":
        raise RuntimeError(f"IPC session {session} ended {status}: {json.dumps(state.get('error') or state)[:400]}")
    libraries = state.get("generated_libraries") or state.get("outputs") or []
    downloaded = []
    for library in libraries:
        path = library.get("path") or library.get("Path")
        digest = str(library.get("sha256") or library.get("Sha256") or "").split(":")[-1]
        if not path or not digest:
            continue
        target = destination / str(path).rsplit("\\", 1)[-1]
        bridge.download_artifact(str(path), digest, target)
        downloaded.append({"library": str(target), "components": library.get("components") or library.get("Components")})
    if pad_shape == "profile" and not probe:
        for item in downloaded:
            item.update(round_library_pads(bridge, stager, Path(item["library"]), log=log))
    return {"session_id": session, "output_directory": output_directory, "libraries": downloaded}


def round_library_pads(bridge: ManagedBridge, stager: etch_daily.Stager, library: Path, *,
                       log: Callable[[str], None]) -> dict:
    """Pull a local PcbLib, apply the profile pad shape to its bundle and, when a pad changed, apply it natively."""
    from . import pad_convention
    observed = library.with_name(library.stem + ".observed.json")
    etch_daily.pull_library(stager, library, observed)
    desired, changes = pad_convention.apply_to_bundle(json.loads(observed.read_text(encoding="utf-8")))
    result = pad_convention.summary(changes)
    if not changes:
        return result
    target = library.with_name(library.stem + ".desired.json")
    target.write_text(json.dumps(desired, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    assets = library.with_name(library.stem + ".observed.assets")
    value, _lines, code = apply_library(bridge, str(library), str(target), assets=assets if assets.is_dir() else None,
                                        log=log)
    if code != 0:
        raise RuntimeError(f"pad-shape apply on {library.name} ended with exit {code}: {json.dumps(value)[:400]}")
    log(f"etch: {library.name}: {result['pads_rounded']} pad(s) rounded, {result['pads_rectangular']} made rectangular "
        "per the drawing profile")
    return {**result, "pad_shape_bundle": str(target)}


# --------------------------------------------------------------------------- generated sheets (sch-layout books)

def _stage_input(stager: etch_daily.Stager, value: str, *, template_name: bool = False) -> str:
    # A relative or POSIX path that does not exist here is refused, never sent: the host would resolve it against its
    # own working folder (C:\WINDOWS) and refuse it with PATH_NOT_ALLOWED. A template may be a plain file name
    # (blank.SchDoc), which the host resolves under etch's template root (docs/MANAGED-API.md, sheet book rules).
    if not (template_name and value and "/" not in value and "\\" not in value and not Path(value).exists()):
        etch_daily.require_input_path(value)
    if etch_daily.is_local_file(value):
        local = Path(value).expanduser().resolve()
        native = etch_daily.slot_path(stager.settings, local)
        stager.push_input(local, native)
        return native
    return value


LINKS_SCHEMA = "org.etch.design-links"


def _load_links(path: str | Path) -> dict[str, dict]:
    """``<board>.links.json`` from ``etch design compile`` (component address -> designator, footprint, pcblib)."""
    document = json.loads(Path(path).expanduser().read_text(encoding="utf-8"))
    if document.get("schema") != LINKS_SCHEMA or not isinstance(document.get("components"), dict):
        raise ValueError(f"{path} is not an {LINKS_SCHEMA} file (etch design compile writes <board>.links.json)")
    return document["components"]


def _footprint_libraries(components: dict[str, dict], explicit: list[str] | None, beside: str | None) -> dict[str, str]:
    """links.json ``pcblib`` name -> PcbLib path (local or host): ``--footprint-library`` by file stem, else
    ``<name>.PcbLib`` beside ``beside`` (the --library SchLib of a sheet book)."""
    given = {Path(value.replace("\\", "/")).stem.lower(): value for value in explicit or []}
    resolved: dict[str, str] = {}
    for name in sorted({str(row["pcblib"]) for row in components.values() if row.get("pcblib")}):
        path = given.get(name.lower())
        if path is None and beside:
            if etch_daily.is_native_path(beside):
                path = f"{beside.rsplit(chr(92), 1)[0]}\\{name}.PcbLib"
            elif (Path(beside).expanduser().parent / f"{name}.PcbLib").is_file():
                path = str(Path(beside).expanduser().resolve().parent / f"{name}.PcbLib")
        if path is None:
            raise ValueError(f"links name the footprint library {name}: give its PcbLib with --footprint-library <path>")
        resolved[name] = path
    return resolved


def _book_pages(book: dict) -> list[tuple[str, str, list[str]]]:
    """(page_key, doc_name, placed designators) per page of a sheet book (top page first)."""
    def designators(objects) -> list[str]:
        return sorted({str(row["designator"]) for row in objects or [] if isinstance(row, dict) and row.get("designator")})
    top = book.get("project") or {}
    pages = [(str(top.get("page_key")), str(top.get("doc_name")), designators(book.get("objects")))]
    return pages + [(str(child.get("page_key")), str(child.get("doc_name")), designators(child.get("objects")))
                    for child in book.get("children") or []]


def _links_by_page(book_path: str, links_path: str, footprint_libraries: list[str] | None,
                   library: str | None) -> list[tuple[str, str, list[dict]]]:
    """(page_key, doc_name, schematic.component_links operations) per book page; refuses links the book does not place."""
    if not Path(book_path).expanduser().is_file():
        raise ValueError("etch sheets --links needs the book as a local file (it maps each link to its page)")
    components = _load_links(links_path)
    pages = _book_pages(json.loads(Path(book_path).expanduser().read_text(encoding="utf-8")))
    placed = {designator for _, _, names in pages for designator in names}
    missing = sorted({str(row.get("designator")) for row in components.values()} - placed)
    if missing:
        raise ValueError(f"links name components the book does not place: {', '.join(missing)} "
                         "(compile the book and the links from the same design)")
    libraries = _footprint_libraries(components, footprint_libraries, library)
    by_designator = {str(row["designator"]): row for row in components.values() if row.get("pcblib")}
    return [(key, doc, [{"designator": name, "footprint_library_path": libraries[str(by_designator[name]["pcblib"])]}
                        for name in names if name in by_designator]) for key, doc, names in pages]


def links_digest(stager: etch_daily.Stager, pages: list[tuple[str, str, list[dict]]]) -> str:
    """CLI-side digest of the link operations as plan computes them: sha256 over the sorted
    (page, designator, footprint-library sha256) rows. Book pages change during the book step, so no server
    hash can be reviewed for the links; this one binds the links file, the book's page mapping and the PcbLibs."""
    library_sha: dict[str, str] = {}
    rows = []
    for key, _doc, operations in pages:
        for operation in operations:
            path = str(operation["footprint_library_path"])
            if path not in library_sha:
                found = (stager.remote_sha256(path) if etch_daily.is_native_path(path)
                         else etch_daily.sha256_file(Path(path).expanduser()))
                library_sha[path] = str(found or "").lower()
            rows.append([key, str(operation["designator"]), library_sha[path]])
    return "sha256:" + hashlib.sha256(json.dumps(sorted(rows), separators=(",", ":")).encode("utf-8")).hexdigest()


def _apply_links(bridge: ManagedBridge, stager: etch_daily.Stager, pages: list[tuple[str, str, list[dict]]], *,
                 directory: str, target_path: str, native_project: str) -> dict:
    """schematic.component_links plan + apply per page (hash-bound), then accept the linked pages as the book baseline."""
    rows: dict[str, dict] = {}
    changed: list[str] = []
    for key, doc, operations in pages:
        if not operations:
            continue
        params = {"path": f"{directory}\\{doc}", "expected_sha256": stager.remote_sha256(f"{directory}\\{doc}"),
                  "operations": operations}
        planned = bridge.call("schematic.component_links.plan", params)
        planned = planned.get("result", planned)
        if not planned.get("operation_count"):
            rows[key] = {"linked": len(operations), "status": "unchanged"}
            continue
        applied = bridge.call("schematic.component_links.apply", {**params, "expected_plan_hash": planned["plan_hash"]})
        applied = applied.get("result", applied)
        rows[key] = {"linked": int(applied.get("applied_count") or 0), "status": str(applied.get("status"))}
        changed.append(key)
    if changed:
        # Links are etch's own edit: record them as the managed baseline so the next book plan is not PLAN_STALE.
        bridge.call("schematic.sheet_book.accept", {"target_path": target_path, "project_path": native_project, "pages": changed})
    return {"pages": rows, "accepted": changed}


def sheets(bridge: ManagedBridge, stager: etch_daily.Stager, book: str, *, project: str, target: str,
           library: str, library_hashes: str, template: str | None, apply: bool, log: Callable[[str], None],
           allow_warnings: list[str] | None = None, links: str | None = None,
           footprint_libraries: list[str] | None = None, expected_plan_hash: str | None = None,
           expected_links_digest: str | None = None) -> dict:
    """Plan (and with ``apply`` apply) an sch-layout sheet book into a project, then pull changes back.

    An apply always re-plans. With ``expected_plan_hash`` (the hash a reviewed ``etch sheets plan`` printed) the
    server compares that hash, not the fresh one, so a book, library or sheet changed since the review refuses
    PLAN_STALE. The plan hash also covers the host paths (target, project, staged inputs): a plan made for
    another folder never matches.

    With ``links`` (``<board>.links.json`` from ``etch design compile``) an apply also writes each placed
    component's footprint library link (schematic.component_links, per page, hash-bound) in the same run,
    also when the book itself has no changes; the PcbLib is ``--footprint-library`` or ``<pcblib>.PcbLib``
    beside ``library``. A plan with ``links`` prints ``links_digest`` (see :func:`links_digest`); an apply with
    ``expected_links_digest`` recomputes it after the book step and before the first link write: a mismatch
    refuses LINKS_PLAN_STALE with no link writes (the book step stays applied).

    The server binds every page to its last applied native state: a sheet edited by hand
    since then comes back as a PLAN_STALE blocker, and nothing is applied (owner rule:
    hand edits are protected).
    """
    if expected_links_digest and not links:
        raise etch_daily.InputError("ARGUMENT_NOT_ALLOWED", "expected_links_digest needs links (sheets apply --links)")
    link_pages = _links_by_page(book, links, footprint_libraries, library) if links else None
    native_project, directory, local_dir = _native_project(stager, project)
    native_book = _stage_input(stager, book)
    target_path = target if "\\" in target else f"{directory}\\{target}"
    stem = native_book.rsplit("\\", 1)[-1].rsplit(".", 1)[0]
    # Receipts must survive a rollback of the project folder, so they live beside it.
    receipts = f"{directory.rsplit(chr(92), 1)[0]}\\.etch-sheets\\{native_project.rsplit(chr(92), 1)[-1].rsplit('.', 1)[0]}"
    params = {"plan_path": native_book, "target_path": target_path, "project_path": native_project,
              "library_path": _stage_input(stager, library), "library_hashes_path": _stage_input(stager, library_hashes),
              # No template: new pages are made by Altium itself (OpenNewDocument + save-as), as project.scaffold does.
              **({"template_path": _stage_input(stager, template, template_name=True)} if template else {}),
              "plan_artifact_path": f"{receipts}\\{stem}.native-plan.json"}
    planned = bridge.call("schematic.sheet_book.plan", params)
    planned = planned.get("result", planned)
    plan = planned.get("plan") or {}
    pages: dict[str, dict[str, int]] = {}
    for operation in plan.get("operations") or []:
        action = str(operation.get("action"))
        if action == "no-op":
            continue
        counts = pages.setdefault(str(operation.get("page_key") or "?"), {})
        counts[action] = counts.get(action, 0) + 1
    operation_count = sum(sum(counts.values()) for counts in pages.values())
    book_changes = _sheet_book_changes(plan)
    change_count = (plan.get("summary") or {}).get("change_count")
    if not isinstance(change_count, int):
        change_count = operation_count + len(book_changes)
    reviewed = expected_plan_hash.strip().lower() if expected_plan_hash else None
    summary = {"project": native_project, "book": native_book, "plan_hash": planned.get("plan_hash") or plan.get("content_hash"),
               "empty": bool(planned.get("empty")), "pages": pages, "blockers": plan.get("blockers") or [],
               # Server total = object operations + page entries + book flags (SheetDrawingBookPlanCore change_count).
               "change_count": change_count, "operation_count": operation_count, "book_changes": book_changes,
               "expected_plan_hash": reviewed, "applied": False,
               # What a regenerated book must bind to (bindings.prior_project_state / prior_sheet_state /
               # prior_children) so it is not stale against the current managed state.
               "state_hashes": {"project": plan.get("project_state_hash"), "pages": plan.get("page_state_hashes")}}
    if apply and not summary["blockers"] and not summary["empty"]:
        applied = bridge.call("schematic.sheet_book.apply", {
            # The reviewed hash when given, so a change since `etch sheets plan` is refused (PLAN_STALE).
            **params, "expected_plan_hash": reviewed or summary["plan_hash"],
            # Compile WARNING kinds this book accepts (errors never); the receipt records them.
            **({"allowed_compile_warnings": sorted(set(allow_warnings))} if allow_warnings else {}),
            # One receipt per apply: a fixed name would block the next incremental apply (BOOK_RECEIPT_EXISTS).
            "receipt_path": f"{receipts}\\{stem}.apply-receipt.{datetime.now(timezone.utc):%Y%m%dT%H%M%S%fZ}.json"})
        applied = applied.get("result", applied)
        summary["applied"] = True
        summary["netlist_match"] = (applied.get("post_harness_netlist") or {}).get("match")
        summary["compile_violations"] = (applied.get("post_harness_compile") or {}).get("violation_count")
    if link_pages is not None:
        summary["links_digest"] = links_digest(stager, link_pages)
        reviewed_links = expected_links_digest.strip().lower() if expected_links_digest else None
        summary["expected_links_digest"] = reviewed_links
        if apply and not summary["blockers"]:
            # Recompute after the book step, before the first link write (links file, book pages, PcbLibs).
            link_pages = _links_by_page(book, links, footprint_libraries, library)
            summary["links_digest"] = links_digest(stager, link_pages)
        if apply and not summary["blockers"] and reviewed_links and reviewed_links != summary["links_digest"]:
            summary["links"] = {"pages": {}, "accepted": [], "refused": {
                "code": "LINKS_PLAN_STALE", "expected": reviewed_links, "actual": summary["links_digest"],
                "message": "links changed since the reviewed plan: no link written"
                           + ("; the book step applied" if summary["applied"] else "")}}
        elif apply and not summary["blockers"]:
            summary["links_checked"] = bool(reviewed_links)
            link_pages = [(key, doc, [{**op, "footprint_library_path": _stage_input(stager, op["footprint_library_path"])}
                                      for op in ops]) for key, doc, ops in link_pages]
            summary["links"] = _apply_links(bridge, stager, link_pages, directory=directory, target_path=target_path,
                                            native_project=native_project)
        else:
            summary["links"] = {"pages": {key: {"linked": len(ops), "status": "planned"} for key, _, ops in link_pages if ops},
                                "accepted": []}
    if local_dir is not None and (summary["applied"] or (summary.get("links") or {}).get("accepted")):
        summary["pulled"] = etch_daily.pull_project(stager, Path(project))
    return summary


_SHEET_BOOK_FLAGS = (("project_changed", "project"), ("order_changed", "apply order"),
                     ("harness_definitions_changed", "harness definitions"), ("expected_netlist_changed", "expected netlist"))
_SHEET_PAGE_FLAGS = (("identity_changed", "identity"), ("sheet_options_changed", "sheet options"),
                     ("provisional_changed", "provisional"))


def _sheet_book_changes(plan: dict) -> list[str]:
    """Book-level items the server counts in change_count beside object operations (page entries + book flags)."""
    items = []
    for document in plan.get("documents") or []:
        changed = [label for key, label in _SHEET_PAGE_FLAGS if document.get(key)]
        if changed:
            items.append(f"{document.get('page_key') or '?'} " + ("created" if document.get("created") else "+".join(changed)))
    return items + [label for key, label in _SHEET_BOOK_FLAGS if plan.get(key)]


def format_sheets(summary: dict) -> list[str]:
    operations = summary.get("operation_count", sum(sum(c.values()) for c in summary["pages"].values()))
    book = summary.get("book_changes") or []
    total = summary.get("change_count", operations + len(book))
    lines = [f"sheets: {'no changes' if summary['empty'] else f'{total} change(s) ({operations} object op(s) + {total - operations} book-level)'}"]
    for page, counts in sorted(summary["pages"].items()):
        lines.append(f"  {page:<20} " + ", ".join(f"{count} {action}" for action, count in sorted(counts.items())))
    if book:
        lines.append("  book-level: " + ", ".join(book))
    if not summary["empty"] and summary.get("plan_hash") and not summary.get("applied"):
        lines.append(f"  plan hash {summary['plan_hash']}")
    for blocker in summary["blockers"]:
        lines.append(f"  BLOCKED {blocker.get('code')}: {blocker.get('message')}")
    if summary["blockers"]:
        lines.append("  a sheet changed by hand since the last apply: keep the edit (update the generator inputs) "
                     "or restore the sheet, then re-run")
    refused = (summary.get("links") or {}).get("refused")
    if refused:
        lines.append(f"footprint links: REFUSED {refused['code']}: reviewed links digest {refused['expected']}, "
                     f"now {refused['actual']}; no link written")
        lines.append(("  the book step applied; " if summary.get("applied") else "  ") +
                     "rerun `etch sheets plan --links`, review, then `etch sheets apply --links` again")
    elif summary.get("links"):
        lines.append("footprint links: " + ", ".join(f"{page} {row['linked']} {row['status']}"
                                                     for page, row in summary["links"]["pages"].items()))
    if summary.get("links_digest") and not refused:
        if "links_checked" not in summary:                     # plan: the digest to review
            lines.append(f"  links digest {summary['links_digest']}")
        elif summary["links_checked"]:
            lines.append(f"  reviewed links digest {summary['expected_links_digest']} checked")
        else:
            lines.append(f"  links digest {summary['links_digest']}; note: links not checked "
                         "(pass --expected-links-digest from `etch sheets plan --links`)")
    if summary.get("applied"):
        lines.append(f"applied: netlist match {summary.get('netlist_match')}, compile violations {summary.get('compile_violations')}")
        lines.append(f"  applied plan hash {summary.get('plan_hash')}")
        lines.append(f"  reviewed plan hash {summary['expected_plan_hash']} checked" if summary.get("expected_plan_hash") else
                     "  note: no reviewed plan hash checked (pass --expected-plan-hash from `etch sheets plan`)")
        pulled = summary.get("pulled")
        if pulled:
            lines.append(f"pulled back: {len(pulled['downloaded'])} file(s); conflicts {pulled['conflicts'] or 'none'}")
    return lines


# --------------------------------------------------------------------------- daily library verbs (CLI + MCP)

PLAN_OPTION_KEYS = frozenset({
    "prior_state_path", "plan_path", "summary_path", "approval_output_path", "asset_directory",
    "allow_delete", "approvals", "approvals_path", "response_mode", "layer_profile",
    "require_layer_profile", "artifact_path",
})
CONVERGE_RECORD_KEYS = ("state_path", "receipt_path", "summary_path", "approval_output_path", "artifact_path")


def _with(bridge, **changes):
    return dataclasses.replace(bridge, **changes) if dataclasses.is_dataclass(bridge) else bridge


def require_resolvable(path: str) -> None:
    """Refuse a path that is neither an existing local file nor a host (Windows) path."""
    if (not etch_daily.is_local_mode() and not etch_daily.is_native_path(path)
            and not Path(path).expanduser().is_file()):
        raise ValueError(f"not found: {path} (give a local file, or a host path such as "
                         f"{etch_daily.DEFAULT_HOST_WORK_ROOT}\\...)")


class PreparedLibrary:
    """Host paths for a library + desired pair after staging, plus staging notes and a scratch dir."""

    def __init__(self) -> None:
        self.library = ""
        self.desired = ""
        self.stager: etch_daily.Stager | None = None
        self.staged_library: etch_daily.StagedFile | None = None
        self.extra: dict = {}
        self.notes: dict = {"restamped": False, "staged": []}
        self._temporary: tempfile.TemporaryDirectory | None = None

    def scratch(self) -> Path:
        if self._temporary is None:
            self._temporary = tempfile.TemporaryDirectory(prefix="etch-stage-")
        return Path(self._temporary.name)

    def cleanup(self) -> None:
        if self._temporary is not None:
            self._temporary.cleanup()


def _upgrade_desired(document: dict, asset_root: Path | None, prepared: "PreparedLibrary", log) -> bool:
    """Migrate older symbol IR and fill missing model hashes in ``document`` (in place); True if it changed."""
    from . import library_state
    planned = library_state.content_hash(document)
    migrated = library_state.migrate_symbol_ir(document)
    for code, message in library_state.symbol_ir_refusals(document):
        raise etch_daily.InputError(code, message)
    filled = etch_daily.fill_asset_hashes(document, asset_root) if asset_root is not None else []
    # A migration the content hash does not see (e.g. a pin map in another order) changes nothing the host plans.
    if migrated and library_state.content_hash(document) != planned:
        for line in migrated:
            log(f"upgraded older symbol IR: {line}")
        prepared.notes["migrated"] = migrated
    if filled:
        prepared.notes["asset_hashes_filled"] = filled
        log(f"filled {len(filled)} model hash(es) from the local asset files")
    return bool(filled) or bool(migrated)


def _stale_hash_line(local_desired: Path, supplied, actual: str) -> str:
    """One clear line for a desired file whose content_hash no longer matches its content.

    The usual cause is a hand edit. The host gets a scratch copy with the recomputed hash; the
    local file is left as it is, so the line repeats until the file's content_hash is updated.
    """
    def short(value) -> str:
        return str(value).removeprefix("sha256:")[:12] if value else "none"
    return (f"restamped {local_desired.name}: content_hash {short(supplied)}… is stale after an edit; "
            f"sent a copy with {short(actual)}… (your file is unchanged)")


def prepare_library(bridge: ManagedBridge, library: str, desired: str, options: dict, *, restamp: bool,
                    overwrite_host: bool = False, assets: Path | None = None,
                    log: Callable[[str], None]) -> PreparedLibrary:
    """Resolve library + desired to host paths: stage local files, restamp stale desired hashes."""
    require_resolvable(library)
    require_resolvable(desired)
    prepared = PreparedLibrary()
    settings = etch_daily.load_settings()
    local_library = Path(library).expanduser() if etch_daily.is_local_file(library) else None
    local_desired = Path(desired).expanduser() if etch_daily.is_local_file(desired) else None
    if local_library or local_desired:
        prepared.stager = etch_daily.Stager(bridge, settings, overwrite_host=overwrite_host, log=log)
    try:
        if local_library is not None:
            native = etch_daily.slot_path(settings, local_library)
            prepared.staged_library = prepared.stager.push_library(local_library, native)
            prepared.library = native
            prepared.notes["staged"].append({"local": str(local_library), "host": native,
                                             "uploaded": prepared.staged_library.uploaded})
            log(f"staged {local_library} -> {native} ({'uploaded' if prepared.staged_library.uploaded else 'unchanged'})")
        else:
            prepared.library = library
        if local_desired is not None:
            from . import library_state
            source = local_desired
            # load() returns a short-form bundle in the full form; the host only ever sees that form.
            document = library_state.load(local_desired)
            from . import library_sparse
            if library_sparse.is_patch(document) or library_sparse.PATCH_KEY in json.loads(
                    local_desired.read_text(encoding="utf-8-sig")):
                # A patch names only some resources: the rest come from its base pull, so they plan as no-op.
                document, prepared.notes["patch"] = library_sparse.resolve_patch(local_desired, document, local_library)
                log(f"patch {local_desired.name}: {len(prepared.notes['patch'])} named resource(s) over its base pull")
            reformed = etch_daily._is_library_bundle(document) and \
                json.loads(local_desired.read_text(encoding="utf-8-sig")) != document
            root = etch_daily.find_asset_root(document, local_desired, local_library, assets)
            upgraded = restamp and etch_daily._is_library_bundle(document) and _upgrade_desired(document, root, prepared, log)
            if root is not None:
                # Assets go up first, as the bundle names them: the host normalizes those files before the desired copy is sent.
                directory = options.get("asset_directory") or etch_daily.native_asset_directory(prepared.library)
                staged_assets = etch_daily.stage_assets(prepared.stager, document, root, directory)
                prepared.notes["assets"] = staged_assets
                if "asset_directory" not in options:
                    prepared.extra["asset_directory"] = directory
                if staged_assets["assets_uploaded"]:
                    log(f"staged {staged_assets['assets_uploaded']}/{staged_assets['asset_count']} model assets -> {directory}")
                if restamp and etch_daily._is_library_bundle(document):
                    normalized = etch_daily.normalize_assets(bridge, document, directory)
                    if normalized:
                        prepared.notes["assets_normalized"] = normalized
                        upgraded = True
                        for row in normalized:
                            log(f"normalized model {row['asset']} -> Altium's copy {row['path']} "
                                f"(identity {row['before'][:12]} -> {row['after'][:12]}; your file is unchanged)")
                if etch_daily._is_library_bundle(document) and etch_daily.fill_transport_hints(document, directory):
                    reformed = True     # the short form leaves model_path out; the host needs it
            if upgraded:
                # Filled hashes and migrated fields go into a scratch copy, restamped so its content_hash covers them.
                source = prepared.scratch() / local_desired.name
                supplied = document.get("content_hash")
                document = library_state.dump_transport(source, document)
                if supplied != document["content_hash"]:
                    prepared.notes["restamped"] = True
                    log(_stale_hash_line(local_desired, supplied, document["content_hash"]))
            elif restamp and etch_daily._is_library_bundle(document) and \
                    document.get("content_hash") != library_state.content_hash(document):
                source = prepared.scratch() / local_desired.name
                supplied = document.get("content_hash")
                document = library_state.dump_transport(source, document)
                prepared.notes["restamped"] = True
                log(_stale_hash_line(local_desired, supplied, document["content_hash"]))
            elif reformed:
                # Short form in, full form out; the content_hash already covers the full form.
                source = prepared.scratch() / local_desired.name
                library_state.write_text(source, document)
            native = etch_daily.slot_path(settings, local_desired)
            staged = prepared.stager.push_input(source, native)
            prepared.desired = native
            prepared.notes["staged"].append({"local": str(local_desired), "host": native, "uploaded": staged.uploaded})
            log(f"staged {local_desired} -> {native} ({'uploaded' if staged.uploaded else 'unchanged'})")
        else:
            prepared.desired = desired
            if etch_daily.is_local_mode() and Path(desired).is_file():
                from . import library_state
                target = Path(desired)
                sibling = target.with_name(target.stem + ".restamped" + target.suffix)
                document = library_state.load(target)
                from . import library_sparse
                if library_sparse.is_patch(document) or library_sparse.PATCH_KEY in json.loads(
                        target.read_text(encoding="utf-8-sig")):
                    document, prepared.notes["patch"] = library_sparse.resolve_patch(target, document, local_library)
                if etch_daily._is_library_bundle(document):
                    # Same host: the short form is expanded and its model paths point at the local asset folder.
                    root = etch_daily.find_asset_root(document, target, None, assets)
                    if root is not None:
                        etch_daily.fill_transport_hints(document, str(root))
                    supplied = document.get("content_hash")
                    if restamp and supplied != library_state.content_hash(document):
                        written = library_state.dump_transport(sibling, document)
                        prepared.desired = str(sibling)
                        prepared.notes["restamped"] = True
                        log(f"restamped {target} -> {sibling}: content_hash {supplied} -> {written['content_hash']}")
                    elif json.loads(target.read_text(encoding="utf-8-sig")) != document:
                        library_state.write_text(sibling, document)
                        prepared.desired = str(sibling)
    except BaseException:
        prepared.cleanup()
        raise
    return prepared


def merge_approvals(*groups) -> list[dict]:
    merged: list[dict] = []
    seen: set[tuple] = set()
    for group in groups:
        for row in group or []:
            key = (row.get("address"), row.get("risk"), row.get("before_hash"), row.get("after_hash"))
            if key not in seen:
                seen.add(key)
                merged.append({"address": key[0], "risk": key[1], "before_hash": key[2], "after_hash": key[3]})
    return merged


def plan_summary_value(summary: dict) -> dict:
    return {"counts": summary["counts"], "change_count": len(summary["changes"]),
            "electrical_risk_count": len(summary["approvals"]), "blocker_count": len(summary["hard_blockers"]),
            "cache_hit": summary.get("cache_hit"), "plan_hash": summary.get("plan_hash")}


def apply_library(bridge: ManagedBridge, library: str, desired: str, *, options: dict | None = None,
                  dry_run: bool = False, require_risk_approval: bool = False, release: bool = False,
                  no_restamp: bool = False, overwrite_host: bool = False, assets: Path | None = None,
                  detach: bool = False, full: bool = False, log: Callable[[str], None],
                  on_plan: Callable[[dict, bool], None] | None = None) -> tuple[dict, list[str], int]:
    """Daily ``etch apply``: plan, one ``library.converge`` with the plan's risk approvals inline, write back.

    ``on_plan(summary, strict)`` sees the plan summary before anything converges.
    Returns ``(value, human lines, exit code)``: 0 applied/planned/converged, 3 blocked.
    """
    if not library.lower().endswith((".pcblib", ".schlib")):
        if desired and desired.lower().endswith((".pcblib", ".schlib")):
            raise ValueError(f"arguments are reversed: etch apply {desired} {library} (library first, then the desired bundle)")
        raise ValueError("daily apply converges PcbLib/SchLib libraries; design documents need "
                         "--plan/--approval/--attribution-ledger")
    options = dict(options or {})
    for key in ("plan_path", "approval_path", "attribution_ledger_path"):
        if key in options:
            raise ValueError(f"{key} belongs to release mode (etch release apply --plan ...)")
    strict = require_risk_approval or release
    if "approvals_path" in options and not strict:
        strict = True
        log("approvals_path given: electrical risks must be covered by that ledger (no auto-approval)")
    # Every mode: the guard sees the resolved local file (local mode passes allowedRoots paths in place).
    if (not dry_run and etch_daily.is_client_file(library)
            and etch_daily.is_release_path(etch_daily.load_settings(), Path(library))):
        raise ValueError(f"{library} is a canonical library: daily apply would overwrite production. "
                         "Copy it to a work path (config work_paths) for daily edits, preview with --dry-run, "
                         "or publish through --plan/--approval/--attribution-ledger")
    if detach and etch_daily.is_local_file(library) and not etch_daily.in_place(library):
        raise ValueError("--detach cannot write a staged library back; run it against the host path instead")
    waiter = _with(bridge, detach=False)
    prepared = prepare_library(waiter, library, desired, options, restamp=not (no_restamp or release),
                               overwrite_host=overwrite_host, assets=assets, log=log)
    try:
        if not (dry_run or strict or detach or "patch" in prepared.notes):
            # One job: library.converge plans, approves exactly the electrical risks it finds and
            # applies; its result carries the plan library.state.plan would have returned. A plan
            # with conflicts or protected deletions falls back to the separate plan job below.
            try:
                result = waiter.converge_library_state(prepared.library, prepared.desired,
                                                       **{**options, **prepared.extra, "approve_electrical_risks": True})
                return _applied(result, library, desired, prepared, full, on_plan, strict)
            except ManagedBridgeError as exc:
                error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
                if not isinstance(error, dict) or error.get("code") != "LIBRARY_PLAN_BLOCKED":
                    raise
        planning = {key: value for key, value in {**options, **prepared.extra}.items() if key in PLAN_OPTION_KEYS}
        planning.pop("plan_path", None)
        plan = waiter.plan_library_state(prepared.library, prepared.desired, **planning)
        from . import library_sparse
        library_sparse.refuse_violations(plan, prepared.notes.get("patch"))
        summary = etch_daily.summarize_plan(plan)
        if on_plan is not None:
            on_plan(summary, strict)
        value = {"mode": "daily", "path": library, "host_path": prepared.library, "desired": desired,
                 "host_desired": prepared.desired, "restamped": prepared.notes["restamped"],
                 "staged": prepared.notes["staged"], "plan": plan_summary_value(summary)}
        if full:
            value["plan_result"] = plan
        if summary["hard_blockers"]:
            value.update(status="blocked", reason="plan has conflicts or protected deletions")
            return value, [f"blocked: {len(summary['hard_blockers'])} row(s) need a desired-state fix"], 3
        if strict and summary["approvals"]:
            value.update(status="blocked", reason="electrical-risk approval required")
            return value, [f"blocked: {len(summary['approvals'])} electrical-risk change(s) need approval "
                           "(release mode: etch release plan -> review -> approve -> apply)"], 3
        if dry_run:
            value["status"] = "planned"
            return value, ["dry run: nothing applied"], 0
        if not summary["changes"] and not summary["approvals"] and not any(key in options for key in CONVERGE_RECORD_KEYS):
            value.update(status="converged", changed=False, operation_count=0)
            return value, ["already converged: nothing to apply"], 0
        converging = {**options, **prepared.extra}
        if summary["approvals"]:
            converging["approvals"] = merge_approvals(options.get("approvals"), summary["approvals"])
            value["auto_approved"] = len(summary["approvals"])
        try:
            result = _with(bridge, detach=detach).converge_library_state(
                prepared.library, prepared.desired, **converging)
        except ManagedBridgeError as exc:
            error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
            if isinstance(error, dict) and error.get("code") == "LIBRARY_PLAN_BLOCKED" and summary["approvals"]:
                log("the library or desired state changed between plan and converge "
                    "(risk approvals are hash-bound); rerun etch apply")
            raise
        value.update(status=result.get("status"), changed=bool(result.get("changed")),
                     operation_count=result.get("operation_count", 0), native_sha256=result.get("native_sha256"),
                     backup=result.get("backup"), journal_path=result.get("journal_path"),
                     receipt_path=result.get("receipt_path"), state_path=result.get("state_path"),
                     replayed=bool(result.get("replayed")))
        if full:
            value["result"] = result
        lines = [f"{value['status']}: {value['operation_count']} operation(s) applied"
                 if value["changed"] else f"{value['status']}: no native change"]
        if value.get("backup"):
            lines.append(f"  backup   {value['backup']}")
        if value.get("journal_path"):
            lines.append(f"  journal  {value['journal_path']}")
        if prepared.staged_library is not None and value["changed"]:
            written = prepared.stager.write_back(prepared.staged_library, result["native_sha256"])
            value["written_back"] = written
            lines.append(f"  wrote    {written['path']} (sha256 {written['sha256'][:12]})")
        return value, lines, 0
    finally:
        prepared.cleanup()


def _applied(result: dict, library: str, desired: str, prepared: "PreparedLibrary", full: bool,
             on_plan: Callable[[dict, bool], None] | None, strict: bool) -> tuple[dict, list[str], int]:
    """Summary lines for a one-job daily converge (plan shown after the fact) and write-back."""
    summary = etch_daily.summarize_plan(result.get("plan") or {})
    if on_plan is not None:
        on_plan(summary, strict)
    value = {"mode": "daily", "path": library, "host_path": prepared.library, "desired": desired,
             "host_desired": prepared.desired, "restamped": prepared.notes["restamped"],
             "staged": prepared.notes["staged"], "plan": plan_summary_value(summary),
             "status": result.get("status"), "changed": bool(result.get("changed")),
             "operation_count": result.get("operation_count", 0), "native_sha256": result.get("native_sha256"),
             "backup": result.get("backup"), "journal_path": result.get("journal_path"),
             "receipt_path": result.get("receipt_path"), "state_path": result.get("state_path"),
             "replayed": bool(result.get("replayed"))}
    if result.get("auto_approved"):
        value["auto_approved"] = result["auto_approved"]
    if full:
        value["result"] = result
    lines = [f"{value['status']}: {value['operation_count']} operation(s) applied"
             if value["changed"] else ("already converged: nothing to apply" if not summary["changes"] else f"{value['status']}: no native change")]
    if value.get("backup"):
        lines.append(f"  backup   {value['backup']}")
    if value.get("journal_path"):
        lines.append(f"  journal  {value['journal_path']}")
    if prepared.staged_library is not None and value["changed"]:
        written = prepared.stager.write_back(prepared.staged_library, result["native_sha256"])
        value["written_back"] = written
        lines.append(f"  wrote    {written['path']} (sha256 {written['sha256'][:12]})")
    return value, lines, 0


#: Altium's own 3D view projections (IPCBGraphicalViewConfiguration1.IsPerspective); orthographic is the default.
PROJECTIONS = ("orthographic", "perspective")


def render(bridge: ManagedBridge, library: str, output_directory: str | None, *, only: list[str] | None = None,
           options: dict | None = None, strict: bool = False, overwrite_host: bool = False, detach: bool = False,
           projection: str | None = None, log: Callable[[str], None]) -> tuple[dict, int]:
    """Daily ``etch render``: a local library is staged and its captures downloaded, then render QA.

    ``projection`` ("orthographic" default, or "perspective") is Altium's own 3D view projection (PcbLib 3D views).
    Returns ``(value, exit code)``; exit 3 when ``strict`` and QA has findings.
    """
    from .rendering import inspect_pngs, write_render_manifest
    options = dict(options or {})
    lower = library.lower()
    if projection is not None:
        if projection not in PROJECTIONS:
            raise ValueError(f"projection must be one of {', '.join(PROJECTIONS)}, got {projection!r}")
        if not lower.endswith(".pcblib"):
            raise ValueError("--projection applies to PcbLib/PcbDoc 3D views; a SchLib has no 3D view")
        options["projection"] = projection
    if only:
        if lower.endswith(".schlib"):
            options["symbols"] = [{"name": name} for name in only]
        elif lower.endswith(".pcblib"):
            options["components"] = list(only)
        else:
            raise ValueError("--only applies to PcbLib and SchLib renders")
    if lower.endswith(".schlib") and not options.get("symbols"):
        raise ValueError("SchLib renders need --only NAME (repeatable) or options.symbols")
    local_output: Path | None
    if etch_daily.is_local_file(library):
        if detach:
            raise ValueError("--detach cannot download renders of a staged library")
        if output_directory and etch_daily.is_host_path(output_directory):
            raise ValueError(f"a local library renders into a directory on this machine; {output_directory} is a "
                             "Windows host path")
        settings = etch_daily.load_settings()
        local = Path(library).expanduser()
        stager = etch_daily.Stager(_with(bridge, detach=False), settings, overwrite_host=overwrite_host, log=log)
        staged = stager.push_library(local, etch_daily.slot_path(settings, local))
        log(f"staged {local} -> {staged.native} ({'uploaded' if staged.uploaded else 'unchanged'})")
        from .etch_render_doc import staged_output_root
        host_output = ntpath.join(staged_output_root(settings, ntpath.dirname(staged.native), staged.native), local.stem)
        local_output = Path(output_directory or Path.cwd() / "etch-render" / local.stem).expanduser()
        value = bridge.render_library(staged.native, host_output, **options)
        downloaded, pending = [], []
        for capture in value.get("captures") or []:
            native, digest = capture.get("path"), capture.get("sha256")
            if not native or not digest:
                continue
            relative = ntpath.relpath(native, host_output) if native.lower().startswith(host_output.lower()) else ntpath.basename(native)
            target = local_output.joinpath(*relative.replace("\\", "/").split("/"))
            capture["local_path"] = str(target)
            if target.is_file() and etch_daily.sha256_file(target) == str(digest).split(":")[-1].lower():
                continue                  # same image already here (cache hit on the host)
            pending.append((native, digest, target))
            downloaded.append(str(target))
        etch_daily.download_all(stager.bridge, pending)
        value = {**value, "local_output_directory": str(local_output), "downloaded_count": len(downloaded)}
    else:
        if not output_directory:
            raise ValueError("a host-path library needs a host output directory")
        value = bridge.render_library(library, output_directory, **options)
        local_output = Path(output_directory) if Path(output_directory).is_dir() else None
        for capture in value.get("captures") or []:
            if capture.get("path") and Path(capture["path"]).is_file():
                capture["local_path"] = capture["path"]
    pngs = [capture for capture in value.get("captures") or []
            if capture.get("local_path") and str(capture["local_path"]).lower().endswith(".png")]
    artifacts = inspect_pngs([Path(capture["local_path"]) for capture in pngs],
                             local_output / "manifest.json" if local_output else None)
    records = [{"artifact": artifact,
                "label": " ".join(str(part) for part in (capture.get("name"), capture.get("view"), capture.get("layer")) if part)}
               for capture, artifact in zip(pngs, artifacts)]
    if not records or local_output is None:
        value["quality"] = {"checked": False, "reason": "captures are not readable from this machine"}
        return value, 0
    payload = {"kind": str(value.get("kind", "")).lower(), "path": library,
               "source_sha256": value.get("source_sha256")}
    try:
        manifest = write_render_manifest(local_output, payload, records, strict=strict)
    except RuntimeError as exc:
        value["quality"] = {"checked": True, "passed": False, "strict": True, "message": str(exc)}
        log(f"render QA failed ({exc}); see {local_output / 'manifest.json'}")
        return value, 3
    quality = json.loads(manifest.read_text(encoding="utf-8"))["quality"]
    value["quality"] = {"checked": True, "strict": strict, **quality, "manifest": str(manifest)}
    refreshed = [capture.get("name") for capture in value.get("captures") or []
                 if (capture.get("cold_visual_comparison") or {}).get("status") == "refreshed"]
    if refreshed:
        log(f"render: {len(refreshed)} cached capture(s) re-rendered differently and were refreshed: {', '.join(map(str, refreshed))}")
    if quality["findings"]:
        log(f"render QA: {len(quality['findings'])} finding(s) reported as warnings (--strict fails):")
        for finding in quality["findings"]:
            log(f"  {finding.get('severity', 'error')}: {finding['code']} {finding.get('capture')}")
    return value, 0


# --------------------------------------------------------------------------- board project completion

def _outline_nm(pcb: dict) -> list[list[int]]:
    """board.json ``pcb.outline`` (lengths with a unit, ``[["0mm", "0mm"], …]``) or ``pcb.outline_mm`` (mm numbers)."""
    from .library_form import length_to_nm
    outline = pcb.get("outline") if pcb.get("outline") is not None else pcb.get("outline_mm")
    if not isinstance(outline, list) or len(outline) < 3 or not all(isinstance(p, list) and len(p) == 2 for p in outline):
        raise ValueError("board.json pcb.outline needs at least three [x, y] vertices")
    points = [[length_to_nm(x, "pcb.outline"), length_to_nm(y, "pcb.outline")] for x, y in outline]
    return points if points[0] == points[-1] else points + [points[0]]


def _board_name(board: dict, *keys: str) -> None:
    """board.json names that etch joins onto the host project folder (pcb.file, outjob.file, book_target) are plain
    file names, and the project path has no ``..``: no separator, drive, stream or parent step."""
    value: Any = board
    for key in keys:
        value = value.get(key) if isinstance(value, dict) else None
    if value is None:
        return
    text = str(value)
    if keys == ("project",):
        if any(part == ".." for part in text.replace("\\", "/").split("/")):
            raise ValueError("board.json project must not contain '..'")
        return
    if not text.strip() or text.strip(" .") != text.strip() or any(c in text for c in '/\\:') or text in (".", ".."):
        raise ValueError(f"board.json {'.'.join(keys)} must be a plain file name in the project folder: {text!r}")


BOARD_SETUP_SCHEMA = "org.etch.board-setup"


def _board_from_setup(board_file: Path, setup: dict, footprint_libraries: list[str] | None) -> tuple[dict, list[str]]:
    """The emitted ``<board>.board.json`` (org.etch.board-setup) + its siblings ``<board>.mcad.json`` (outline) and
    ``<board>.links.json`` (PcbLibs) -> (owner board.json form, PcbLib paths to add as project members)."""
    stem = board_file.name[: -len(".board.json")] if board_file.name.endswith(".board.json") else board_file.stem
    mcad_file = board_file.with_name(f"{stem}.mcad.json")
    if not mcad_file.is_file():
        raise ValueError(f"{mcad_file.name} not found beside {board_file.name}: the PcbDoc outline comes from it "
                         "(etch design compile writes it when the header declares an outline)")
    segments = (json.loads(mcad_file.read_text(encoding="utf-8")).get("board") or {}).get("outline") or []
    if any(row.get("type") != "line" for row in segments):
        raise ValueError(f"{mcad_file.name}: only line outlines initialize a PcbDoc (arcs: etch mcad import after)")
    pcb = {"file": str(setup.get("pcb") or f"{stem}.PcbDoc"), "outline_mm": [list(row["start"]) for row in segments]}
    links_file = board_file.with_name(f"{stem}.links.json")
    libraries = list(_footprint_libraries(_load_links(links_file), footprint_libraries, None).values()) \
        if links_file.is_file() else []
    return {"pcb": pcb, "status": setup.get("status")}, libraries


def project_complete(bridge: ManagedBridge, stager: etch_daily.Stager, board_file: Path, *,
                     pcb_template: str | None, outjob_template: str | None, log: Callable[[str], None],
                     prjpcb: str | None = None, footprint_libraries: list[str] | None = None) -> dict:
    """Add the PcbDoc, OutJob and project parameters a sheet-book-created board project lacks.

    Reads altium/<board>/board.json (provisional owner data), or the ``<board>.board.json`` that
    ``etch design compile`` emits (org.etch.board-setup) with ``prjpcb`` naming the project (local or host):
    the outline comes from ``<board>.mcad.json`` (etch closes it) and the PcbLibs of ``<board>.links.json``
    (``footprint_libraries``) become project members. Steps whose output already
    exists are skipped, so re-running after a partial failure is safe; an existing PcbDoc
    is never re-initialized.
    """
    board = json.loads(board_file.read_text(encoding="utf-8"))
    if board.get("schema") == BOARD_SETUP_SCHEMA:
        if not prjpcb:
            raise ValueError(f"{board_file.name} is the emitted board setup ({BOARD_SETUP_SCHEMA}): "
                             "name the project with --prjpcb <.PrjPcb>")
        board, libraries = _board_from_setup(board_file, board, footprint_libraries)
        _board_name(board, "pcb", "file")
        native_project, directory, local_dir = _native_project(stager, prjpcb)
        return _complete_staged(bridge, stager, board, native_project=native_project, directory=directory,
                                pull=Path(prjpcb) if local_dir is not None else None, pcb_template=pcb_template,
                                outjob_template=outjob_template,
                                libraries=[_stage_input(stager, path) for path in libraries])
    if board.get("kind") == "multiboard":
        raise ValueError("etch project complete does not handle multi-board projects "
                         "(see altium/system/board.json 'blocked'); use the multiboard.* actions instead")
    for keys in (("project",), ("pcb", "file"), ("outjob", "file"), ("book_target",)):
        _board_name(board, *keys)
    root = board_file.expanduser().resolve().parent
    project = root / board["project"]
    if not project.is_file():
        raise ValueError(f"{project} does not exist yet: a board project is created by its first sheet book "
                         "(etch sheets apply), then completed")
    staged = etch_daily.stage_project(stager, project)
    return _complete_staged(bridge, stager, board, native_project=staged["project"], directory=staged["directory"],
                            pull=project, pcb_template=pcb_template, outjob_template=outjob_template, libraries=[])


def _complete_staged(bridge: ManagedBridge, stager: etch_daily.Stager, board: dict, *, native_project: str,
                     directory: str, pull: Path | None, pcb_template: str | None, outjob_template: str | None,
                     libraries: list[str]) -> dict:
    staged = {"project": native_project, "directory": directory}
    steps: list[str] = []
    to_add: list[str] = []
    pcb = board.get("pcb") or {}
    if pcb.get("file"):
        pcb_native = f"{directory}\\{pcb['file']}"
        template = pcb_template or pcb.get("template")
        if stager.remote_sha256(pcb_native) is None:
            # No template: Altium creates the PcbDoc itself (pcb.initialize without template_path).
            init = {"output_path": pcb_native, "vertices_nm": _outline_nm(pcb)}
            if template:
                init["template_path"] = _stage_input(stager, template, template_name=True)
            bridge.call("pcb.initialize", init)
            steps.append(f"initialized {pcb['file']} ({len(pcb.get('outline') or pcb.get('outline_mm'))}-vertex outline"
                         + ("" if template else ", Altium new document") + ")")
        to_add.append(pcb_native)
    outjob = board.get("outjob") or {}
    if outjob.get("file"):
        outjob_native = f"{directory}\\{outjob['file']}"
        default_dir = outjob_templates()
        template = outjob_template or outjob.get("template") or (str(default_dir / "Fabrication.OutJob") if default_dir else None)
        if stager.remote_sha256(outjob_native) is None and template and Path(template).expanduser().is_file():
            stager.push_input(Path(template).expanduser().resolve(), outjob_native)
            steps.append(f"copied OutJob template to {outjob['file']}")
        if stager.remote_sha256(outjob_native) is not None:
            to_add.append(outjob_native)
        else:
            steps.append(f"OutJob skipped: template {template} not found")
    to_add.extend(libraries)
    project_sha = stager.remote_sha256(staged["project"])
    if to_add:
        added = bridge.call("project.documents.add", {"project_path": staged["project"], "paths": to_add,
                                                       "expected_project_sha256": project_sha})
        added = added.get("result", added)
        steps.append(f"project documents: {added.get('status')} {[path.rsplit(chr(92), 1)[-1] for path in added.get('added') or []]}")
        project_sha = str(added.get("output_project_sha256") or stager.remote_sha256(staged["project"]))
    variables = {key: str(value) for key, value in (board.get("parameters") or {}).items() if value is not None}
    if variables:
        bridge.call("project.parameters.apply", {"project_path": staged["project"], "expected_sha256": project_sha,
                                                  "variables": variables})
        steps.append(f"parameters: {sorted(variables)}")
    book_target = f"{directory}\\{board.get('book_target') or 'Top.SchDoc'}"
    if stager.remote_sha256(book_target + ".etch-book-state.json") is not None and (to_add or variables):
        # The managed book records the project file hash; accept the completion so the next
        # sheet-book plan does not block with "Native PrjPcb changed after managed apply".
        bridge.call("schematic.sheet_book.accept", {"target_path": book_target, "project_path": staged["project"],
                                                   "project": True})
        steps.append("book state accepted the completed project file")
    result = {"project": staged["project"], "status": board.get("status"), "steps": steps}
    if pull is not None:
        result["pulled"] = etch_daily.pull_project(stager, pull)
    return result


# --------------------------------------------------------------------------- PLAN_STALE resolution

def _book_state(stager: etch_daily.Stager, target_native: str) -> tuple[str, dict, dict[str, str]]:
    """(state native path, state document, page_key -> doc_name) of a managed book on the host."""
    state_native = target_native + ".etch-book-state.json"
    digest = stager.remote_sha256(state_native)
    if digest is None:
        raise ValueError(f"no managed book state at {state_native}: this project has no applied sheet book")
    with tempfile.TemporaryDirectory() as scratch:
        local = Path(scratch) / "state.json"
        stager.bridge.download_artifact(state_native, digest, local)
        state = json.loads(local.read_text(encoding="utf-8-sig"))
    import base64
    prior = json.loads(base64.b64decode(state["source_plan_base64"]))
    pages = {prior["project"]["page_key"]: prior["project"]["doc_name"]}
    pages.update({child["page_key"]: child["doc_name"] for child in prior.get("children") or []})
    return state_native, state, pages


def sheets_keep(bridge: ManagedBridge, stager: etch_daily.Stager, pages: list[str], *, project: str,
                target: str = "Top.SchDoc") -> dict:
    """Accept hand edits on the named pages as the new managed baseline (PLAN_STALE clears)."""
    native_project, directory, local_dir = _native_project(stager, project)
    target_native = target if "\\" in target else f"{directory}\\{target}"
    accepted = bridge.call("schematic.sheet_book.accept", {"target_path": target_native, "project_path": native_project,
                                                          "pages": pages})
    accepted = accepted.get("result", accepted)
    value = {"accepted": [row.get("page_key") for row in accepted.get("accepted") or []], "state_backup": accepted.get("backup")}
    if local_dir is not None:
        value["pulled"] = etch_daily.pull_project(stager, Path(project))
    value["note"] = ("kept for etch; sch-layout must record these pages as overrides or the next regeneration of "
                     "generator-owned objects on them still applies (docs FEEDBACK-ETCH-KEEP-OVERRIDES)")
    return value


def sheets_restore(bridge: ManagedBridge, stager: etch_daily.Stager, pages: list[str], *, project: str,
                   target: str = "Top.SchDoc") -> dict:
    """Discard hand edits: put the last applied version of each page back on the host.

    The Mac copy from the last pull is that version (its hash matches the book state); if the
    hand edit was already pulled, restore the file from git first. Close the sheet in Altium.
    """
    if not etch_daily.is_local_file(project):
        raise ValueError("etch sheets restore needs the local project (the last applied pages come from it)")
    local_project = Path(project).expanduser().resolve()
    native_project = etch_daily.slot_path(stager.settings, local_project)
    directory = native_project.rsplit("\\", 1)[0]
    target_native = target if "\\" in target else f"{directory}\\{target}"
    _, state, page_docs = _book_state(stager, target_native)
    restored, unchanged = [], []
    for page in pages:
        if page not in page_docs:
            raise ValueError(f"unknown page {page}; book pages: {sorted(page_docs)}")
        local = local_project.parent / page_docs[page]
        expected = str(state["document_sha256"][page])
        if not local.is_file() or etch_daily.sha256_file(local) != expected:
            raise ValueError(f"{local} is not the last applied version of {page} (expected sha256 {expected[:12]}); "
                             f"restore it from git first (git checkout -- {local.name})")
        native = f"{directory}\\{page_docs[page]}"
        remote = stager.remote_sha256(native)
        if remote == expected:
            unchanged.append(page)
            continue
        bridge.upload_artifact(local, native, overwrite=remote is not None, expected_current_sha256=remote)
        stager.manifest.set(native, expected, local)
        restored.append(page)
    return {"restored": restored, "unchanged": unchanged}


# --------------------------------------------------------------------------- design export / diff

EXPORT_SCOPES = ["project", "schematic-connectivity", "bom-variants", "pcb-geometry-placement",
                 "stackup-drill-impedance", "rules-classes-xsignals"]


def host_build_id(health: dict) -> str | None:
    """The host's active Worker build (its DLL sha256) from ``/v1/health``; None when not reported."""
    worker = health.get("worker") if isinstance(health, dict) else None
    value = worker.get("sha256") if isinstance(worker, dict) else None
    return str(value) if value else None


def _project_content_key(project: Path, build_id: str = "", native_modules: str = "") -> str | None:
    """Hash of exactly the files staging uploads for an export (etch_daily.project_upload_plan: every
    project-folder file except outputs, logs, previews and dotfiles, the external library documents
    the project depends on and their model assets), the export format, the host staging layout and the
    host plugin build and the Altium build (native-module hash) that produced it, and the resolved
    project path. None (do not cache) when a library the project references is missing or its
    dependencies cannot be resolved: such an export may change once the library is back."""
    root = project.expanduser().resolve().parent
    missing: list[str] = []
    try:
        files, external, assets = etch_daily.project_upload_plan(project, missing=missing)
    except (OSError, ValueError):
        return None
    if missing:
        return None
    digest = hashlib.sha256(f"{etch_design.VERSION}\0staging-{etch_daily.STAGING_LAYOUT_VERSION}\0{build_id}\0"
                            f"{native_modules}\0{project.expanduser().resolve()}\0".encode())
    for path in files:
        digest.update(str(path.relative_to(root)).encode() + b"\0" + etch_daily.sha256_file(path).encode())
    for path in [*external, *assets]:
        digest.update(b"lib\0" + str(path).encode() + b"\0" + etch_daily.sha256_file(path).encode())
    return digest.hexdigest()


#: Host scratch folder (under host_work_root, beside _render) for the design.state.inspect result file.
EXPORT_SCRATCH_DIR = "_export"


def inspect_design_state(bridge: ManagedBridge, settings: etch_daily.EtchSettings, native: str) -> dict:
    """One ``design.state.inspect`` of ``native`` whose result comes back as a file, never in the job reply.

    A large board's result (20.5 MB on a real one) is over the plugin's 16 MiB in-memory job-result limit
    (RESULT_TOO_LARGE), which broke export and with it diff, trace and view. So the plugin always writes the result
    to ``<host_work_root>\\_export\\<sha256(project)[:12]>\\design-state.json`` (etch's own work root, never beside
    the design; one file per project, overwritten by the next export) and the client downloads it, checking its sha256.
    """
    key = hashlib.sha256(ntpath.normcase(native).encode("utf-8")).hexdigest()[:12]
    artifact = ntpath.join(str(settings.host_work_root).rstrip("\\/"), EXPORT_SCRATCH_DIR, key, "design-state.json")
    reply = bridge.call("design.state.inspect", {"project_path": native, "scopes": EXPORT_SCOPES, "artifact_path": artifact})
    reply = reply.get("result", reply)
    result = _download_file_result(bridge, reply)
    if result is None:
        return reply                      # the result came inline (a host that ignores artifact_path)
    return result.get("result", result)


def _download_file_result(bridge: ManagedBridge, reply: dict) -> dict | None:
    """The result an inspection action wrote to its ``artifact_path`` file, downloaded with a sha256 check.

    None when the reply carries the result inline (no file reference), e.g. a host that ignored ``artifact_path``.
    """
    meta = reply.get("artifact") if isinstance(reply, dict) else None
    if not isinstance(meta, dict) or reply.get("response_embedded") is not False:
        return None
    with tempfile.TemporaryDirectory(prefix="etch-result-") as scratch:
        local = Path(scratch) / "result.json"
        bridge.download_artifact(str(meta["path"]), str(meta["sha256"]), local)
        return json.loads(local.read_text(encoding="utf-8"))


#: Read actions whose result can be far over the plugin's 16 MiB in-memory job-result limit on a large board
#: (``design.annotation_swap.inspect`` was 242 MB on a 1000-part board: RESULT_TOO_LARGE). ``etch call`` and the MCP
#: ``etch_call`` ask for these as a file result and download it (:func:`call_job_file_result`).
FILE_RESULT_ACTIONS = frozenset({"design.annotation_swap.inspect"})
#: Host scratch folder (under host_work_root, beside _export) for those result files.
RESULT_SCRATCH_DIR = "_results"


#: Above this size a file result stays on disk: ``etch call`` and the MCP routes return its reference
#: (``result_file.local_path``) instead of the parsed result, unless the caller asks for it inline. The same bound as
#: the plugin's in-memory job-result limit, so anything that would have fit inline still comes back inline.
INLINE_RESULT_MAX_BYTES = 16 * 1024 * 1024
#: Replies (MCP tool results, `etch call` / `etch host` output) above this size are not returned inline: a compact
#: summary plus the path of the full reply come back instead. ETCH_REPLY_INLINE_MAX_BYTES overrides it.
REPLY_INLINE_MAX_BYTES = 32 * 1024


def reply_inline_max_bytes() -> int:
    raw = os.environ.get("ETCH_REPLY_INLINE_MAX_BYTES", "").strip()
    return max(1024, int(raw)) if raw.isdigit() else REPLY_INLINE_MAX_BYTES


def reply_inline_forced() -> bool:
    """ETCH_REPLY_INLINE=1 (or `etch --inline`): print every reply in full, never the spill shape."""
    return os.environ.get("ETCH_REPLY_INLINE", "").strip() == "1"


def spill_hint(size: int) -> str:
    """The one paging hint of a spilled reply (MCP, `etch call`, every CLI verb)."""
    limit = reply_inline_max_bytes() if size <= INLINE_RESULT_MAX_BYTES else INLINE_RESULT_MAX_BYTES
    return (f"the reply is {size} bytes (over {size_text(limit)}); page it with `etch result <result_file.local_path>`"
            " (MCP: etch_exec_read name=result; key, cursor, limit) or rerun with --inline")


def size_text(limit: int) -> str:
    return f"{limit // (1024 * 1024)} MiB" if limit % (1024 * 1024) == 0 else f"{limit // 1024} KiB"


def _local_result_path(settings: etch_daily.EtchSettings, native: str) -> Path:
    """Where the client keeps a downloaded result file: ``<state_dir>/results/<key>/<name>`` (one per call key,
    overwritten by the next identical call). A Windows client in local mode reads the host file in place."""
    if os.name == "nt" and Path(native).is_file():
        return Path(native)
    return Path(settings.state_dir) / "results" / ntpath.basename(ntpath.dirname(native)) / ntpath.basename(native)


def read_complete(bridge: ManagedBridge, settings: etch_daily.EtchSettings, action: str, params: dict | None) -> dict:
    """PLANEAUTO1B: the copper check's own read of a COMPLETE_BY_DEFAULT action (etch_paging.complete: a cut reply
    is read once more with limit = its total, up to COMPLETE_MAX rows). Generic `etch call` / MCP etch_exec replies
    stay paged (:func:`call_job_file_result`)."""
    from . import etch_paging
    params, paging = etch_paging.to_native(action, params)
    return etch_paging.complete(_call_job_file_result(bridge, settings, action, params, inline=False), paging, params,
                                lambda again: _call_job_file_result(bridge, settings, action, again, inline=False))


def call_job_file_result(bridge: ManagedBridge, settings: etch_daily.EtchSettings, action: str, params: dict | None,
                         *, idempotency_key: str | None = None, inline: bool = False,
                         warnings: list[dict] | None = None) -> dict:
    """One native job for MCP (etch_exec / etch_call) and `etch call`: the shared paging names (``limit``, ``page``)
    are mapped to the action's own params first and the result gets ``paging`` (etch_paging); then
    :func:`_call_job_file_result`. A legacy alias (etch_mcp_catalog.LEGACY_ACTIONS) still runs and its reply carries
    the ACTION_DEPRECATED warning first (MCP etch_exec and `etch call` share this path). ``action``/``params`` are wire
    names (callers map canonical names first with etch_naming.resolve and pass its ``warnings``, which come next)."""
    from . import etch_mcp_catalog, etch_paging
    params, paging = etch_paging.to_native(action, params)
    if action in {"schematic.apply", "harness.apply"} and not (params or {}).get("compare"):
        from . import schematic_plan_ir as schematic_ir
        if schematic_ir.enabled():          # SCHIR: IR plan route (ETCH_SCHEMATIC_IR=1), opt-in until live-proven
            return {"action": action, "state": "succeeded", "route": "ir",
                    "result": schematic_ir.routed_apply(bridge, params or {}, settings.state_dir, action=action)}
    job = etch_paging.annotate(_call_job_file_result(bridge, settings, action, params, idempotency_key=idempotency_key,
                                                     inline=inline), paging)
    first = [item for item in [etch_mcp_catalog.deprecation_warning(action), *(warnings or [])] if item]
    if first and isinstance(job, dict):
        job = {**job, "warnings": [*first, *[item for item in job.get("warnings") or [] if item not in first]]}
    return job


def _call_job_file_result(bridge: ManagedBridge, settings: etch_daily.EtchSettings, action: str, params: dict | None,
                          *, idempotency_key: str | None = None, inline: bool = False) -> dict:
    """``bridge.call_job``; for :data:`FILE_RESULT_ACTIONS` the result comes back as a file, never in the job reply.

    Without a caller ``artifact_path`` the plugin writes the result to
    ``<host_work_root>\\_results\\<key>\\<action>.json`` (key = sha256 of action and params; the next identical
    call overwrites it) and the client streams it to ``<state_dir>/results/<key>/``, checking its sha256. The job then
    carries ``result_file`` (the host reference plus ``local_path``). Up to :data:`INLINE_RESULT_MAX_BYTES` (or with
    ``inline``) it also carries the parsed result as ``result``, so callers see the same shape as a small inline
    result; above it ``result`` is left out and ``result_inline`` is false (a 324 MB result is not parsed or printed).
    A caller ``artifact_path`` is left alone: the reply then names the file (fetch it with ``etch_download_artifact``).
    """
    if action not in FILE_RESULT_ACTIONS or (isinstance(params, dict) and "artifact_path" in params):
        return bridge.call_job(action, params, idempotency_key=idempotency_key)
    params = dict(params or {})
    key = hashlib.sha256(json.dumps({"action": action, "params": params}, sort_keys=True).encode("utf-8")).hexdigest()[:12]
    params["artifact_path"] = ntpath.join(str(settings.host_work_root).rstrip("\\/"), RESULT_SCRATCH_DIR, key,
                                          action + ".json")
    job = bridge.call_job(action, params, idempotency_key=idempotency_key)
    reply = job.get("result")
    meta = reply.get("artifact") if isinstance(reply, dict) and reply.get("response_embedded") is False else None
    if not isinstance(meta, dict):
        return job                        # inline after all (a host that ignores artifact_path)
    local = _local_result_path(settings, str(meta["path"]))
    local.parent.mkdir(parents=True, exist_ok=True)
    bridge.download_artifact(str(meta["path"]), str(meta["sha256"]), local)
    size = local.stat().st_size
    result_file = {**meta, "local_path": str(local)}
    if inline or size <= INLINE_RESULT_MAX_BYTES:
        return {**job, "result": json.loads(local.read_text(encoding="utf-8")), "result_file": result_file}
    rest = {name: value for name, value in job.items() if name != "result"}
    return {**rest, "result_file": result_file, "result_inline": False, "summary": {"bytes": size},
            "hint": spill_hint(size)}


def export(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, use_cache: bool = True) -> dict:
    """``etch export``: the design as structured JSON (components, nets, BOM, board, rules).

    One ``design.state.inspect`` job on the host (result fetched as a file, :func:`inspect_design_state`), normalized
    on the client. Exports of local
    projects are cached by the content of their design and library files plus the staging layout
    version and the host plugin build; a partial export, one with 0 components or one of a project
    with a missing library is never cached. The key includes the Altium build (no cache when the host
    does not report it) and is re-checked after the export: files edited meanwhile are not cached
    under the old key.
    """
    cache = key = None
    if etch_daily.is_local_file(project):
        from .etch_snapshot import _altium_facts
        try:
            build_id = host_build_id(bridge.health())
        except Exception:                 # no build id, no cache: never serve a result from another plugin build
            build_id = None
        modules = _altium_facts(bridge).get("native_modules_sha256") if build_id else None
        key = (_project_content_key(Path(project).expanduser().resolve(), build_id, str(modules))
               if build_id and modules else None)
        if key:
            cache = stager.settings.state_dir / "exports" / f"{key}.json"
        if use_cache and cache is not None and cache.is_file():
            return etch_design.upgrade(json.loads(cache.read_text(encoding="utf-8")))
    # Read-only: a library missing locally does not change the design state; it is warned about, not fatal.
    native, _directory, _local = _native_project(stager, project, allow_missing_libraries=True)
    result = inspect_design_state(bridge, stager.settings, native)
    document = etch_design.normalize(result)
    failed = [row for row in result.get("failed_scopes") or [] if isinstance(row, dict)]
    if failed or result.get("partial"):
        # The scopes that worked are written; the caller warns once per failed scope.
        document["partial"] = True
        document["failed_scopes"] = [{key: row.get(key) for key in ("scope", "path", "code", "message") if row.get(key) is not None}
                                     for row in failed]
    if (cache is not None and document.get("components") and not document.get("partial")
            and _project_content_key(Path(project).expanduser().resolve(), build_id, str(modules)) == key):
        cache.parent.mkdir(parents=True, exist_ok=True)
        cache.write_text(json.dumps(document, sort_keys=True), encoding="utf-8")
    return document


def erc_config(bridge: ManagedBridge, stager: etch_daily.Stager, project: str) -> dict:
    """``etch erc-config``: the project's ERC levels and connection matrix through ``project.options.pull`` (native
    project option getters; read-only, no compile), shaped by :func:`etch_netquery.erc_config`."""
    from . import etch_netquery
    native, _directory, _local = _native_project(stager, project, allow_missing_libraries=True)
    reply = bridge.call("project.options.pull", {"project_path": native})
    return etch_netquery.erc_config(reply.get("result", reply) if isinstance(reply, dict) else reply)


def partial_warnings(document: dict) -> list[str]:
    """One stderr WARNING line per scope a partial export could not read."""
    return [f"WARNING: export scope {row.get('scope')} failed{' on ' + str(row['path']) if row.get('path') else ''}: "
            f"{row.get('code')}: {row.get('message')}" for row in document.get("failed_scopes") or []]


def diff_partial_warnings(changes: dict) -> list[str]:
    """``partial_warnings`` for both sides of an ``--allow-partial`` diff, prefixed ``before:``/``after:``."""
    sides = changes.get("failed_scopes") if isinstance(changes.get("failed_scopes"), dict) else {}
    return [f"{side}: {line}" for side in ("before", "after")
            for line in partial_warnings({"failed_scopes": sides.get(side) or []})]


class PartialExportError(ValueError):
    """A diff input export is partial: the scopes that failed would show up as removed or unchanged."""

    code = "EXPORT_PARTIAL"


def require_complete(document: dict, label: str) -> None:
    """Refuse a partial export as a diff input, naming its failed scopes."""
    if document.get("partial") or document.get("failed_scopes"):
        failed = "; ".join(f"{row.get('scope')}{' on ' + str(row['path']) if row.get('path') else ''}: "
                           f"{row.get('code')}: {row.get('message')}" for row in document.get("failed_scopes") or []) or "unknown"
        raise PartialExportError(f"the {label} export is partial (failed scopes: {failed}); a diff would report the "
                                 "missing scopes as changes. Fix the failing scope, or rerun with --allow-partial to "
                                 "diff the scopes that were read")


def diff(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, before: str = "HEAD",
         after: str | None = None, log: Callable[[str], None] = lambda _line: None, allow_partial: bool = False,
         against: str | None = None, review: Path | str | None = None,
         review_size: tuple[int, int] | None = None) -> dict:
    """``etch diff``: semantic design changes between two git revisions (``after=None``: working tree).

    ``against``: compare ``project`` as it is (local or host path, no git) with this second project (for example a
    copy with a planned change). ``review``: also write the combined review artifact (semantic summary, route and
    DRC delta, Altium renders with the changed objects highlighted) into that local directory
    (:mod:`etch_review_artifact`); the result then carries ``review``.

    A partial export on either side is refused (its failed scopes would read as removed); with
    ``allow_partial`` the diff runs and carries ``partial`` plus both sides' ``failed_scopes``."""
    if against is not None:
        if after is not None or before != "HEAD":
            raise etch_daily.InputError("ARGUMENT_INVALID", "--against compares two projects; leave out --from/--to")
        paths = {"before": project, "after": against}
        labels = {"before": _file_name(project), "after": _file_name(against)}
        if labels["before"] == labels["after"]:
            labels = {"before": f"before: {labels['before']}", "after": f"after: {labels['after']}"}
    else:
        local = Path(project).expanduser().resolve()
        checkouts = stager.settings.state_dir / "revisions"

        def at(revision: str | None) -> str:
            if revision is None:
                return str(local)
            copy = etch_design.checkout(local, revision, checkouts)
            log(f"{revision}: {copy.parent}")
            return str(copy)

        paths = {"before": at(before), "after": at(after)}
        labels = {"before": before, "after": after or "working tree"}
    old = export(bridge, stager, paths["before"])
    new = export(bridge, stager, paths["after"])
    if not allow_partial:
        require_complete(old, labels["before"])
        require_complete(new, labels["after"])
    changes = etch_design.diff(old, new)
    changes["revisions"] = dict(labels)
    if old.get("partial") or new.get("partial"):
        changes["partial"] = True
        changes["failed_scopes"] = {"before": old.get("failed_scopes") or [], "after": new.get("failed_scopes") or []}
    if review is not None:
        from . import etch_review_artifact
        changes["review"] = etch_review_artifact.build(
            bridge, stager, before=paths["before"], after=paths["after"], labels=labels, changes=changes,
            out=Path(review), size=review_size or etch_review_artifact.DEFAULT_SIZE, log=log)
    return changes
