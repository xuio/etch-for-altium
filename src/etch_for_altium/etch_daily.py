from __future__ import annotations
from .etch_product import env_get, env_has

"""Daily-mode helpers for the etch CLI.

Settings (env > ``~/.config/etch/config.json`` > defaults), local-vs-host path
handling, stable per-library host slots with hash-guarded upload/write-back,
client-side restamping of hand-edited desired bundles, and compact plan
summaries with the electrical-risk table. Nothing here decides native state:
the plugin's ``library.state.plan`` / ``library.converge`` stay the sole
planners and transaction owners.
"""

from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from datetime import datetime, timezone
import base64
import hashlib
import json
import ntpath
import os
from pathlib import Path, PurePosixPath
import re
import sys
import threading
from typing import Any, Callable, TextIO
from urllib.parse import urlencode

from . import etch_platform, etch_site, library_form, library_state
from .ir_namespace import matches
from .managed_bridge import JobWaitTimeout, ManagedBridge, ManagedBridgeError
from .etch_instances import selected_instance, validate_instance
from .artifacts import sha256_matches

DEFAULT_URL = "http://127.0.0.1:8766"
DEFAULT_HOST_WORK_ROOT = r"C:\Etch\work"
CHANGE_ACTIONS = ("create", "update", "move", "delete", "state-update")
_NATIVE_PATH = re.compile(r"^(?:[A-Za-z]:[\\/]|\\\\)")
_PROBE_SHA = "0" * 64
_LFS_POINTER = b"version https://git-lfs.github.com/spec/v1"


# --------------------------------------------------------------------------- settings

@dataclass(frozen=True)
class EtchSettings:
    url: str | None
    token_file: str | None
    host_work_root: str
    state_dir: Path
    config_path: Path
    #: HMAC request-signing secret file (server.json hmacSecret) and PEM CA for an https url.
    hmac_secret_file: str | None = None
    ca_file: str | None = None
    #: Repo-relative folders holding canonical (production) libraries: daily apply refuses
    #: them; work_paths inside them are daily working copies (owner decision 2026-09-26).
    #: Config keys release_paths/work_paths, else the site file (etch_site); none by default.
    release_paths: tuple[str, ...] = ()
    work_paths: tuple[str, ...] = ()
    instance_id: str = "default"
    #: "remote" (host on another machine) or "local" (same Windows machine as Altium); see etch_platform.
    mode: str = "remote"
    mode_reason: str = ""
    #: Local mode: the plugin's own server.json (token, signing secret, listener prefix).
    server_config: str | None = None

    @property
    def local(self) -> bool:
        return self.mode == "local"


def etch_config_path(env: dict[str, str] | None = None) -> Path:
    return etch_platform.config_file(env)


def load_settings(env: dict[str, str] | None = None, *, instance: str | None = None) -> EtchSettings:
    """Resolve Mac-side settings: ETCH_* env vars win over the JSON config file."""
    env = os.environ if env is None else env
    instance_id = validate_instance(instance if instance is not None else selected_instance() or env.get("ETCH_INSTANCE"))
    path = etch_config_path(env)
    if instance_id != "default":
        path = path.parent / "instances" / instance_id / "config.json"
        if not path.is_file():
            raise ValueError(f"etch instance {instance_id} has no profile at {path}; never falling back to default")
    data: dict[str, Any] = {}
    if path.is_file():
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        if not isinstance(data, dict):
            raise ValueError(f"{path} must contain a JSON object")

    site = etch_site.site_defaults(env)

    def pick(variable: str, key: str) -> Any:
        return env.get(variable) or data.get(key)

    token_file = pick("ETCH_TOKEN_FILE", "token_file")
    if not token_file and (path.parent / "token").is_file():
        token_file = str(path.parent / "token")
    def local_file(variable: str, key: str, default_name: str) -> str | None:
        value = pick(variable, key)
        if not value and (path.parent / default_name).is_file():
            value = str(path.parent / default_name)
        return str(Path(value).expanduser()) if value else None

    default_root = DEFAULT_HOST_WORK_ROOT if instance_id == "default" else rf"C:\Etch\instances\{instance_id}\work"
    root = str(pick("ETCH_HOST_WORK_ROOT", "host_work_root") or default_root).rstrip("\\/")
    default_state = etch_platform.cache_dir(env)
    if instance_id != "default":
        default_state = default_state / "instances" / instance_id
    state = pick("ETCH_STATE_DIR", "state_dir") or default_state
    mode, mode_reason = etch_platform.resolve_mode(env, data, site, instance_id=instance_id)
    hmac_secret_file = local_file("ETCH_HMAC_SECRET_FILE", "hmac_secret_file", "hmac-secret")
    url = pick("ETCH_URL", "url")
    ca_file = local_file("ETCH_CA_FILE", "ca_file", "host-ca.pem")
    server_config = None
    if mode == "local":
        # Same machine as Altium: the plugin's server.json supplies what the config does not.
        server = etch_platform.server_config_path(instance_id, env, data)
        server_config = str(server)
        # Token and signing secret come from ONE source: both explicitly configured, else the
        # plugin's server.json (a leftover default ~/.config/etch/token must not split them).
        explicit_token = pick("ETCH_TOKEN_FILE", "token_file")
        explicit_secret = pick("ETCH_HMAC_SECRET_FILE", "hmac_secret_file")
        if not (explicit_token and explicit_secret):
            token_file = hmac_secret_file = None
        if not url and server.is_file():
            url = etch_platform.listener_facts(server).get("url")
        if (not ca_file and url and url.startswith("https:")
                and Path(etch_platform.LOCAL_CERTIFICATE).is_file()):
            ca_file = etch_platform.LOCAL_CERTIFICATE
    return EtchSettings(
        url=url,
        token_file=str(Path(token_file).expanduser()) if token_file else None,
        host_work_root=root,
        state_dir=Path(state).expanduser(),
        config_path=path,
        hmac_secret_file=hmac_secret_file,
        ca_file=ca_file,
        release_paths=tuple(data.get("release_paths") or site.get("release_paths") or ()),
        work_paths=tuple(data.get("work_paths") or site.get("work_paths") or ()),
        instance_id=instance_id,
        mode=mode,
        mode_reason=mode_reason,
        server_config=server_config,
    )


def _settings_or_none() -> EtchSettings | None:
    try:
        return load_settings()
    except (ValueError, OSError):
        return None


def _is_local(settings: Any) -> bool:
    return getattr(settings, "mode", "remote") == "local"


def connection_hint(url: str) -> str:
    settings = _settings_or_none()
    if _is_local(settings):
        return (f"cannot reach {url}: is Altium running on this machine with the etch plugin loaded? "
                f"(listener from {settings.server_config}); run `etch doctor`, or `etch setup` to install/repair")
    tunnel = (f"developer tunnel down? ({etch_site.tunnel_command()}) - or "
              if etch_platform.is_loopback_url(url) and etch_site.host_ssh_configured() else "")
    return (f"cannot reach {url}: {tunnel}Altium is not running with the etch plugin listening on the host - "
            "or this machine is not in the host's listener allowlist (on the host: `etch setup --allow-remote "
            "<this address>`); run `etch doctor`")


def auth_hint() -> str:
    settings = _settings_or_none()
    if _is_local(settings):
        return (f"server rejected the token: a configured token/--token-file overrides the plugin's own "
                f"{settings.server_config}; remove it or make it match bearerToken there")
    folder = etch_platform.display_path(etch_platform.config_dir())
    return (f"server rejected the token: check {folder}/token (or ETCH_TOKEN_FILE / --token-file) "
            "matches bearerToken in the host's server.json")


def _bridge_options(options: dict[str, Any]) -> dict[str, Any]:
    """Every daily client tells the `etch run --session` store about its jobs (a write clears the kept states)."""
    from . import etch_code
    return {"before_submit": etch_code.clear_sessions_on_write, **options}


def configured_bridge(args: Any, **options: Any) -> ManagedBridge:
    """The daily host client shared by the ``etch`` CLI and the MCP daily tools.

    ``args`` carries ``url``, ``url_explicit``, ``token_file``, ``config`` and ``timeout``
    (the CLI namespace, or an equivalent one). The etch config fills url, token, signing
    secret and CA unless ``--url``/``ETCH_*`` set them; every job gets an
    idempotency key and compact polls. ``options`` are extra :class:`ManagedBridge`
    fields (waits, callbacks). ``args.url``/``args.token_file`` are updated in place.
    """
    from .etch_client import _bridge as client_bridge
    from .etch_snapshot import refuse_live
    # Offline mode (--snapshot / ETCH_SNAPSHOT): no host connection is ever built.
    refuse_live(args, f"etch {getattr(args, 'command', None) or 'this command'}")
    settings = load_settings(instance=getattr(args, "instance", None))
    if not args.url_explicit and settings.url:
        args.url = settings.url
    if not args.token_file and not env_get("ETCH_TOKEN") and settings.token_file:
        args.token_file = settings.token_file
    if (_is_local(settings) and not args.token_file and not env_get("ETCH_TOKEN")
            and not getattr(args, "config", None) and settings.server_config and Path(settings.server_config).is_file()):
        # Local mode: authenticate with the plugin's own server.json (token + signing secret); the
        # url was resolved from its prefix above, so the raw prefix must not override it.
        args.config = settings.server_config
        args.url_explicit = True
    try:
        extra: dict[str, Any] = {"auto_idempotency": True, "compact_poll": True, "instance_id": settings.instance_id}
        if settings.ca_file and not env_get("ETCH_CA_FILE"):
            extra["ca_file"] = settings.ca_file
        if settings.hmac_secret_file and not env_get("ETCH_HMAC_SECRET"):
            extra["hmac_secret"] = Path(settings.hmac_secret_file).read_text(encoding="utf-8-sig").strip()
        from . import etch_dialogs
        watch = etch_dialogs.DialogWatch(settings.state_dir) if etch_dialogs.enabled() and "dialog_handler" not in options else None
        if watch is not None:
            extra["dialog_handler"] = watch
        bridge = client_bridge(args, **_bridge_options({**extra, **options}))
        if watch is not None:
            watch.bridge = bridge
        return bridge
    except etch_platform.ServerConfigInvalid:
        raise
    except ValueError as exc:
        raise ValueError(f"{exc} (or put it in {settings.config_path.parent / 'token'})") from exc


def error_hint(exc: BaseException, *, url: str = DEFAULT_URL, timeout: float = 30) -> str | None:
    """One-line operator hint for a failed daily call (tunnel, token, stale hash, wait cap), or the error's own."""
    if isinstance(getattr(exc, "hint", None), str) and exc.hint:
        return exc.hint
    if getattr(exc, "code", None) == "SERVER_CONFIG_INVALID":
        return "the etch plugin's server.json is broken: run `etch setup` to repair it, or restore its backup"
    if isinstance(exc, JobWaitTimeout):
        return (f"job {exc.job_id} is still running on the host; follow it with `etch job {exc.job_id} --wait` "
                f"or stop it with `etch job {exc.job_id} --cancel`")
    if isinstance(exc, ManagedBridgeError):
        error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
        code = error.get("code") if isinstance(error, dict) else None
        if exc.status in (0, 503) and code in ("CONNECTION_ERROR", "HTTP_ERROR"):
            settings = _settings_or_none()
            if _is_local(settings) and (hint := etch_platform.unregistered_loopback_hint(
                    getattr(settings, "url", None), getattr(settings, "server_config", None))):
                return hint
        if exc.status == 0 and code == "CONNECTION_ERROR":
            return connection_hint(url)
        if exc.status in (401, 403) and code in (None, "UNAUTHORIZED", "AUTHENTICATION_REQUIRED", "INVALID_TOKEN", "HTTP_ERROR"):
            return auth_hint()
        if code == "PATH_NOT_ALLOWED":
            settings = _settings_or_none()
            if _is_local(settings):
                return (f"local mode passes paths under the plugin's allowedRoots through unchanged and copies Altium "
                        f"design files from elsewhere into its work root; this path is neither: move the project under "
                        f"an allowed root, or allow its folder on the host: `etch setup --add-root <dir>` "
                        f"(applies without restarting Altium)")
            return None
        if code == "ETCH_PAUSED":
            return ("etch changes are paused by the user in Altium's etch panel; reads still work "
                    "(only the user can turn the pause off, in the panel)")
        if code in ("ALTIUM_SURFACE_INCOMPATIBLE", "ALTIUM_FAMILY_UNQUALIFIED"):
            from . import etch_compat
            return etch_compat.refusal_hint(error)
        if code == "LIBRARY_BUNDLE_HASH_STALE":
            return ("the desired bundle's content_hash is stale; daily mode restamps local files automatically "
                    "(not with --release/--no-restamp or for host-only paths)")
        return None
    if isinstance(exc, TimeoutError):
        return f"no reply within {timeout:g}s (--timeout); is the host responsive?"
    return None


