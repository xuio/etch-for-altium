"""Host config verbs: ``etch setup --add-root <dir>`` / ``--remove-root <dir>`` edit the plugin's ``allowedRoots``.

The artifact routes and every path-taking action accept only paths under an allowed root (ServerConfig.cs
RequireAllowedPath). These verbs replace hand-editing server.json: each entry is validated the way the plugin
uses it, the file is rewritten via a temporary file in its folder (so it keeps the folder's restricted ACL), and
the plugin re-reads server.json on the next request (no Altium restart). Never prints the token or secret.
"""
from __future__ import annotations

import json
import ntpath
import os
import re
import time
import uuid
from pathlib import Path
from typing import Any, Callable, Mapping

from . import etch_platform

_DRIVE_PATH = re.compile(r"^[A-Za-z]:\\")
_SHORT_NAME = re.compile(r"~\d")
_RESERVED = {"CON", "PRN", "AUX", "NUL", *(f"COM{n}" for n in range(1, 10)), *(f"LPT{n}" for n in range(1, 10))}


class HostConfigError(ValueError):
    def __init__(self, code: str, message: str, hint: str = ""):
        super().__init__(f"{code}: {message}")
        self.code, self.hint = code, hint


def _same_or_below(path: str, root: str) -> bool:
    a, b = path.rstrip("\\").lower(), root.rstrip("\\").lower()
    return a == b or a.startswith(b + "\\")


def protected_folders(env: Mapping[str, str] | None = None) -> list[str]:
    """Folders an allowed root may neither be nor contain nor sit inside: the plugin config (credentials),
    ProgramData and Windows itself."""
    env = dict(os.environ if env is None else env)
    program_data = env.get("PROGRAMDATA") or env.get("ProgramData") or r"C:\ProgramData"
    windows = env.get("SystemRoot") or env.get("SYSTEMROOT") or r"C:\Windows"
    return [str(folder).replace("/", "\\") for folder in (etch_platform.plugin_root(env), program_data, windows)]


def _final(path: str, *, strict: bool) -> str:
    """Final resolved path (junctions, symlinks, subst drives) without the \\\\?\\ prefix."""
    real = os.path.realpath(path, strict=strict)
    if real.startswith("\\\\?\\UNC\\"):
        return "\\\\" + real[8:]
    return real[4:] if real.startswith("\\\\?\\") else real


def _reparse_point(path: str) -> bool:
    try:
        info = os.lstat(path)
    except OSError:
        return False
    return os.path.islink(path) or bool(getattr(info, "st_file_attributes", 0) & 0x400)   # FILE_ATTRIBUTE_REPARSE_POINT