# --------------------------------------------------------------------------- paths

def is_native_path(path: str) -> bool:
    return bool(_NATIVE_PATH.match(path))


def is_local_mode() -> bool:
    settings = _settings_or_none()
    return _is_local(settings)


def _roots(settings: Any) -> list[str]:
    if not _is_local(settings) or not getattr(settings, "server_config", None):
        return []
    try:
        return [str(root) for root in etch_platform.listener_facts(Path(settings.server_config)).get("allowed_roots") or []]
    except (OSError, ValueError):
        return []


def local_allowed_roots() -> list[str]:
    """Local mode: the plugin's ``allowedRoots`` (server.json); [] in remote mode or when unreadable."""
    return _roots(_settings_or_none())


def _pathmod():
    return ntpath if etch_platform.is_windows() else os.path


def under_roots(path: str | Path, roots: list[str]) -> bool:
    """Lexical check (abspath + normcase, never resolve(): that turns mapped/subst drives into UNC paths)."""
    module = _pathmod()
    full = module.normcase(module.abspath(os.path.expanduser(str(path))))
    for root in roots:
        base = module.normcase(module.abspath(str(root))).rstrip("\\/")
        if full == base or full.startswith(base + module.sep):
            return True
    return False


def is_host_path(path: str) -> bool:
    """A Windows-looking path given on a Mac/Linux client names a file on the host, not on this machine.
    On a Windows client every path is a local one (local or remote mode)."""
    return is_native_path(path) and not etch_platform.is_windows()


class InputPathError(ValueError):
    """A command input that is neither a file on this machine nor an absolute host path."""
    code = "PATH_NOT_FOUND"


class InputError(ValueError):
    """A refused command input with a stable product code (the CLI and MCP error envelopes read ``code``)."""

    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def caller_path(path: Path) -> Path:
    """CHURN-1/CALLERPATH1: a relative path resolves against the caller's directory, not the process cwd of a wrapper
    that changed directory: ``ETCH_CALLER_CWD`` (an absolute directory a wrapper exports before its ``cd``) when set,
    else the cwd. A relative ETCH_CALLER_CWD is refused."""
    if path.is_absolute():
        return path
    base = os.environ.get("ETCH_CALLER_CWD")
    if base and not Path(base).is_absolute():
        raise InputError("CALLER_CWD_INVALID", f"ETCH_CALLER_CWD must be an absolute directory: {base}")
    return (Path(base) if base else Path.cwd()) / path


def unsupported_path(path: str, what: str, suffixes: tuple[str, ...]) -> InputError:
    """PATH_TYPE_UNSUPPORTED with the whole path (quoted, so a cut or padded path shows) and a hint.

    A path without a known suffix is often cut by the shell before etch saw it: POSIX sh/zsh ``echo`` treats a
    backslash-c as "stop output", so a VM path through ``...\\work\\ckptlive\\...`` arrives as ``...\\work``
    (CHECKPOINT-LIVE)."""
    listed = ", ".join(suffixes)
    text = f'unsupported {what} path "{path}": expected one of {listed}'
    name = path.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1]
    if "." not in name:
        text += ("; the path has no file suffix: if it was built with a shell echo, a backslash-c in it (e.g. \\ckpt) "
                 "ends the output there; build it with printf '%s' or pass the path literally")
    return InputError("PATH_TYPE_UNSUPPORTED", text)


def require_host_path(value: str | None, name: str) -> None:
    """Inputs passed to the plugin unchanged (nothing is staged) must be absolute host paths.

    A relative or POSIX path would reach Altium, which resolves it against its own working folder
    (C:\\WINDOWS\\system32) and refuses it with PATH_NOT_ALLOWED; refuse it here with the reason instead.
    """
    if value is None or is_native_path(str(value)):
        return
    raise InputError("HOST_PATH_REQUIRED", f"{name} must be an absolute path on the Altium host, got {value} "
                     f"(this command does not stage local files; copy the project to the host first, e.g. with "
                     f"`etch open <local .PrjPcb>`, and pass the host path it reports)")


def require_input_path(value: str) -> None:
    """One rule for every command input that may live here or on the Altium host.

    An existing local file or folder is local (staged in remote mode). An absolute Windows path (drive or UNC)
    that does not exist here names a file on the host. Anything else (a relative or POSIX path that does not
    exist) fails here: sent to the host, Altium would resolve it against its own working folder
    (C:\\WINDOWS\\system32) and refuse it there with PATH_NOT_ALLOWED.
    """
    if not value or value.startswith("-") or Path(value).expanduser().exists() or is_native_path(value):
        return
    raise InputPathError(f"file not found: {value} (a file on the Altium host needs its absolute path, "
                         f"e.g. C:\\Etch\\board\\board.PrjPcb)")


def is_client_file(path: str) -> bool:
    """An existing file on THIS machine (on a Mac/Linux client a Windows-looking path is a host path)."""
    if is_native_path(path) and not etch_platform.is_windows():
        return False
    return Path(path).expanduser().is_file()


def is_local_file(path: str) -> bool:
    """True for a client-side file, in every mode (the one predicate CLI and MCP share).

    Remote mode stages it into the host work root. Local mode: a file under the plugin's
    ``allowedRoots`` IS its host path (:func:`slot_path` returns it unchanged, so "staging" is a hash
    probe and write-back a no-op); an Altium design file outside them is staged into the work root
    (:data:`STAGEABLE_SUFFIXES`), anything else is refused, so the plugin's path guard never widens.
    """
    return is_client_file(path)


def in_place(path: str) -> bool:
    """Local mode and under allowedRoots: the client file is the host file (no staging, no write-back)."""
    settings = _settings_or_none()
    return _is_local(settings) and under_roots(path, _roots(settings))


#: Local mode, outside allowedRoots: the only files etch copies into the work root.
STAGEABLE_SUFFIXES = (".prjpcb", ".prjpcbstructure", ".prjpcbvariants", ".schdoc", ".pcbdoc", ".harness",
                      ".outjob", ".schlib", ".pcblib", ".intlib", ".pcb3dlib", ".dblib", ".dblink", ".libpkg",
                      ".step", ".stp", ".json")


#: argparse attributes that carry a document/project path (localize_args).
_PATH_ARGS = ("path", "project", "document", "source", "library", "desired", "desired_positional",
              "input", "inputs", "outjob", "book", "template", "target")


def localize_args(args: Any) -> None:
    """Local mode: make existing relative document paths absolute before they reach the plugin
    (Altium resolves a relative path against its own working folder, not the shell's)."""
    if not is_local_mode():
        return

    def absolute(value: Any) -> Any:
        if not isinstance(value, str) or not value or is_native_path(value) or value.startswith("-"):
            return value
        candidate = Path(value).expanduser()
        return os.path.abspath(candidate) if candidate.exists() else value

    for name in _PATH_ARGS:
        value = getattr(args, name, None)
        if isinstance(value, list):
            setattr(args, name, [absolute(item) for item in value])
        elif value is not None:
            setattr(args, name, absolute(value))


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def repo_root(path: Path) -> Path | None:
    for parent in (path.parent, *path.parent.parents):
        if (parent / ".git").exists():
            return parent
    return None


def is_release_path(settings: EtchSettings, local: Path) -> bool:
    """True for a canonical library: inside a release path of its repo and not in a work path."""
    local = local.expanduser().resolve()
    root = repo_root(local)
    if root is None:
        return False
    relative = local.relative_to(root).as_posix()

    def under(prefixes: tuple[str, ...]) -> bool:
        return any(relative.startswith(prefix.strip("/") + "/") for prefix in prefixes)

    return under(settings.release_paths) and not under(settings.work_paths)


# Bump when the host slot layout changes: the client export cache keys on it.
STAGING_LAYOUT_VERSION = 2


def project_anchor(directory: Path) -> Path:
    """Slot anchor of a file outside any git repository: the OUTERMOST folder (``directory`` or an
    ancestor) holding a ``.PrjPcb``, else ``directory`` itself.

    All documents of a non-git project (``Schematic\\``, ``Layout\\`` ...) so share the slot of the
    project being staged and keep their paths relative to its project file, even when a subfolder
    holds another ``.PrjPcb`` (a backup copy, an old revision): the nearest such folder would split
    one project across two host slots. Every file below a project folder anchors on the same folder,
    whichever file :func:`slot_path` is asked about.
    """
    anchor = None
    for parent in (directory, *directory.parents):
        try:
            if any(child.suffix.lower() == ".prjpcb" and child.is_file() for child in parent.iterdir()):
                anchor = parent
        except OSError:
            continue
    return anchor or directory


def slot_path(settings: EtchSettings, local: Path) -> str:
    """Stable host path for a local file: ``<host_work_root>\\<repo-relative path>``.

    Stable (not per-hash) on purpose: the plugin keys its observed cache,
    backups, staging copies and journals on the library path. Outside git the path is
    ``_local\\<hash of the project folder>\\<path relative to it>`` (see :func:`project_anchor`).
    """
    if _is_local(settings):
        absolute = _pathmod().abspath(os.path.expanduser(str(local)))
        if under_roots(absolute, _roots(settings)):
            return absolute                     # local mode: the file is its own host path
    local = local.expanduser().resolve()
    root = repo_root(local)
    if root is None:
        anchor = project_anchor(local.parent)
        parts: tuple[str, ...] = ("_local", hashlib.sha256(str(anchor).encode()).hexdigest()[:12],
                                  *local.relative_to(anchor).parts)
    else:
        parts = local.relative_to(root).parts
    return ntpath.join(settings.host_work_root, *parts)


def native_asset_directory(native_library: str) -> str:
    """Mirror of the plugin's default ``<library dir>\\<library stem>.assets``."""
    stem = ntpath.splitext(ntpath.basename(native_library))[0]
    return ntpath.join(ntpath.dirname(native_library), stem + ".assets")


# --------------------------------------------------------------------------- restamp

def _is_library_bundle(document: Any) -> bool:
    return isinstance(document, dict) and matches(document.get("schema"), library_state.BUNDLE_SCHEMA)


# --------------------------------------------------------------------------- slot manifest + stager

class SlotConflict(ValueError):
    pass