def normalize_root(raw: str, *, env: Mapping[str, str] | None = None, check_disk: bool | None = None) -> str:
    """One validated allowedRoots entry; raises HostConfigError. Text rules match the plugin (AllowedRootRules.cs):
    absolute drive folder, no ADS/wildcards, no drive root, no segment ending in a dot or space, no 8.3 short name,
    clear of the plugin config / ProgramData / Windows. On the host also: an existing folder, no link or junction
    anywhere on the path, a local final path, and that final path clear of the protected folders too."""
    if (raw or "") != (raw or "").strip():
        raise HostConfigError("ROOT_INVALID", f"{raw!r} has leading or trailing whitespace")
    text = (raw or "").replace("/", "\\")
    if not _DRIVE_PATH.match(text):
        raise HostConfigError("ROOT_INVALID", f"{raw!r} must be an absolute folder on a drive, like D:\\Work",
                              "UNC and relative paths are not accepted")
    if ":" in text[2:] or any(ch in text for ch in '<>"|?*'):
        raise HostConfigError("ROOT_INVALID", f"{raw!r} contains ':' after the drive or a wildcard character")
    for segment in text[3:].split("\\"):
        if segment in ("", ".", ".."):
            continue
        if segment.endswith((".", " ")):
            raise HostConfigError("ROOT_INVALID", f"{raw!r} has a segment ending in a dot or space (Windows strips it)")
        if _SHORT_NAME.search(segment):
            raise HostConfigError("ROOT_INVALID", f"{raw!r} uses an 8.3 short name ({segment})", "write the long folder name")
        if segment.split(".")[0].rstrip().upper() in _RESERVED:
            raise HostConfigError("ROOT_INVALID", f"{raw!r} uses the reserved device name {segment}")
    full = ntpath.normpath(text)
    if len(full.rstrip("\\")) <= 2:
        raise HostConfigError("ROOT_TOO_BROAD", f"{raw!r} is a whole drive", "name a folder on it, like D:\\Work")
    full = full.rstrip("\\")
    guards = protected_folders(env)

    def refuse_overlap(candidate: str, how: str) -> None:
        for folder in guards:
            if _same_or_below(candidate, folder) or _same_or_below(folder, candidate):
                raise HostConfigError("ROOT_PROTECTED", f"{full}{how} overlaps {folder}",
                                      "allowed roots may not expose the plugin config, ProgramData or Windows")
    refuse_overlap(full, "")
    if etch_platform.is_windows() if check_disk is None else check_disk:
        if not Path(full).is_dir():
            raise HostConfigError("ROOT_NOT_FOUND", f"{full} is not an existing folder", "create it first")
        parts = full.split("\\")
        for index in range(2, len(parts) + 1):
            prefix = "\\".join(parts[:index])
            if _reparse_point(prefix):
                raise HostConfigError("ROOT_REPARSE_POINT", f"{prefix} (on the path of {full}) is a link or junction",
                                      "name the real folder")
        try:
            real = _final(full, strict=True)
        except OSError as error:
            raise HostConfigError("ROOT_NOT_FOUND", f"{full} cannot be resolved ({error.strerror or error})") from None
        if real.startswith("\\\\"):
            raise HostConfigError("ROOT_NOT_LOCAL", f"{full} resolves to the network path {real}", "use a local folder")
        refuse_overlap(real.rstrip("\\"), f" (resolves to {real})")
        for folder in guards:
            try:
                guard = _final(folder, strict=False).rstrip("\\")
            except OSError:
                continue
            if _same_or_below(real, guard) or _same_or_below(guard, real):
                raise HostConfigError("ROOT_PROTECTED", f"{full} (resolves to {real}) overlaps {folder}",
                                      "allowed roots may not expose the plugin config, ProgramData or Windows")
    return full


def _write_replacing(path: Path, data: dict, *, attempts: int = 5) -> None:
    """Temporary file in the same folder (unique name), then an atomic replace, retried briefly while another
    process holds server.json open (Windows sharing violation); the temporary file never survives."""
    temporary = path.with_name(f"{path.name}.{uuid.uuid4().hex}.etch-tmp")
    try:
        temporary.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
        for attempt in range(attempts):
            try:
                os.replace(temporary, path)
                return
            except PermissionError as error:
                if attempt == attempts - 1:
                    raise HostConfigError("CONFIG_WRITE_FAILED", f"could not replace {path}: {error.strerror or error}",
                                          "close programs holding server.json open (or run elevated), then re-run") from None
                time.sleep(0.2 * (attempt + 1))
    except OSError as error:
        raise HostConfigError("CONFIG_WRITE_FAILED", f"could not write {path}: {error.strerror or error}",
                              "run from the account that runs Altium or an administrator terminal") from None
    finally:
        if temporary.exists():
            try:
                temporary.unlink()
            except OSError:
                pass


def _default_health(url: str) -> dict | None:
    from urllib.error import URLError
    from .managed_bridge import urlopen  # no proxy for loopback (F3)
    try:
        with urlopen(url.rstrip("/") + "/v1/health", timeout=3) as response:
            value = json.loads(response.read())
            return value if isinstance(value, dict) else None
    except (URLError, OSError, ValueError):
        return None


def config_fingerprint(text: str) -> str:
    """Secret-free identity of a server.json, the same value the plugin reports as /v1/health ``config.fingerprint``
    (ConfigFileCache.Fingerprint): the canonical JSON hash without bearerToken and hmacSecret."""
    from .design_merkle import qualified_hash
    data = json.loads(text)
    if not isinstance(data, dict):
        raise ValueError("server.json must be a JSON object")
    return qualified_hash({key: value for key, value in data.items() if key not in ("bearerToken", "hmacSecret")})


def plugin_generation(server_path: Path, *, health: Callable[[str], dict | None] | None = None) -> int | None:
    """The plugin's config generation before a write (None when unreachable or an older build)."""
    url = etch_platform.listener_url(etch_platform.read_json(server_path).get("prefixes"))
    value = (health or _default_health)(url) if url else None
    config = value.get("config") if isinstance(value, dict) else None
    return config.get("generation") if isinstance(config, dict) and isinstance(config.get("generation"), int) else None


def plugin_applied(server_path: Path, *, health: Callable[[str], dict | None] | None = None,
                   wait_s: float = 5.0, before_generation: int | None = None) -> dict[str, Any]:
    """Did the running plugin apply the server.json on disk? Its /v1/health ``config.fingerprint`` must equal the
    file's and, when ``before_generation`` is known, its generation must have moved past it (a credential-only change
    keeps the fingerprint). ``applied`` is True, False (older/invalid config) or None (not reachable / cannot tell)."""
    expected = config_fingerprint(server_path.read_text(encoding="utf-8-sig"))
    url = etch_platform.listener_url(etch_platform.read_json(server_path).get("prefixes"))
    if not url:
        return {"applied": None, "detail": "server.json names no listener; start Altium to apply the change"}
    fetch = health or _default_health
    deadline = time.monotonic() + wait_s
    while True:
        value = fetch(url)
        if value is None:
            return {"applied": None, "detail": f"the plugin is not reachable at {url} (Altium not running?); "
                                               "it applies the change when it starts"}
        config = value.get("config")
        if not isinstance(config, dict) or "fingerprint" not in config:
            return {"applied": None, "detail": "this plugin build does not report its configuration; restart Altium to be sure"}
        if config.get("status") == "invalid":
            return {"applied": False, "detail": f"the plugin reports {config.get('error_code')}: {config.get('error')}; it "
                                                "refuses authenticated requests until server.json is fixed"}
        generation = config.get("generation")
        moved = before_generation is None or (isinstance(generation, int) and generation > before_generation)
        if config.get("fingerprint") == expected and moved:
            return {"applied": True, "detail": f"the plugin applied it (config generation {generation})"}
        if time.monotonic() >= deadline:
            return {"applied": False, "detail": f"the plugin still runs another configuration (generation {generation}); "
                                                "check `etch doctor` or restart Altium"}
        time.sleep(0.25)


def root_problems(roots: list[str], *, env: Mapping[str, str] | None = None,
                  check_disk: bool | None = None) -> tuple[list[str], list[str]]:
    """(refused, missing) among existing allowedRoots: refused = the plugin rejects them (it fails closed on the
    whole file), missing = folders that do not exist (harmless until used)."""
    refused, missing = [], []
    for root in roots:
        try:
            normalize_root(str(root), env=env, check_disk=check_disk)
        except HostConfigError as error:
            (missing if error.code == "ROOT_NOT_FOUND" else refused).append(f"{root} ({str(error).split(': ', 1)[-1]})")
    return refused, missing