class SlotManifest:
    """Last-synced SHA per host slot, kept on the client (``<state_dir>/slots.json``)."""

    def __init__(self, state_dir: Path):
        self.path = state_dir / "slots.json"
        try:
            value = json.loads(self.path.read_text(encoding="utf-8"))
            self.data: dict[str, dict] = value if isinstance(value, dict) else {}
        except (OSError, ValueError):
            self.data = {}

    def get(self, native: str) -> str | None:
        row = self.data.get(native.lower())
        return row.get("sha256") if isinstance(row, dict) else None

    def forget_under(self, directory: str) -> int:
        """Drop every row for a host path inside ``directory`` (after the slot was removed on the host)."""
        prefix = directory.rstrip("\\").lower() + "\\"
        stale = [key for key in self.data if key.startswith(prefix)]
        for key in stale:
            del self.data[key]
        if stale:
            self._save()
        return len(stale)

    def _save(self) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        temporary = self.path.with_name(self.path.name + ".tmp")
        temporary.write_text(json.dumps(self.data, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        temporary.replace(self.path)

    def set_many(self, rows: list[tuple[str, str, Path | None]]) -> None:
        """Record several synced files with one write of the manifest."""
        stamp = datetime.now(timezone.utc).isoformat()
        for native, sha256, local in rows:
            self.data[native.lower()] = {"path": native, "sha256": sha256, "local": str(local) if local else None,
                                         "updated_utc": stamp}
        if rows:
            self._save()

    def set(self, native: str, sha256: str, local: Path | None = None) -> None:
        self.data[native.lower()] = {"path": native, "sha256": sha256, "local": str(local) if local else None,
                                     "updated_utc": datetime.now(timezone.utc).isoformat()}
        self._save()


@dataclass(frozen=True)
class StagedFile:
    local: Path
    native: str
    sha256: str
    uploaded: bool


class Stager:
    """Upload local files into their stable host slots and write mutated libraries back."""

    def __init__(self, bridge: ManagedBridge, settings: EtchSettings, *, overwrite_host: bool = False,
                 log: Callable[[str], None] | None = None):
        self.bridge = bridge
        self.settings = settings
        self.overwrite_host = overwrite_host
        self.manifest = SlotManifest(settings.state_dir)
        #: Set once the host has lost a file the manifest says was synced (slot cleaned or
        #: Altium reinstalled): from then on nothing is skipped on the manifest's word.
        self.slot_reset = False
        self.log = log or (lambda message: print(message, file=sys.stderr))
        self.uploaded_bytes = 0

    def remote_sha256_many(self, natives: list[str]) -> dict[str, str | None] | None:
        """``remote_sha256`` for many host files, BATCH_ITEMS per signed request; None when the host has no batch routes."""
        if not natives or not _batch_routes(self.bridge):
            return None
        found: dict[str, str | None] = {}
        for chunk in _chunks(list(natives)):
            replies = self.bridge.artifact_batch("hashes", [{"path": native} for native in chunk])
            if replies is None:
                return None
            if [reply.get("path") for reply in replies] != chunk:
                raise ValueError("artifact batch hashes: the host answered for other files than requested")
            found.update((reply["path"], reply["sha256"].lower() if reply.get("sha256") else None) for reply in replies)
        return found

    def remote_sha256(self, native: str) -> str | None:
        """SHA-256 of a host file, or None if absent, without downloading it.

        Asks for the file under an impossible hash: the server hashes it and
        answers 409 ARTIFACT_HASH_MISMATCH with ``details.actual`` (or 404).
        """
        try:
            self.bridge._request_bytes("/v1/artifacts/content?" + urlencode({"path": native, "sha256": _PROBE_SHA}))
        except ManagedBridgeError as exc:
            error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
            error = error if isinstance(error, dict) else {}
            if exc.status == 404 and error.get("code") == "ARTIFACT_NOT_FOUND":
                return None
            details = error.get("details") if isinstance(error.get("details"), dict) else {}
            if exc.status == 409 and error.get("code") == "ARTIFACT_HASH_MISMATCH" and details.get("actual"):
                return str(details["actual"]).lower()
            raise
        raise ValueError(f"host hash probe for {native} unexpectedly matched")

    @staticmethod
    def _require_content(local: Path) -> None:
        with local.open("rb") as handle:
            if handle.read(len(_LFS_POINTER)) == _LFS_POINTER:
                raise ValueError(f"{local} is a Git LFS pointer, not the file; run `git lfs pull -I {local}` first")

    def _upload(self, local: Path, native: str, remote: str | None) -> None:
        if _is_local(self.settings):
            if local.suffix.lower() not in STAGEABLE_SUFFIXES:
                raise ValueError(f"{local} is outside the plugin's allowedRoots and not an Altium design file; "
                                 f"move it under {', '.join(_roots(self.settings)) or 'an allowed root'} "
                                 f"or allow its folder on the host: `etch setup --add-root <dir>`")
            print(f"etch: staged {local} into the work root ({native}): it is outside the plugin's allowedRoots",
                  file=sys.stderr)
        self.bridge.upload_artifact(local, native, overwrite=remote is not None, expected_current_sha256=remote)
        self.uploaded_bytes += local.stat().st_size

    def push_input(self, local: Path, native: str, *, trust_manifest: bool = False) -> StagedFile:
        """Stage a read-only input (desired bundle, model asset); replaced freely."""
        self._require_content(local)
        digest = sha256_file(local)
        if trust_manifest and not self.slot_reset and self.manifest.get(native) == digest:
            return StagedFile(local, native, digest, False)
        remote = self.remote_sha256(native)
        if remote is None and self.manifest.get(native) is not None:
            self.slot_reset = True
        uploaded = remote != digest
        if uploaded:
            self._upload(local, native, remote)
        self.manifest.set(native, digest, local)
        return StagedFile(local, native, digest, uploaded)

    def push_library(self, local: Path, native: str) -> StagedFile:
        """Stage the working library, refusing to clobber host-side edits we never saw."""
        self._require_content(local)
        digest = sha256_file(local)
        remote = self.remote_sha256(native)
        last = self.manifest.get(native)
        if remote is None and last is not None:
            self.slot_reset = True
        uploaded = False
        if remote != digest:
            if remote is not None and remote != last and not self.overwrite_host:
                conflict = SlotConflict(
                    f"host working copy {native} changed since this client last synced it "
                    f"(host {remote[:12]}, local {digest[:12]}, last synced {(last or 'never')[:12]}); "
                    "pass --overwrite-host to replace it with the local file")
                conflict.remote, conflict.local = remote, digest
                raise conflict
            self._upload(local, native, remote)
            uploaded = True
        self.manifest.set(native, digest, local)
        return StagedFile(local, native, digest, uploaded)

    def write_back(self, staged: StagedFile, native_sha256: str) -> dict:
        """Download the mutated host library over the local file (hash-verified, atomic)."""
        current = sha256_file(staged.local)
        if etch_platform.same_path(staged.local, staged.native):     # local mode: Altium changed it in place
            if current != native_sha256:
                raise SlotConflict(f"{staged.local} does not have the converged hash {native_sha256}")
            self.manifest.set(staged.native, native_sha256, staged.local)
            return {"path": str(staged.local), "sha256": current, "in_place": True}
        if current != staged.sha256:
            raise SlotConflict(
                f"{staged.local} changed locally while the host applied; not overwritten. "
                f"The converged library stays at {staged.native} (sha256 {native_sha256}).")
        result = self.bridge.download_artifact(staged.native, native_sha256, staged.local)
        self.manifest.set(staged.native, native_sha256, staged.local)
        return result


#: Parallel artifact downloads; each request is one short HTTPS round trip to the host.
DOWNLOAD_WORKERS = 6
#: Batched artifact routes (/v1/artifacts/batch/*): at most this many files per signed request (host cap 512) ...
BATCH_ITEMS = 256
#: ... and at most this many raw bytes per write batch: base64 + JSON stay under the host's default 1 MiB request
#: limit. A batch the host still refuses with 413 is halved; a single file then goes through the single-file route.
BATCH_WRITE_BYTES = 600_000


def _chunks(items: list, max_items: int = BATCH_ITEMS, size: Callable[[Any], int] | None = None,
            max_bytes: int | None = None) -> list[list]:
    chunks: list[list] = []
    batch: list = []
    total = 0
    for item in items:
        n = size(item) if size else 0
        if batch and (len(batch) >= max_items or (max_bytes is not None and total + n > max_bytes)):
            chunks.append(batch)
            batch, total = [], 0
        batch.append(item)
        total += n
    if batch:
        chunks.append(batch)
    return chunks


def _batch_routes(bridge: Any) -> bool:
    return callable(getattr(type(bridge), "artifact_batch", None)) and not getattr(bridge, "_artifact_batch_missing", False)


def _run_batch(bridge: Any, op: str, batch: list[tuple[dict, Any]], handle: Callable[[list[dict], list], None],
               single: Callable[[Any], None]) -> bool:
    """Send ``batch`` (``(request item, caller item)`` pairs) as one request; 413 halves it, a lone item that is still
    too large goes through ``single``. False when the host has no batch routes (nothing was sent then)."""
    try:
        replies = bridge.artifact_batch(op, [payload for payload, _ in batch])
    except ManagedBridgeError as exc:
        if exc.status != 413:
            raise
        if len(batch) == 1:
            single(batch[0][1])
            return True
        middle = len(batch) // 2
        return (_run_batch(bridge, op, batch[:middle], handle, single)
                and _run_batch(bridge, op, batch[middle:], handle, single))
    if replies is None:
        return False
    if len(replies) != len(batch) or any(reply.get("path") != payload["path"] for reply, (payload, _) in zip(replies, batch)):
        raise ValueError(f"artifact batch {op}: the host answered for other files than requested")
    handle(replies, [item for _, item in batch])
    return True


def _store_verified(target: Path, data: bytes, expected_sha256: str) -> None:
    actual = hashlib.sha256(data).hexdigest()
    if not sha256_matches(expected_sha256, actual):
        raise ValueError(f"artifact hash mismatch: expected {expected_sha256}, got {actual}")
    target = Path(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_name(target.name + ".download")
    temporary.write_bytes(data)
    os.replace(temporary, target)


def _download_batched(bridge: Any, items: list[tuple[str, str, Path]]) -> list[tuple[str, str, Path]]:
    """Batched reads; returns the items still to fetch one by one (all of them when the host has no batch routes)."""
    def handle(replies: list[dict], batch: list[tuple[str, str, Path]]) -> None:
        for reply, (_, digest, target) in zip(replies, batch):
            _store_verified(target, base64.b64decode(reply["content_base64"]), digest)

    chunks = _chunks(items)
    for index, chunk in enumerate(chunks):
        if not _run_batch(bridge, "read", [({"path": n, "sha256": d}, (n, d, t)) for n, d, t in chunk], handle,
                          lambda item: bridge.download_artifact(*item)):
            return [item for rest in chunks[index:] for item in rest]
    return []


def download_all(bridge: ManagedBridge, items: list[tuple[str, str, Path]]) -> None:
    """Download ``(host path, sha256, local target)`` items (each hash-verified): batched when the host has the
    batch routes (one signed request per BATCH_ITEMS files), else concurrently one by one."""
    if len(items) > 1 and _batch_routes(bridge) and not any(etch_platform.same_path(t, n) for n, _, t in items):
        items = _download_batched(bridge, items)
    if len(items) <= 1:
        for native, digest, target in items:
            bridge.download_artifact(native, digest, target)
        return
    # First failure stops the batch: queued downloads are cancelled, not sent (a refused host, e.g.
    # REPLAY_CACHE_FULL, otherwise got one more request per remaining object). The shared flag makes this
    # independent of when the main thread wakes: a worker that picks up an item after a failure sends nothing,
    # so at most DOWNLOAD_WORKERS requests (those already in flight) go out.
    failed = threading.Event()

    def fetch(native: str, digest: str, target: Path) -> None:
        if failed.is_set():
            return
        try:
            bridge.download_artifact(native, digest, target)
        except BaseException:
            failed.set()
            raise

    with ThreadPoolExecutor(max_workers=DOWNLOAD_WORKERS) as pool:
        futures = [pool.submit(fetch, *item) for item in items]
        try:
            for future in futures:
                future.result()
        except BaseException:
            pool.shutdown(wait=True, cancel_futures=True)
            raise


def _refuse_other_kind_bundle(local: Path, bundle_local: Path) -> None:
    """Refuse to overwrite a pulled bundle of the other library kind.

    X.PcbLib and X.SchLib in one folder both default to X.observed.json; without this check
    the second pull silently replaces the first one's bundle.
    """
    kind = {".pcblib": "PcbLib", ".schlib": "SchLib"}.get(local.suffix.lower())
    if kind is None or not bundle_local.is_file():
        return
    try:
        existing = json.loads(bundle_local.read_text(encoding="utf-8-sig")).get("library_kind")
    except (OSError, ValueError, AttributeError):
        return
    if existing in {"PcbLib", "SchLib"} and existing != kind:
        suggestion = bundle_local.with_name(f"{local.stem}.{kind}.observed.json")
        raise InputError("BUNDLE_KIND_MISMATCH",
                         f"{bundle_local} already holds a pulled {existing} bundle; pulling {local.name} would "
                         f"overwrite it. Pass --bundle {suggestion} (or move the existing bundle first).")


def pull_library(stager: "Stager", local: Path, bundle_local: Path) -> dict:
    """Observe a local working-copy library on the host and download the bundle plus its assets.

    Assets land in ``<bundle stem>.assets/`` so the bundle can be edited and fed straight
    back into ``etch apply`` (find_asset_root looks there). On the host they go to the same
    ``<library stem>.assets`` directory apply stages into, and are recorded as synced, so the
    first apply after a pull re-sends only assets that were edited locally.
    """
    _refuse_other_kind_bundle(local, bundle_local)
    native = slot_path(stager.settings, local)
    staged = stager.push_library(local, native)
    stem = ntpath.splitext(native)[0]
    native_bundle = stem + ".observed.json"
    native_assets = native_asset_directory(native)
    result = stager.bridge.refresh_library_state(native, native_bundle, asset_directory=native_assets, allow_cache=True)
    bundle_sha = stager.remote_sha256(native_bundle)
    if bundle_sha is None:
        raise ValueError(f"the host did not write {native_bundle}")
    stager.bridge.download_artifact(native_bundle, bundle_sha, bundle_local)
    bundle = json.loads(bundle_local.read_text(encoding="utf-8-sig"))
    # The host writes the full form with CRLF; keep the local copy in the short, readable form
    # (library_form.compact) and the one diff-friendly layout (library_state.dump_text), so one
    # change is one line. Reading it back (library_state.load) gives the host's full form again.
    library_state.write_text(bundle_local, library_form.compact(bundle))
    asset_root = bundle_local.parent / f"{bundle_local.stem}.assets"
    pending: list[tuple[str, str, Path]] = []
    synced: list[tuple[str, str, Path]] = []
    for asset in bundle.get("assets") or []:
        if not isinstance(asset, dict) or not asset.get("native_path") or not asset.get("path"):
            continue
        relative = PurePosixPath(str(asset["path"]).replace("\\", "/"))
        target = asset_root / relative
        raw = str(asset.get("raw_sha256") or asset.get("sha256")).split(":")[-1].lower()
        if not (target.is_file() and sha256_file(target) == raw):
            pending.append((str(asset["native_path"]), raw, target))
        synced.append((ntpath.join(native_assets, *relative.parts), raw, target))
    download_all(stager.bridge, pending)
    fetched = len(pending)
    for native_asset, raw, target in synced:
        stager.manifest.set(native_asset, raw, target)
    value = {"library": str(local), "host_path": native, "uploaded": staged.uploaded,
             "bundle": str(bundle_local), "resources": result.get("resource_count"),
             "complete": result.get("complete"), "assets": len(bundle.get("assets") or []),
             "assets_downloaded": fetched, "asset_directory": str(asset_root)}
    published = publish_library_hashes(local, native, result)
    if published is not None:
        value["library_hashes"] = str(published)
    return value


def publish_library_hashes(local: Path, native: str, refreshed: dict) -> Path | None:
    """Record a complete SchLib pull in ``<library folder>/published/library-hashes.json``.

    The record is the library publication a sheet book binds to (docs/SHEET-DRAWING-PLAN-SPEC.md, binding-hash
    definition): ``{host library path: {bundle_content_hash, native_sha256, published_utc}}``. The key is the host path
    the pull staged the library to, which is the ``library_path`` ``etch sheets --library <same local SchLib>`` sends,
    so ``etch sheets --library-hashes <this file>`` binds without a hand-written record. Other libraries' entries stay.
    An incomplete export (loss blockers) or a reply without both hashes publishes nothing.
    """
    if local.suffix.lower() != ".schlib" or refreshed.get("complete") is not True:
        return None
    content, native_sha = str(refreshed.get("bundle_hash") or ""), str(refreshed.get("native_sha256") or "")
    native_sha = native_sha.removeprefix("sha256:").lower()
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", content) or not re.fullmatch(r"[0-9a-f]{64}", native_sha):
        return None
    target = local.parent / "published" / "library-hashes.json"
    record = json.loads(target.read_text(encoding="utf-8-sig")) if target.is_file() else {}
    record[native] = {"bundle_content_hash": content, "native_sha256": native_sha,
                      "published_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")}
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(record, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return target


def pull_sheet(stager: "Stager", local: Path, bundle_local: Path) -> dict:
    """Observe a local SchDoc on the host (schematic.refresh) and download its bundle.

    ``etch pull`` of a local library goes through :func:`pull_library`; a local SchDoc used
    to take the same path and failed with LIBRARY_NOT_FOUND although the command documents
    schematic pulls. The sheet is staged to its slot and the bundle written beside it.
    """
    native = slot_path(stager.settings, local)
    staged = stager.push_input(local, native)
    native_bundle = ntpath.splitext(native)[0] + ".observed.json"
    reply = stager.bridge.call("schematic.refresh", {"path": native, "bundle_path": native_bundle})
    result = reply.get("result", reply) if isinstance(reply, dict) else {}
    bundle_sha = stager.remote_sha256(native_bundle)
    if bundle_sha is None:
        raise ValueError(f"the host did not write {native_bundle}")
    stager.bridge.download_artifact(native_bundle, bundle_sha, bundle_local)
    return {"sheet": str(local), "host_path": native, "uploaded": staged.uploaded, "bundle": str(bundle_local),
            "resources": result.get("resource_count"), "primitives": result.get("primitive_count"),
            "complete": result.get("complete")}


def fetch_library(stager: "Stager", local: Path, *, overwrite_local: bool = False) -> dict:
    """Download the host slot's library over the local working copy (e.g. after --detach or Ctrl-C)."""
    native = slot_path(stager.settings, local)
    remote = stager.remote_sha256(native)
    if remote is None:
        raise InputError("HOST_COPY_NOT_FOUND", f"no host working copy at {native} (etch pull or etch apply puts one there)")
    current = sha256_file(local) if local.is_file() else None
    if current == remote:
        return {"library": str(local), "host_path": native, "sha256": remote, "changed": False}
    last = stager.manifest.get(native)
    if current is not None and current != last and not overwrite_local:
        raise SlotConflict(f"{local} changed locally since it was last synced with {native}; "
                           "pass --overwrite-local to replace it with the host copy")
    stager.bridge.download_artifact(native, remote, local)
    stager.manifest.set(native, remote, local)
    return {"library": str(local), "host_path": native, "sha256": remote, "changed": True}


#: Values ``library_kind`` may take in a bundle with model assets (compared lower-case).
ASSET_LIBRARY_KINDS = ("pcblib", "schlib")


def find_asset_root(bundle: dict, desired_local: Path, library_local: Path | None,
                    explicit: Path | None) -> Path | None:
    """Local directory holding the bundle's model assets (relative ``path`` entries)."""
    # library_kind is checked on every bundle, with or without assets: it may later name a folder.
    raw_kind = bundle.get("library_kind")
    kind = str(raw_kind or "").lower()
    if raw_kind is not None and kind not in ASSET_LIBRARY_KINDS:
        raise InputError("LIBRARY_KIND_INVALID",
                         f"library_kind must be one of {', '.join(ASSET_LIBRARY_KINDS)} (any case), not {raw_kind!r}")
    assets = [asset for asset in bundle.get("assets") or [] if isinstance(asset, dict) and asset.get("path")]
    if not assets:
        return None
    for asset in assets:
        relative = PurePosixPath(str(asset["path"]).replace("\\", "/"))
        if relative.is_absolute() or ".." in relative.parts:
            raise InputError("ASSET_PATH_INVALID", f"model asset path must be relative and inside its root: {asset['path']}")
    if explicit is not None:
        candidates = [explicit.expanduser()]
    else:
        from .etch_mcp_catalog import confining
        candidates = [desired_local.parent, desired_local.parent / f"{desired_local.stem}.assets"]
        if kind:
            # ../assets/<kind> is a CLI convenience; under MCP only folders beside the bundle are searched.
            candidates += ([] if confining() else [desired_local.parent.parent / "assets" / kind]) + \
                [desired_local.parent / "assets" / kind]
        # etch pull writes the models beside its bundle, in <library>.observed.assets.
        pulled = [f"{library_local.stem}.observed.assets"] if library_local is not None else []
        if bundle.get("library_name"):
            pulled.append(f"{bundle['library_name']}.observed.assets")
        if library_local is not None:
            candidates.append(library_local.parent / f"{library_local.stem}.assets")
            candidates.append(library_local.parent / pulled[0])
        candidates += [desired_local.parent / name for name in pulled]
        candidates = list(dict.fromkeys(candidates))
    for candidate in candidates:
        if all((candidate / str(asset["path"]).replace("\\", "/")).is_file() for asset in assets):
            return candidate
    where = explicit or ", ".join(str(value) for value in candidates)
    hint = "pass --assets DIR"
    if explicit is None and library_local is not None:
        hint = f"pass --assets DIR (etch pull {library_local} writes them to {library_local.parent / pulled[0]})"
    raise InputError("ASSETS_NOT_FOUND", f"cannot find the {len(assets)} model assets of {desired_local} (looked in {where}); {hint}")


#: Model file suffixes the provider embeds as STEP assets.
STEP_SUFFIXES = (".step", ".stp")


def fill_asset_hashes(bundle: dict, root: Path) -> list[dict]:
    """Fill a bundle's missing model hashes from the local asset files (in place); return what was filled.

    ``assets[*].sha256`` is the provider's STEP model identity (:func:`library_state.semantic_step_hash`,
    the port of the host's StepSemanticIdentity). A component body without ``model_sha256`` takes the
    hash of the asset its ``model_path`` names, or of the only asset when the bundle has one. Hashes
    that are present are left alone (the host checks them).
    """
    filled: list[dict] = []
    by_path: dict[str, str] = {}
    for asset in bundle.get("assets") or []:
        if not isinstance(asset, dict) or not asset.get("path"):
            continue
        relative = PurePosixPath(str(asset["path"]).replace("\\", "/"))
        local = root / relative
        if not local.is_file():
            continue
        if not asset.get("sha256"):
            asset["sha256"] = library_state.semantic_step_hash(local.read_bytes())
            filled.append({"asset": str(relative), "field": "sha256", "value": asset["sha256"]})
            if not asset.get("kind") and relative.suffix.lower() in STEP_SUFFIXES:
                asset["kind"] = "step"
        semantic = str(asset["sha256"]).split(":")[-1].lower()
        by_path[str(relative)] = semantic
        by_path.setdefault(relative.name, semantic)
    only = next(iter(set(by_path.values()))) if len(set(by_path.values())) == 1 else None
    for resource in bundle.get("resources") or []:
        spec = resource.get("spec") if isinstance(resource, dict) else None
        for primitive in (spec.get("primitives") or []) if isinstance(spec, dict) else []:
            if not isinstance(primitive, dict) or primitive.get("kind") != "component-body" or primitive.get("model_sha256"):
                continue
            named = str(primitive.get("model_path") or "").replace("\\", "/")
            semantic = (by_path.get(named) or by_path.get(PurePosixPath(named).name)) if named else only
            if semantic:
                primitive["model_sha256"] = semantic
                filled.append({"resource": resource.get("name"), "field": "model_sha256", "value": semantic})
    return filled


def fill_transport_hints(bundle: dict, native_directory: str) -> int:
    """Point each component body without a ``model_path`` at its staged model (in place); return how many.

    The short form leaves the host-local ``model_path`` out. The host needs it to load the model, and
    :func:`stage_assets` put the model at ``native_directory`` + ``assets[*].path``. The body is matched
    by ``model_sha256`` (or takes the only asset). Not part of the content hash; values present stay.
    """
    by_semantic: dict[str, str] = {}
    for asset in bundle.get("assets") or []:
        if not isinstance(asset, dict) or not asset.get("path"):
            continue
        relative = PurePosixPath(str(asset["path"]).replace("\\", "/"))
        semantic = str(asset.get("sha256") or "").split(":")[-1].lower()
        by_semantic[semantic] = ntpath.join(native_directory, *relative.parts)
    only = next(iter(by_semantic.values())) if len(by_semantic) == 1 else None
    filled = 0
    for resource in bundle.get("resources") or []:
        spec = resource.get("spec") if isinstance(resource, dict) else None
        for primitive in (spec.get("primitives") or []) if isinstance(spec, dict) else []:
            if not isinstance(primitive, dict) or primitive.get("kind") != "component-body" or primitive.get("model_path"):
                continue
            semantic = str(primitive.get("model_sha256") or "").split(":")[-1].lower()
            target = by_semantic.get(semantic) if semantic else only
            if target:
                primitive["model_path"] = target
                filled += 1
    return filled


def normalize_assets(bridge, bundle: dict, native_directory: str) -> list[dict]:
    """Swap each staged STEP asset for Altium's own re-export of it (in place); return what changed.

    Altium re-exports an embedded STEP through its own writer, so a vendor file's identity differs from the
    identity the library reports after apply, and the first apply ends in LIBRARY_STATE_DRIFT_REMAINS.
    ``library.model.normalize`` lets Altium import and export the staged file until the identity is stable and
    writes the result as ``<identity>.step`` into ``native_directory``. The asset entry and every component body
    that named the old identity or file then point at that file. Altium's copy normalizes to itself, so an asset
    that already is Altium's copy is left alone; the local files are never rewritten.
    """
    changed: list[dict] = []
    for asset in bundle.get("assets") or []:
        if not isinstance(asset, dict) or not asset.get("path"):
            continue
        relative = PurePosixPath(str(asset["path"]).replace("\\", "/"))
        if (asset.get("kind") or "step") != "step" or relative.suffix.lower() not in STEP_SUFFIXES:
            continue
        reply = bridge.call("library.model.normalize", {"path": ntpath.join(native_directory, *relative.parts),
                                                        "output_directory": native_directory})
        result = reply.get("result", reply) if isinstance(reply, dict) else {}
        after = str(result.get("semantic_sha256") or "").lower()
        before = str(asset.get("sha256") or "").split(":")[-1].lower()
        # Only when Altium's copy differs from the file itself; a wrong declared hash stays for the host to refuse.
        if not result.get("changed") or len(after) != 64 or after == before \
                or before != str(result.get("source_semantic_sha256") or "").lower():
            continue
        target = ntpath.basename(str(result["normalized_path"]))
        old_names = {str(relative), relative.name}
        asset.update({"path": target, "sha256": after})
        if "raw_sha256" in asset:
            asset["raw_sha256"] = result.get("normalized_sha256")
        bodies = 0
        for resource in bundle.get("resources") or []:
            spec = resource.get("spec") if isinstance(resource, dict) else None
            for primitive in (spec.get("primitives") or []) if isinstance(spec, dict) else []:
                if not isinstance(primitive, dict) or primitive.get("kind") != "component-body":
                    continue
                named = str(primitive.get("model_path") or "").replace("\\", "/")
                if str(primitive.get("model_sha256") or "").split(":")[-1].lower() != before and named not in old_names \
                        and PurePosixPath(named).name not in old_names:
                    continue
                primitive["model_sha256"] = after
                if primitive.get("model_path"):
                    primitive["model_path"] = target
                if "model_asset_sha256" in primitive:
                    primitive["model_asset_sha256"] = result.get("normalized_sha256")
                bodies += 1
        changed.append({"asset": str(relative), "path": target, "before": before, "after": after, "bodies": bodies,
                        "rounds": result.get("rounds"), "cache_hit": result.get("cache_hit")})
    return changed


def new_library(stager: "Stager", local: Path, *, template: str | None = None, overwrite: bool = False) -> dict:
    """Create an empty SchLib or PcbLib in the local file's host slot (native API) and download it.

    A SchLib is made by Altium itself; a PcbLib needs ``template`` (the host path of a native
    PcbLib that library.initialize copies and clears).
    """
    suffix = local.suffix.lower()
    if suffix not in (".schlib", ".pcblib"):
        raise InputError("LIBRARY_TYPE_UNSUPPORTED", f"etch new makes a .SchLib or .PcbLib, not {local.name}")
    if suffix == ".pcblib" and not template:
        raise InputError("TEMPLATE_REQUIRED", "a new PcbLib needs --template <host path of a native PcbLib to copy and clear>; a new SchLib needs none")
    # A host path (C:\\... on a Mac/Linux client) names the library on the host: it is created there and nothing is
    # written on this machine (a local download would be a file literally named after the host path).
    on_host = is_host_path(str(local))
    if not on_host and local.exists() and not overwrite:
        raise InputError("FILE_EXISTS", f"{local} exists; pass --overwrite to replace it with an empty library")
    native = str(local) if on_host else slot_path(stager.settings, local)
    if not overwrite and stager.remote_sha256(native) is not None:
        raise InputError("HOST_SLOT_OCCUPIED", f"the host slot {native} already holds a library (etch fetch downloads it); "
                         "pass --overwrite to replace it with an empty library")
    result = stager.bridge.initialize_library(native, template, overwrite=overwrite)
    digest = str(result.get("sha256") or stager.remote_sha256(native) or "").lower()
    if not digest:
        raise ValueError(f"the host did not report the new library {native}")
    if not on_host:             # a host path stays on the host: no local copy, no slot manifest entry
        if os.path.normcase(os.path.abspath(str(local.expanduser()))) != os.path.normcase(native):
            local.parent.mkdir(parents=True, exist_ok=True)
            stager.bridge.download_artifact(native, digest, local)
        stager.manifest.set(native, digest, local)
    return {"library": str(local), "host_path": native, "library_kind": result.get("library_kind"),
            "sha256": digest, "template": result.get("template"), "removed_component_count": result.get("removed_component_count"),
            # AD26 keeps one default symbol in a new SchLib; the first `etch apply` that creates a symbol removes it.
            "placeholder_component": result.get("placeholder_component")}


def _trusted_assets_gone(stager: Stager, trusted: list[tuple[Path, str, str]]) -> bool:
    """True when the host no longer holds a model the slot manifest trusts.

    One batch hash request covers them all; an older host without batch routes gets one probe per
    host folder, which catches the case that matters (a deleted scratch folder)."""
    remote = stager.remote_sha256_many([native for _, native, _ in trusted])
    if remote is not None:
        return any(remote.get(native) != digest for _, native, digest in trusted)
    first: dict[str, tuple[Path, str, str]] = {}
    for item in trusted:
        first.setdefault(ntpath.dirname(item[1]).lower(), item)
    return any(stager.remote_sha256(native) != digest for _, native, digest in first.values())


def stage_assets(stager: Stager, bundle: dict, root: Path, native_directory: str) -> dict:
    """Stage the bundle's model assets; files the slot manifest already trusts are skipped.

    The rest are hash-probed and uploaded concurrently (a new slot sends every model); the
    trust decision and the manifest update stay on this thread.
    """
    items = []
    for asset in bundle.get("assets") or []:
        if not isinstance(asset, dict) or not asset.get("path"):
            continue
        relative = PurePosixPath(str(asset["path"]).replace("\\", "/"))
        if relative.is_absolute() or ".." in relative.parts:
            raise ValueError(f"model asset path must be relative and inside its root: {asset['path']}")
        local = root / relative
        from .etch_mcp_catalog import confine_local_file
        confine_local_file(local, f"assets[{len(items)}].path")
        stager._require_content(local)
        items.append((local, ntpath.join(native_directory, *relative.parts), sha256_file(local)))
    pending = [item for item in items if stager.slot_reset or stager.manifest.get(item[1]) != item[2]]
    trusted = [item for item in items if item not in pending]
    if trusted and _trusted_assets_gone(stager, trusted):
        # MODEL-CACHE-STALE: the host folder was deleted after the manifest recorded it; trust nothing.
        stager.slot_reset = True
        pending = items

    def probe_and_upload(item: tuple[Path, str, str]) -> tuple[Path, str, str, str | None, bool]:
        local, native, digest = item
        remote = stager.remote_sha256(native)
        if remote != digest:
            stager.bridge.upload_artifact(local, native, overwrite=remote is not None, expected_current_sha256=remote)
        return local, native, digest, remote, remote != digest

    if len(pending) > 1:
        with ThreadPoolExecutor(max_workers=DOWNLOAD_WORKERS) as pool:
            results = list(pool.map(probe_and_upload, pending))
    else:
        results = [probe_and_upload(item) for item in pending]
    uploaded = 0
    for local, native, digest, remote, sent in results:
        if remote is None and stager.manifest.get(native) is not None:
            stager.slot_reset = True
        if sent:
            uploaded += 1
            stager.uploaded_bytes += local.stat().st_size
    stager.manifest.set_many([(native, digest, local) for local, native, digest, _, _ in results])
    return {"asset_count": len(items), "assets_uploaded": uploaded, "native_asset_directory": native_directory}


_PROJECT_SKIP_DIRS = ("history", "__previews", ".git", ".etch-check", ".etch-outputs", "etch-render")
_PROJECT_SKIP_PREFIXES = ("project logs for", "project outputs for")
_PROJECT_MAX_BYTES = 1 << 30

#: Library documents a project can depend on: Altium resolves symbols, footprints and models from
#: project libraries and from the files on the project's library search paths.
LIBRARY_SUFFIXES = (".schlib", ".pcblib", ".intlib", ".libpkg", ".dblib", ".svndblib", ".dblink", ".pvlib", ".pcb3dlib")


class ProjectDependencyError(ValueError):
    """A library the project depends on cannot be staged with it (outside the repo or missing locally).

    Raised before anything is uploaded, so a check never silently compiles without the library.
    """

    def __init__(self, path: str, source: str, reason: str):
        self.path, self.source, self.reason = path, source, reason
        detail = {"outside-repo": "is outside the project's repository, so its host slot cannot keep the project's relative "
                                  "reference; move it into the repository or reference it from there",
                  "outside-project": "is outside the folder of this project, which is not in a git repository, so it "
                                     "cannot be staged with the project; copy it into the project folder (or put the "
                                     "project in a git repository that also holds the library)",
                  "missing": "is missing locally; restore it (or `git lfs pull` it) or remove the reference from the project",
                  "not-a-folder": "is not a folder; fix the project's library search path"}.get(reason, reason)
        super().__init__(f"project library dependency {path} (project {source}) {detail}")


@dataclass(frozen=True)
class ProjectDependency:
    """One library reference read from a project file (``[DocumentN]`` library or ``[SearchPathN]``)."""
    source: str                  # section name, e.g. "Document19" or "SearchPath1"
    kind: str                    # "library" | "search-path"
    reference: str               # the value as written in the project file
    include_subfolders: bool = False


def _project_sections(project_file: Path) -> list[tuple[str, dict[str, str]]]:
    """Read-only INI parse of a text project file (PrjPcb/LibPkg): ``[(section, {lower key: value})]``."""
    raw = project_file.read_bytes()
    try:
        text = raw.decode("utf-8-sig")
    except UnicodeDecodeError:
        text = raw.decode("cp1252", errors="replace")
    sections: list[tuple[str, dict[str, str]]] = []
    for line in text.splitlines():
        line = line.strip()
        if line.startswith("[") and line.endswith("]"):
            sections.append((line[1:-1].strip(), {}))
        elif "=" in line and sections:
            key, value = line.split("=", 1)
            sections[-1][1].setdefault(key.strip().lower(), value.strip())
    return sections


def project_dependencies(project_file: Path) -> list[ProjectDependency]:
    """Library dependencies a .PrjPcb (or .LibPkg) declares, read without modifying the file.

    Covers ``[DocumentN]`` entries whose ``DocumentPath`` is a library (relative references such
    as ``..\\Libs\\Parts.PcbLib`` included) and ``[SearchPathN]`` library search paths
    (``Path=`` folder or folder\\mask, ``IncludeSubFolders=``).
    """
    found: list[ProjectDependency] = []
    for section, values in _project_sections(project_file):
        name = section.lower()
        if re.fullmatch(r"document\d+", name):
            reference = values.get("documentpath", "")
            if reference and PurePosixPath(reference.replace("\\", "/")).suffix.lower() in LIBRARY_SUFFIXES:
                found.append(ProjectDependency(section, "library", reference))
        elif re.fullmatch(r"searchpath\d+", name) and values.get("path"):
            found.append(ProjectDependency(section, "search-path", values["path"],
                                           values.get("includesubfolders", "0").strip().lower() in {"1", "true", "t"}))
    return found


def _resolve_reference(base: Path, reference: str) -> Path | None:
    """Local path of a project reference relative to ``base``; None for a Windows-absolute/UNC path."""
    value = reference.strip().strip('"')
    if _NATIVE_PATH.match(value) or value.startswith("\\\\"):
        return None
    candidate = Path(value) if value.startswith("/") else base / Path(*value.replace("\\", "/").split("/"))
    candidate = Path(os.path.normpath(candidate))
    # Project files are written on Windows (case-insensitive): take each component's on-disk spelling,
    # so the host slot keeps the real file name on case-sensitive and case-insensitive Macs alike.
    current = Path(candidate.anchor)
    for part in candidate.parts[1:]:
        exact = current / part
        if current.is_dir():
            names = {child.name: child for child in current.iterdir()}
            exact = names.get(part) or next((child for name, child in names.items() if name.lower() == part.lower()), exact)
        current = exact
    return current


def _inside(path: Path, root: Path | None) -> bool:
    if root is None:
        return False
    try:
        path.resolve().relative_to(root.resolve())
        return True
    except ValueError:
        return False


def plan_project_dependencies(project: Path, *, missing: list[str] | None = None) -> list[Path]:
    """Local library files the project needs staged beside it (sorted, de-duplicated).

    Each must exist locally and sit inside the project's repository, so it can be staged to its own
    repo-relative host slot and the project's relative references still resolve on the host. A
    ``.LibPkg`` dependency brings its own library documents. Raises :class:`ProjectDependencyError`
    naming the first offending file; reads files only. With a ``missing`` list (read-only callers
    such as ``etch export``) a library missing locally is appended there instead of raising.
    """
    project = project.expanduser().resolve()
    root = repo_root(project)
    # Outside git the project folder is the slot anchor: only libraries inside it keep their relative path.
    outside = "outside-repo" if root is not None else "outside-project"
    root = root or project.parent
    found: dict[str, Path] = {}
    queue: list[tuple[Path, ProjectDependency]] = [(project, dependency) for dependency in project_dependencies(project)]
    seen_packages: set[str] = set()
    while queue:
        owner, dependency = queue.pop(0)
        source = f"{owner.name} [{dependency.source}]"
        target = _resolve_reference(owner.parent, dependency.reference)
        if target is None or not _inside(target, root):
            raise ProjectDependencyError(dependency.reference if target is None else str(target), source, outside)
        if dependency.kind == "library":
            if not target.is_file():
                if missing is not None:
                    missing.append(f"{target} ({source})")
                    continue
                raise ProjectDependencyError(str(target), source, "missing")
            libraries = [target]
        else:
            mask = "*"
            if any(token in target.name for token in "*?"):
                target, mask = target.parent, target.name
            if not target.exists():
                if missing is not None:
                    missing.append(f"{target} ({source})")
                    continue
                raise ProjectDependencyError(str(target), source, "missing")
            if not target.is_dir():
                raise ProjectDependencyError(str(target), source, "not-a-folder")
            matches_ = target.rglob(mask) if dependency.include_subfolders else target.glob(mask)
            libraries = sorted(path for path in matches_ if path.is_file() and not path.name.startswith(".")
                               and path.suffix.lower() in LIBRARY_SUFFIXES
                               and not any(part.lower() in _PROJECT_SKIP_DIRS for part in path.relative_to(target).parts[:-1]))
        for library in libraries:
            library = library.resolve()
            Stager._require_content(library)
            found.setdefault(str(library).lower(), library)
            if library.suffix.lower() == ".libpkg" and str(library).lower() not in seen_packages:
                seen_packages.add(str(library).lower())
                queue.extend((library, item) for item in project_dependencies(library) if item.kind == "library")
    total = sum(path.stat().st_size for path in found.values())
    if total > _PROJECT_MAX_BYTES:
        raise ValueError(f"{project.name} depends on more than 1 GiB of libraries; stage fewer search paths")
    return sorted(found.values(), key=lambda path: str(path).lower())


class StagingDocumentMissing(ValueError):
    """Design sources the project file lists would not reach the host slot (missing locally, outside the
    project folder or in a skipped folder). Raised before any upload so an export never silently
    runs on a partial project."""

    code = "STAGING_DOCUMENT_MISSING"

    def __init__(self, project: Path, missing: list[str]):
        self.project, self.missing = project, missing
        super().__init__(f"{len(missing)} document(s) listed in {project.name} would not be staged: "
                         f"{', '.join(missing[:12])}{' ...' if len(missing) > 12 else ''}; restore them or move them "
                         "into the project folder")


# Design sources a project's state is read from. Other listed documents (outputs, BomDoc, PCBDwf,
# OutJob, generated files) are often absent in real projects and Altium tolerates that.
_SOURCE_DOCUMENT_SUFFIXES = (".schdoc", ".pcbdoc", ".harness")


def missing_project_documents(project: Path, staged: set[str]) -> list[str]:
    """``[DocumentN]`` design sources (SchDoc/PcbDoc/Harness) of ``project`` not in ``staged`` (lower-cased local paths)."""
    missing = []
    for section, values in _project_sections(project):
        reference = values.get("documentpath", "")
        if not re.fullmatch(r"document\d+", section.lower()) or not reference \
                or not reference.lower().endswith(_SOURCE_DOCUMENT_SUFFIXES):
            continue
        target = _resolve_reference(project.parent, reference)
        if target is None or str(target.resolve()).lower() not in staged:
            missing.append(reference)
    return missing


def project_upload_plan(project: Path, *, missing: list[str] | None = None,
                        dependencies: list[Path] | None = None) -> tuple[list[Path], list[Path], list[Path]]:
    """Exactly the files :func:`stage_project` uploads: ``(folder files, external library dependencies,
    model assets of the external libraries)``. The folder files skip History/, __Previews/, Project
    Logs/Outputs folders and dotfiles; the project file comes first. Anything keyed on "what the host
    read" (the export cache, ``etch snapshot``) hashes this list, so a staged file can never change
    without changing the key."""
    project = project.expanduser().resolve()
    root = project.parent
    if dependencies is None:
        dependencies = plan_project_dependencies(project, missing=missing)
    files, total = [], 0
    for path in sorted(root.rglob("*")):
        if not path.is_file() or path.name.startswith("."):
            continue
        parts = [part.lower() for part in path.relative_to(root).parts[:-1]]
        if any(part in _PROJECT_SKIP_DIRS or part.startswith(_PROJECT_SKIP_PREFIXES) for part in parts):
            continue
        total += path.stat().st_size
        if total > _PROJECT_MAX_BYTES:
            raise ValueError(f"{root} holds more than 1 GiB of project files; stage a smaller folder")
        files.append(path)
    files.sort(key=lambda path: path != project)
    in_folder = {str(path).lower() for path in files}
    external = [path for path in dependencies if str(path).lower() not in in_folder]
    assets = [path for library in external for path in library_asset_files(library)]
    return files, external, assets


def library_asset_files(library: Path) -> list[Path]:
    """The ``<stem>.assets`` model files staged with an external library (dotfiles skipped)."""
    asset_root = library.parent / f"{library.stem}.assets"
    if not asset_root.is_dir():
        return []
    return [path for path in sorted(asset_root.rglob("*")) if path.is_file() and not path.name.startswith(".")]


def stage_project(stager: Stager, project: Path, *, allow_missing_libraries: bool = False,
                  probe_all: bool = False, report_host_changes: bool = False) -> dict:
    """Stage a project folder (the .PrjPcb's directory) into its stable host slot.

    Skips History/, __Previews/, Project Logs/Outputs folders and dotfiles; each file is
    hash-probed and uploaded only when it differs, so re-checks re-send only edits.

    Library dependencies the project file declares (library documents, also outside the project
    folder, and library search paths) are staged into their own repo-relative slots with the same
    hashing and skip-if-unchanged rules, plus each library's ``<stem>.assets`` model folder. A
    dependency outside the repository or missing locally stops staging before any upload.

    ``probe_all`` hash-probes every file on the host even when the slot manifest says it is unchanged
    (a host-side edit can then never hide behind a local hash). ``report_host_changes`` leaves a file
    that changed on the host untouched and lists it in ``host_changed`` (with both hashes) instead of
    raising :class:`SlotConflict`. ``pushed`` maps every staged local file to the sha256 that was
    compared with (and, when different, uploaded to) the host.
    """
    project = project.expanduser().resolve()
    root = project.parent
    missing_libraries: list[str] | None = [] if allow_missing_libraries else None
    dependencies = plan_project_dependencies(project, missing=missing_libraries)
    files, external, _assets = project_upload_plan(project, dependencies=dependencies)
    for library in missing_libraries or []:
        stager.log(f"WARNING: project library {library} is missing locally; staged without it")
    # The project file is always probed: if the host lost it, the whole slot is re-verified.
    # A file edited on the host since the last sync (e.g. a hand-edited sheet) is never
    # overwritten from the Mac: staging stops and asks for `etch project pull` first.
    in_folder = {str(path).lower() for path in files}
    missing = missing_project_documents(project, in_folder | {str(path).lower() for path in external})
    if missing:
        raise StagingDocumentMissing(project, missing)
    repository = repo_root(project) or root
    uploaded, host_changed, dependencies_uploaded = 0, [], 0
    pushed: dict[str, str] = {}
    changed_rows: list[dict] = []
    for path in [*files, *external]:
        native = slot_path(stager.settings, path)
        digest = sha256_file(path)
        if not probe_all and path != project and not stager.slot_reset and stager.manifest.get(native) == digest:
            pushed[str(path)] = digest
            continue                      # unchanged locally since the last sync; any host edit stays
        relative = str(path.relative_to(root if str(path).lower() in in_folder else repository))
        try:
            staged_file = stager.push_library(path, native)
            pushed[str(path)] = staged_file.sha256
            sent = int(staged_file.uploaded)
            uploaded += sent
            dependencies_uploaded += sent if str(path).lower() not in in_folder else 0
        except SlotConflict as exc:
            pushed[str(path)] = getattr(exc, "local", digest)   # compared with the host, left unsent
            host_changed.append(relative)
            changed_rows.append({"path": relative.replace("\\", "/"), "host_sha256": getattr(exc, "remote", None),
                                 "local_sha256": getattr(exc, "local", digest)})
    assets_uploaded = 0
    for library in external:
        asset_root = library.parent / f"{library.stem}.assets"
        assets = [{"path": path.relative_to(asset_root).as_posix()} for path in library_asset_files(library)]
        if not assets:
            continue
        native_assets = native_asset_directory(slot_path(stager.settings, library))
        assets_uploaded += stage_assets(stager, {"assets": assets}, asset_root, native_assets)["assets_uploaded"]
    if host_changed and not report_host_changes:
        raise SlotConflict(f"{len(host_changed)} project file(s) changed on the host since the last sync: "
                           f"{', '.join(host_changed[:8])}. Keep the edits: `etch project pull` (then `etch sheets keep <page>` "
                           "for a managed sheet); discard them: `etch sheets restore <page>` (or --overwrite-host)")
    if dependencies:
        stager.log(f"etch: staged {len(dependencies)} project library dependenc{'y' if len(dependencies) == 1 else 'ies'} "
                   f"({dependencies_uploaded} uploaded, {assets_uploaded} model asset(s) uploaded)")
    return {"project": slot_path(stager.settings, project), "directory": ntpath.dirname(slot_path(stager.settings, project)),
            "files": len(files), "uploaded": uploaded,
            "dependencies": [slot_path(stager.settings, path) for path in dependencies],
            "dependencies_uploaded": dependencies_uploaded, "dependency_assets_uploaded": assets_uploaded,
            "pushed": pushed, "host_changed": changed_rows}


# --------------------------------------------------------------------------- plan summary

def _effective_action(operation: dict) -> str:
    if operation.get("from_address"):
        return "move"
    return "create" if operation.get("before_hash") is None else "update"


def summarize_plan(plan: dict) -> dict:
    """Split a ``library.state.plan`` result into changes, risk rows and hard blockers.

    ``counts`` tallies rows by action, except that a row the server holds for electrical-risk approval counts as
    ``electrical-risk`` (not ``blocked``), so ``counts["blocked"]`` always equals the hard-blocker count.

    ``approvals`` are the exact ``{address, risk, before_hash, after_hash}``
    tuples the server asked for on rows it blocked for electrical risk; they
    are hash-bound, so passing them inline to ``library.converge`` fails closed
    if either side changes in between.
    """
    operations = [value for value in plan.get("operations") or [] if isinstance(value, dict)]
    changes: list[dict] = []
    risks: list[dict] = []
    hard_blockers: list[dict] = []
    approvals: list[dict] = []
    seen: set[tuple] = set()
    counts: Counter[str] = Counter()
    for operation in operations:
        action = operation.get("action")
        required = [node for node in operation.get("required_approvals") or [] if isinstance(node, dict)]
        # The server marks a row held for electrical-risk approval "blocked". Daily apply approves it, so it
        # is tallied as "electrical-risk"; "blocked" in counts means a hard blocker only (= blocker_count).
        counts["electrical-risk" if action == "blocked" and required else str(action)] += 1
        if action == "blocked" and required:
            risks.append(operation)
            for node in required:
                row = {"address": node.get("address"), "risk": node.get("risk"),
                       "before_hash": node.get("before_hash"), "after_hash": node.get("after_hash")}
                key = tuple(row.values())
                if key not in seen:
                    seen.add(key)
                    approvals.append(row)
        elif action in ("blocked", "conflict"):
            hard_blockers.append(operation)
        elif action in CHANGE_ACTIONS:
            changes.append(operation)
    return {"changes": changes, "risks": risks, "hard_blockers": hard_blockers, "approvals": approvals,
            "counts": dict(counts), "operation_count": len(operations),
            "unchanged": counts.get("no-op", 0) + counts.get("preserve", 0),
            "cache_hit": plan.get("cache_hit"), "plan_hash": plan.get("plan_hash")}


_MARK = {"create": "+", "update": "~", "move": ">", "delete": "-", "state-update": "="}


def _short(value: Any) -> str:
    text = str(value) if value is not None else "-"
    return text.removeprefix("sha256:")[:10] if text != "-" else text


_CHANGE_LIMIT = 6


def _readable_value(name: str, value: Any, schematic: bool) -> tuple[str, Any]:
    """(field name, value) for display: ``x_internal: 314961`` -> ``x: "0.8mm"``, ``at_nm`` -> mm, ``*_udeg`` -> degrees."""
    from decimal import Decimal
    from .library_form import coords_to_length

    def convert(item: Any, scale: Any) -> Any:
        if isinstance(item, list):
            return [convert(part, scale) for part in item]
        if not isinstance(item, int) or isinstance(item, bool):
            return item
        return scale(item)

    def trim(number: Decimal) -> str:
        text = format(number.normalize(), "f")
        return text.rstrip("0").rstrip(".") if "." in text else text

    if name.endswith("_internal"):
        return name[:-9], convert(value, lambda item: coords_to_length(item, "mil" if schematic else "mm"))
    if name.endswith("_nm"):
        return name[:-3], convert(value, lambda item: trim(Decimal(item) / 1_000_000) + "mm")
    if name.endswith("_udeg"):
        return name[:-5], convert(value, lambda item: trim(Decimal(item) / 1_000_000) + "deg")
    return name, value


_MISSING = object()
_POSITION_FIELDS = {"x", "y", "x1", "y1", "x2", "y2", "at", "location"}


def _change_parts(path: Any) -> list[str]:
    """``$/primitives/7/shape`` -> ``["primitives", "7", "shape"]`` (RFC 6901 escapes undone)."""
    text = str(path).removeprefix("$").strip("/")
    return [part.replace("~1", "/").replace("~0", "~") for part in text.split("/")] if text else []


def _show(value: Any) -> str:
    if value is _MISSING:
        return "default"
    if isinstance(value, (dict, list)) and len(json.dumps(value)) > 60:
        return "{…}" if isinstance(value, dict) else "[…]"
    return json.dumps(value, ensure_ascii=False)


def _field_row(parts: list[str], before: Any, after: Any, schematic: bool) -> str:
    if not parts:   # a whole-document change (path "$"), e.g. a symbol the host created
        return f"(whole): {_show(before)} -> {_show(after)}"
    index = next((position for position in range(len(parts) - 1, -1, -1) if not parts[position].isdigit()), len(parts) - 1)
    name, before = _readable_value(parts[index], before, schematic)
    _name, after = _readable_value(parts[index], after, schematic)
    return "/".join(parts[:index] + [name] + parts[index + 1:]) + f": {_show(before)} -> {_show(after)}"


def _primitive_label(primitive: dict) -> str:
    """``pad 1``, ``parameter Value``, or the kind plus its position (short form values)."""
    kind = str(primitive.get("kind") or "primitive")
    for field in ("designator", "name"):
        if primitive.get(field) not in (None, ""):
            return f"{kind} {primitive[field]}"
    if isinstance(primitive.get("at"), list):
        return f"{kind} at ({', '.join(str(value) for value in primitive['at'])})"
    for x, y in (("x", "y"), ("x1", "y1"), ("location_x", "location_y")):
        if x in primitive and y in primitive:
            return f"{kind} at ({primitive[x]}, {primitive[y]})"
    return kind


def _step(node: Any, part: str) -> Any:
    if isinstance(node, dict):
        return node.get(part, _MISSING)
    if isinstance(node, list) and part.isdigit() and int(part) < len(node):
        return node[int(part)]
    return _MISSING


def _undo_change(before_root: dict, after_root: dict, parts: list[str], change: dict) -> bool:
    """Set ``before_root`` at the change path to the old value; False when ``after_root`` disagrees with the row."""
    if not parts:
        return False
    old, new = before_root, after_root
    for part in parts[:-1]:
        old, new = _step(old, part), _step(new, part)
        if old is _MISSING or new is _MISSING:
            return False
    current = _step(new, parts[-1])
    if (None if current is _MISSING else current) != change.get("after"):
        return False
    value = change.get("before")
    if isinstance(old, dict):
        if value is None:
            old.pop(parts[-1], None)
        else:
            old[parts[-1]] = json.loads(json.dumps(value))
        return True
    if isinstance(old, list) and parts[-1].isdigit() and int(parts[-1]) < len(old):
        old[int(parts[-1])] = json.loads(json.dumps(value))
        return True
    return False


def _match_primitives(old: list[dict], new: list[dict]) -> tuple[list[tuple[dict, dict]], list[dict], list[dict]]:
    """Pair primitives by content, then by kind + designator/name, then by kind with the fewest differing fields.

    The plan compares the canonically sorted primitive lists by position, so one edit can shift many rows; pairing
    by identity shows the edit itself.  Returns (changed pairs, added, removed)."""
    left, right = list(range(len(old))), list(range(len(new)))
    buckets: dict[str, list[int]] = {}
    for i in left:
        buckets.setdefault(json.dumps(old[i], sort_keys=True), []).append(i)
    for j in list(right):
        bucket = buckets.get(json.dumps(new[j], sort_keys=True))
        if bucket:
            left.remove(bucket.pop(0)); right.remove(j)

    def ident(primitive: dict) -> tuple | None:
        for field in ("designator", "name"):
            if primitive.get(field) not in (None, ""):
                return primitive.get("kind"), field, str(primitive[field])
        return None

    pairs: list[tuple[dict, dict]] = []
    for j in list(right):
        key = ident(new[j])
        i = next((i for i in left if key is not None and ident(old[i]) == key), None)
        if i is not None:
            left.remove(i); right.remove(j); pairs.append((old[i], new[j]))
    for j in list(right):
        candidates = [i for i in left if old[i].get("kind") == new[j].get("kind")]
        if candidates:
            i = min(candidates, key=lambda i: sum(old[i].get(k, _MISSING) != new[j].get(k, _MISSING)
                                                  for k in set(old[i]) | set(new[j])))
            left.remove(i); right.remove(j); pairs.append((old[i], new[j]))
    return pairs, [new[j] for j in right], [old[i] for i in left]


def _matched_primitive_rows(changes: list[dict], spec: Any, lib: str) -> list[str] | None:
    """Field rows per primitive, rebuilt from the desired spec plus the plan's old values (None if they disagree)."""
    if not isinstance(spec, dict) or not isinstance(spec.get("primitives"), list):
        return None
    try:
        spec = {**spec, "primitives": [library_form.expand_primitive(dict(primitive), lib) if isinstance(primitive, dict)
                                       else primitive for primitive in spec["primitives"]]}
        after = library_state._normalize(spec)
        before = json.loads(json.dumps(after))
        if not all(_undo_change(before, after, _change_parts(change["path"]), change) for change in changes):
            return None
        old, new = before.get("primitives"), after.get("primitives")
        if not (isinstance(old, list) and isinstance(new, list) and all(isinstance(p, dict) for p in old + new)):
            return None
        pairs, added, removed = _match_primitives(old, new)
        rows = []
        for was, now in pairs:
            short_was, short_now = library_form.compact_primitive(was, lib), library_form.compact_primitive(now, lib)
            label = _primitive_label(short_now)
            rows += [f"{label}: {key}: {_show(short_was.get(key, _MISSING))} -> {_show(short_now.get(key, _MISSING))}"
                     for key in sorted(set(short_was) | set(short_now))
                     if short_was.get(key, _MISSING) != short_now.get(key, _MISSING)]
        rows += [f"{_primitive_label(library_form.compact_primitive(p, lib))}: added" for p in added]
        rows += [f"{_primitive_label(library_form.compact_primitive(p, lib))}: removed" for p in removed]
        return rows
    except (TypeError, ValueError, KeyError, AttributeError):
        return None


def _positional_primitive_rows(changes: list[dict], schematic: bool) -> tuple[list[str], int]:
    """Without the desired spec: rows per sorted position, with pure re-sort rows counted instead of listed."""
    groups: dict[int, dict[str, tuple[Any, Any]]] = {}
    for change in changes:
        parts = _change_parts(change["path"])
        groups.setdefault(int(parts[1]), {})["/".join(parts[2:])] = (change.get("before"), change.get("after"))
    designators = [fields["designator"] for fields in groups.values() if "designator" in fields]
    resorted = bool(designators) and Counter(str(b) for b, _a in designators) == Counter(str(a) for _b, a in designators)
    rows: list[str] = []
    shifted = 0
    for index in sorted(groups):
        fields = dict(groups[index])
        layers = [fields.get(name) for name in ("shape", "top_shape", "mid_shape", "bottom_shape")]
        if layers[0] is not None and all(value == layers[0] for value in layers):
            for name in ("top_shape", "mid_shape", "bottom_shape"):
                fields.pop(name)
        if resorted and "designator" in fields:
            # A re-sorted position compares two different primitives: only a non-position field can be the edit.
            label = f"{'pin' if schematic else 'pad'} {fields.pop('designator')[1]}"
            real = {name: value for name, value in fields.items()
                    if _readable_value(name.split("/")[0], None, schematic)[0] not in _POSITION_FIELDS}
            if not real:
                shifted += 1
            for name, (before, after) in sorted(real.items()):
                rows.append(f"{label}: " + _field_row(name.split("/"), before, after, schematic))
            continue
        for name, (before, after) in sorted(fields.items()):
            rows.append(_field_row(["primitives", str(index)] + name.split("/"), before, after, schematic))
    return rows, shifted


def readable_changes(operation: dict, spec: dict | None = None, limit: int = _CHANGE_LIMIT) -> list[str]:
    """A plan operation's field changes in the short readable spelling (display only; the plan stays as hashed).

    ``spec`` is the operation's desired spec (any accepted form) when the desired file is at hand: primitives are
    then paired by identity, so ``pad 1: shape: "rectangular" -> "rounded"`` shows instead of the positional rows
    the canonical primitive sort produces."""
    schematic = str(operation.get("address") or "").lower().startswith(("schlib", "schdoc", "schematic"))
    changes = [change for change in operation.get("property_changes") or []
               if isinstance(change, dict) and "path" in change]
    primitive = [change for change in changes if _change_parts(change["path"])[:1] == ["primitives"]]
    rows = [_field_row(_change_parts(change["path"]), change.get("before"), change.get("after"), schematic)
            for change in changes if change not in primitive]
    shifted = 0
    if primitive:
        matched = _matched_primitive_rows(primitive, spec, "SchLib" if schematic else "PcbLib") if spec is not None else None
        if matched is None:
            if all(len(parts) > 2 and parts[1].isdigit() for parts in (_change_parts(c["path"]) for c in primitive)):
                matched, shifted = _positional_primitive_rows(primitive, schematic)
            else:
                matched = [_field_row(_change_parts(change["path"]), change.get("before"), change.get("after"), schematic)
                           for change in primitive]
        rows += matched
    if len(rows) > limit:
        rows = rows[:limit] + [f"... {len(rows) - limit} more change(s) (--json for all)"]
    if shifted:
        rows.append(f"{shifted} primitive(s) reordered (sorted position only)")
    return rows


def desired_specs(path: str | None) -> dict[str, dict]:
    """``address -> spec`` of a local desired library file, for the plan display only ({} if it is not at hand)."""
    try:
        if not path or not is_local_file(path):
            return {}
        document = library_state.expand_form(json.loads(Path(path).read_text(encoding="utf-8-sig")))
        return {str(resource["address"]): resource["spec"] for resource in document.get("resources") or []
                if isinstance(resource, dict) and resource.get("address") and isinstance(resource.get("spec"), dict)}
    except Exception:  # noqa: BLE001 - display aid only; the plan itself is unaffected
        return {}


def format_plan(summary: dict, *, color: bool = False, strict: bool = False,
                specs: dict[str, dict] | None = None) -> list[str]:
    bold, warn, stop, reset = ("\033[1m", "\033[33m", "\033[31m", "\033[0m") if color else ("", "", "", "")
    counts = summary["counts"]
    parts = [f"{counts.get(action, 0)} {action}" for action in ("create", "update", "move", "delete") if counts.get(action)]
    if counts.get("state-update"):
        parts.append(f"{counts['state-update']} state-update")
    if summary["risks"]:
        parts.append(f"{len(summary['risks'])} electrical-risk")
    if summary["hard_blockers"]:
        parts.append(f"{len(summary['hard_blockers'])} BLOCKED")
    parts.append(f"{summary['unchanged']} unchanged")
    cache = " (observed cache hit)" if summary.get("cache_hit") else ""
    lines = [f"{bold}plan:{reset} " + ", ".join(parts) + cache]
    for operation in summary["changes"]:
        action = operation.get("action")
        target = operation.get("address")
        if action == "move":
            target = f"{operation.get('from_address')} -> {target}"
        lines.append(f"  {_MARK.get(action, '?')} {action:<12} {target}")
        lines += [f"      {row}" for row in readable_changes(operation, (specs or {}).get(str(operation.get("address"))))]
    for operation in summary["risks"]:
        risks = ", ".join(str(value.get("risk")) for value in operation.get("required_approvals") or [])
        lines.append(f"  {warn}! {_effective_action(operation):<12} {operation.get('address')}  [{risks}]{reset}")
    for operation in summary["hard_blockers"]:
        lines.append(f"  {stop}x {operation.get('action'):<12} {operation.get('address')}  {operation.get('reason')}{reset}")
    if summary["approvals"]:
        verdict = ("BLOCKING (--require-risk-approval / release mode)" if strict
                   else "auto-approved for this working copy; --require-risk-approval blocks")
        lines.append("")
        lines.append(f"{warn}{bold}ELECTRICAL RISK - {len(summary['approvals'])} change(s), {verdict}{reset}")
        width = max(len(str(row["address"])) for row in summary["approvals"])
        lines.append(f"{warn}  {'ADDRESS':<{width}}  {'RISK':<14}  {'BEFORE':<10}  AFTER{reset}")
        for row in summary["approvals"]:
            lines.append(f"{warn}  {str(row['address']):<{width}}  {str(row['risk']):<14}  "
                         f"{_short(row['before_hash']):<10}  {_short(row['after_hash'])}{reset}")
    return lines


def emit_lines(lines: list[str], stream: TextIO | None = None) -> None:
    stream = stream or sys.stderr
    for line in lines:
        print(line, file=stream)


# --------------------------------------------------------------------------- progress

class ActivityProgress:
    """TTY-only job progress: prints /v1/activity lines to stderr when they change."""

    def __init__(self, bridge_factory: Callable[[], ManagedBridge], action: str = "", *,
                 stream: TextIO | None = None, interval_s: float = 1.0):
        self._bridge_factory = bridge_factory
        self.action = action
        self.stream = stream or sys.stderr
        self.interval_s = interval_s
        self._last_fetch = -1e9
        self._last_key: tuple | None = None

    def __call__(self, job: dict, elapsed: float) -> None:
        if elapsed - self._last_fetch < self.interval_s:
            return
        self._last_fetch = elapsed
        activity = self._bridge_factory().activity()
        worker = activity.get("worker") if isinstance(activity.get("worker"), dict) else {}
        altium = activity.get("altium") if isinstance(activity.get("altium"), dict) else {}
        phase, message = worker.get("phase"), worker.get("message")
        completed, total = worker.get("completed"), worker.get("total")
        key = (job.get("status"), phase, message, completed, total, altium.get("queue_depth"))
        if key == self._last_key:
            return
        self._last_key = key
        progress = ""
        if isinstance(completed, (int, float)) and isinstance(total, (int, float)) and total:
            progress = f" {completed:g}/{total:g}"
        queue = f" queue={altium.get('queue_depth')}" if altium.get("queue_depth") else ""
        detail = f" {message}" if message else ""
        print(f"  ... {elapsed:5.0f}s {job.get('action') or self.action} {job.get('status')}"
              f" {phase or ''}{progress}{detail}{queue}".rstrip(), file=self.stream)


# --------------------------------------------------------------------------- project round trip

def _project_documents(project_file: Path, skipped: list[str] | None = None) -> list[str]:
    """Relative document paths declared in a .PrjPcb (``DocumentPath=`` entries).

    Absolute and ``..`` entries (outside the project folder) are left out; pass ``skipped`` to collect them.
    """
    documents = []
    for line in project_file.read_text(encoding="utf-8-sig", errors="replace").splitlines():
        if line.lower().startswith("documentpath="):
            value = line.split("=", 1)[1].strip()
            if value and not ntpath.isabs(value) and ".." not in value.replace("/", "\\").split("\\"):
                documents.append(value.replace("\\", "/"))
            elif value and skipped is not None:
                skipped.append(value)
    return documents


def pull_project(stager: Stager, project: Path, *, overwrite_local: bool = False) -> dict:
    """Bring changed project files back from the host slot (git is the review gate).

    Candidates: every file already in the local project folder, every document the
    host's .PrjPcb declares (newly generated sheets included), each SchDoc's
    ``.etch-book-state.json`` and the ``.PrjPcbStructure``. A local file changed since
    its last sync is reported as a conflict and left alone unless ``overwrite_local``.
    """
    project = project.expanduser().resolve()
    root = project.parent
    candidates: dict[str, Path] = {}

    def add(path: Path) -> None:
        candidates.setdefault(str(path).lower(), path)

    add(project)
    for path in sorted(root.rglob("*")):
        parts = [part.lower() for part in path.relative_to(root).parts[:-1]]
        if path.is_file() and not path.name.startswith(".") and not any(
                part in _PROJECT_SKIP_DIRS or part.startswith(_PROJECT_SKIP_PREFIXES) for part in parts):
            add(path)
    downloaded, unchanged, conflicts, missing = [], 0, [], []

    def sync(local: Path) -> None:
        nonlocal unchanged
        native = slot_path(stager.settings, local)
        remote = stager.remote_sha256(native)
        if remote is None:
            missing.append(str(local.relative_to(root)))
            return
        current = sha256_file(local) if local.is_file() else None
        if current == remote:
            unchanged += 1
            stager.manifest.set(native, remote, local)
            return
        if current is not None and current != stager.manifest.get(native) and not overwrite_local:
            conflicts.append(str(local.relative_to(root)))
            return
        stager.bridge.download_artifact(native, remote, local)
        stager.manifest.set(native, remote, local)
        downloaded.append(str(local.relative_to(root)))

    sync(project)                                        # the host's .PrjPcb names new documents
    for relative in _project_documents(project):
        document = root / relative
        add(document)
        if document.suffix.lower() == ".schdoc":
            add(document.with_name(document.name + ".etch-book-state.json"))
    add(project.with_suffix(".PrjPcbStructure"))
    for key, local in sorted(candidates.items()):
        if local != project:
            sync(local)
    return {"project": str(project), "downloaded": downloaded, "unchanged": unchanged,
            "conflicts": conflicts, "missing_on_host": [item for item in missing if not item.endswith(".etch-book-state.json")]}