def allowed_roots_check(roots: list[str]) -> tuple[str, str, str, str]:
    """`etch doctor` row (status, name, detail, hint) for the plugin's allowedRoots."""
    refused, missing = root_problems(list(roots or []))
    if refused:
        return ("fail", "roots", "the plugin refuses these allowedRoots, so it rejects every request: " + "; ".join(refused),
                "remove them: etch setup --remove-root <dir> (then --add-root a valid folder)")
    if missing:
        return ("warn", "roots", "allowedRoots that do not exist: " + "; ".join(missing), "create the folder or --remove-root it")
    return ("ok", "roots", "allowedRoots: " + (", ".join(roots) or "none"), "")


def change_roots(add: list[str], remove: list[str], *, instance_id: str, dry_run: bool,
                 log: Callable[[str], None], step: Callable[[str], None],
                 env: Mapping[str, str] | None = None, check_disk: bool | None = None,
                 health: Callable[[str], dict | None] | None = None) -> dict[str, Any]:
    """Plan (and unless ``dry_run`` apply) allowedRoots additions/removals; returns a secret-free summary."""
    server_path = etch_platform.server_config_path(instance_id, env)
    if not server_path.is_file():
        raise HostConfigError("PLUGIN_NOT_CONFIGURED", f"no plugin server config at {server_path}",
                              "run `etch setup` (install) first and start Altium once")
    data = etch_platform.read_json(server_path)
    before = [str(value) for value in data.get("allowedRoots") or []]
    removing = {ntpath.normpath((raw or "").strip().replace("/", "\\")).rstrip("\\").lower() for raw in remove}
    kept = [value for value in before if value.rstrip("\\").lower() not in removing]
    refused, missing = root_problems(kept, env=env, check_disk=check_disk)
    if refused:
        raise HostConfigError("ROOT_EXISTING_INVALID", "server.json already allows roots the plugin refuses (it rejects every "
                              "request while they are there): " + "; ".join(refused),
                              "remove them in the same command: --remove-root <dir>")
    for entry in missing:
        log(f"warning: allowed root does not exist: {entry}")
    roots = list(before)
    added, removed = [], []
    for raw in add:
        entry = normalize_root(raw, env=env, check_disk=check_disk)
        if any(entry.lower() == value.rstrip("\\").lower() for value in roots):
            log(f"already allowed: {entry}")
            continue
        roots.append(entry)
        added.append(entry)
    for raw in remove:
        text = ntpath.normpath((raw or "").strip().replace("/", "\\")).rstrip("\\").lower()
        match = [value for value in roots if value.rstrip("\\").lower() == text]
        if not match:
            raise HostConfigError("ROOT_NOT_ALLOWED", f"{raw!r} is not an allowed root",
                                  "current roots: " + ", ".join(roots))
        roots = [value for value in roots if value not in match]
        removed.extend(match)
    if not roots:
        raise HostConfigError("ROOT_LAST", "the plugin needs at least one allowed root", "add another root first")
    stranded = [work for work in data.get("additionalWorkRoots") or []
                if not any(_same_or_below(str(work), value) for value in roots)]
    if stranded:
        raise HostConfigError("ROOT_IN_USE", "additionalWorkRoots would fall outside every allowed root: " + ", ".join(stranded),
                              "remove those work roots from server.json first")
    summary = {"server_config": str(server_path), "allowed_roots": roots, "added": added, "removed": removed,
               "status": "unchanged" if roots == before else ("dry-run" if dry_run else "changed")}
    if roots == before:
        return summary
    for entry in added:
        step(f"allow {entry} (artifact upload/download and path-taking actions)")
    for entry in removed:
        step(f"stop allowing {entry}")
    if not dry_run:
        generation = plugin_generation(server_path, health=health)
        data["allowedRoots"] = roots
        _write_replacing(server_path, data)
        log(f"allowedRoots written: {', '.join(roots)} ({server_path})")
        summary["plugin"] = plugin = plugin_applied(server_path, health=health, before_generation=generation)
        summary["status"] = "applied" if plugin["applied"] else "written"
        log(("" if plugin["applied"] else "NOT CONFIRMED: ") + plugin["detail"])
    return summary
