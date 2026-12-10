"""OS and connection-mode plumbing for the etch client (macOS, Linux, Windows; stdlib only).

Two connection modes (docs/STANDALONE.md, README "Quick start"):

* ``remote`` - etch runs on another machine (Mac/Linux/Windows) and reaches the Windows host
  through its HTTPS listener (developers may use an ssh tunnel); local files are staged to the host, host-side
  maintenance (dev deploy, dialog recovery) goes over ``ssh``/``scp``.
* ``local`` - etch runs on the same Windows machine as Altium and the etch plugin: paths are
  passed through as they are (the plugin's ``allowedRoots`` guard still applies), credentials
  come from the plugin's own ``server.json`` unless configured, and host-side maintenance runs
  PowerShell locally. No ssh, tunnel, rsync or staging.

Mode: ``ETCH_MODE`` (``--local``/``--remote``) > config ``"mode"`` > default. The default is
``remote`` for a non-loopback url; ``local`` on Windows with the etch plugin's ``server.json``
present on this machine; everything else (every Mac/Linux client) defaults to ``remote``. An ssh
target (developer-only, ``etch dev``) never selects the mode.
Every function takes ``env`` so tests can cover each OS path; :func:`is_windows` is the single
OS switch (tests monkeypatch it instead of ``os.name``).
"""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Any, Mapping
from urllib.parse import urlsplit, urlunsplit

from .etch_product import LOCAL_CERTIFICATE, PROGRAMDATA_PLUGIN_PARTS  # noqa: F401  (re-exported)

MODES = ("remote", "local")
_WILDCARD_HOSTS = {"+", "*", "0.0.0.0", "[::]", "::"}


def is_windows() -> bool:
    return os.name == "nt"


#: Characters that make a Windows command word need quoting in cmd.exe or PowerShell.
_WINDOWS_QUOTE_CHARS = frozenset(' \t"\'&|<>()^;,=%!$`@{}#')


def quote_arg(value: str) -> str:
    """One command word, quoted for the shell of THIS machine (the client the user types the command on).

    POSIX: ``shlex.quote`` (single quotes). Windows: double quotes, which both cmd.exe and PowerShell read
    (an embedded ``"`` is doubled); single quotes would reach the program literally in cmd.exe.
    """
    if not is_windows():
        import shlex
        return shlex.quote(value)
    if value and not any(ch in _WINDOWS_QUOTE_CHARS for ch in value):
        return value
    return '"' + value.replace('"', '""') + '"'


def command_line(words: "list[str] | tuple[str, ...]") -> str:
    """A command line the user can paste into this machine's shell (see :func:`quote_arg`)."""
    return " ".join(quote_arg(str(word)) for word in words)


def safe_path_flags() -> list[str]:
    """Interpreter flags for a child ``python -m etch_for_altium...``: never weaker than this process and never with
    the working folder on ``sys.path``. ``-m`` puts the cwd first on ``sys.path``, so without a flag a ``json.py``
    in the folder an MCP client starts us in would run as the user. ``-I`` when this process is isolated (the
    installer's Python), else ``-P`` (Python 3.11+): it drops the cwd but keeps ``PYTHONPATH`` for a source checkout."""
    return ["-I"] if sys.flags.isolated else ["-P"]


def python_module_command(module: str, *args: str) -> list[str]:
    """argv that runs ``module`` with this interpreter and :func:`safe_path_flags`."""
    return [sys.executable, *safe_path_flags(), "-m", module, *args]


def _env(env: Mapping[str, str] | None) -> Mapping[str, str]:
    return os.environ if env is None else env


# --------------------------------------------------------------------------- config and cache folders

def config_dir(env: Mapping[str, str] | None = None) -> Path:
    """Folder of config.json, token, hmac-secret, host-ca.pem and instances/<id>/. Deterministic:
    ``$ETCH_CONFIG``'s folder; else the folder that already holds a ``config.json``
    (``~/.config/etch`` first, so existing setups keep working, then ``%APPDATA%\\etch``); else the OS
    default: ``%APPDATA%\\etch`` on Windows, ``~/.config/etch`` elsewhere. A folder appearing later
    never moves an existing config."""
    env = _env(env)
    if env.get("ETCH_CONFIG"):
        return Path(env["ETCH_CONFIG"]).expanduser().parent
    posix = Path.home() / ".config" / "etch"
    appdata = Path(env["APPDATA"]) / "etch" if env.get("APPDATA") else None
    for folder in (posix, appdata):
        if folder is not None and (folder / "config.json").is_file():
            return folder
    return appdata if is_windows() and appdata is not None else posix


def config_file(env: Mapping[str, str] | None = None) -> Path:
    env = _env(env)
    if env.get("ETCH_CONFIG"):
        return Path(env["ETCH_CONFIG"]).expanduser()
    return config_dir(env) / "config.json"


def cache_dir(env: Mapping[str, str] | None = None) -> Path:
    """``~/.cache/etch``; on Windows ``%LOCALAPPDATA%\\etch\\cache`` unless the config lives in
    ``~/.config/etch`` (then ``~/.cache/etch`` as before)."""
    env = _env(env)
    posix = Path.home() / ".cache" / "etch"
    if is_windows() and env.get("LOCALAPPDATA") and config_dir(env) != Path.home() / ".config" / "etch":
        return Path(env["LOCALAPPDATA"]) / "etch" / "cache"
    return posix


def display_path(path: Path | str) -> str:
    """``~``-shortened path for hints (``~/.config/etch`` stays spelled as before)."""
    text, home = str(path), str(Path.home())
    if text == home or text.startswith(home + os.sep):
        return "~" + text[len(home):]
    return text


def read_json(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {}
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    return data if isinstance(data, dict) else {}


# --------------------------------------------------------------------------- mode

def resolve_mode(env: Mapping[str, str] | None = None, data: Mapping[str, Any] | None = None,
                 site: Mapping[str, Any] | None = None, *, plugin_present: bool | None = None,
                 instance_id: str = "default") -> tuple[str, str]:
    """``(mode, reason)``: ETCH_MODE > config "mode" > default (see the module doc)."""
    env = _env(env)
    data = data or {}
    site = site or {}
    for value, source in ((env.get("ETCH_MODE"), "ETCH_MODE"), (data.get("mode"), "config \"mode\"")):
        if value:
            value = str(value).strip().lower()
            if value not in MODES:
                raise ValueError(f"{source} must be one of {', '.join(MODES)}, not {value!r}")
            return value, source
    url = env.get("ETCH_URL") or data.get("url")
    if url and not is_loopback_url(str(url)):
        return "remote", "default: a non-loopback host url is configured"
    if not is_windows():
        return "remote", "default: not Windows, so Altium runs on a separate host"
    if plugin_present is None:
        plugin_present = server_config_path(instance_id, env, data).is_file()
    if plugin_present:
        return "local", "default: Windows, etch plugin installed here (same machine as Altium)"
    return "remote", "default: Windows without the etch plugin installed here"


def same_path(local: str | Path, native: str) -> bool:
    """True when a client path and a host path name the same file (only possible on the Altium machine)."""
    if not is_windows():
        return False
    import ntpath
    return ntpath.normcase(ntpath.abspath(str(local))) == ntpath.normcase(ntpath.abspath(native))


def is_loopback_url(url: str) -> bool:
    host = (urlsplit(url).hostname or "").lower()
    return host in ("localhost", "::1") or host.startswith("127.")


# --------------------------------------------------------------------------- local plugin listener

def plugin_root(env: Mapping[str, str] | None = None) -> Path:
    """The plugin's config root (InstanceConfiguration.BaseRoot: %ProgramData%\\Etch\\Plugin)."""
    env = _env(env)
    base = env.get("PROGRAMDATA") or env.get("ProgramData") or r"C:\ProgramData"
    return Path(base).joinpath(*PROGRAMDATA_PLUGIN_PARTS)


def server_config_path(instance_id: str = "default", env: Mapping[str, str] | None = None,
                       data: Mapping[str, Any] | None = None) -> Path:
    """The plugin's server.json for an instance: ETCH_SERVER_CONFIG > config server_config > plugin root."""
    env = _env(env)
    explicit = env.get("ETCH_SERVER_CONFIG") or (data or {}).get("server_config")
    if explicit:
        return Path(str(explicit)).expanduser()
    relative = Path("server.json") if instance_id == "default" else Path("instances", instance_id, "server.json")
    return plugin_root(env) / relative


def listener_url(prefixes: Any) -> str | None:
    """Client URL for the plugin's listener on THIS machine: the first loopback/wildcard prefix (an
    ``etch setup --allow-remote`` host keeps ``http://127.0.0.1:<port>/`` beside its https LAN prefix), else the
    first prefix; wildcard hosts become 127.0.0.1."""
    if not isinstance(prefixes, list) or not prefixes:
        return None

    def local(prefix: Any) -> bool:
        host = (urlsplit(str(prefix)).hostname or "").lower()
        return host in _WILDCARD_HOSTS or host in ("localhost", "::1") or host.startswith("127.")
    parts = urlsplit(str(next((prefix for prefix in prefixes if local(prefix)), prefixes[0])))
    if parts.scheme not in ("http", "https"):
        return None
    host = parts.hostname or ""
    netloc = parts.netloc
    if host in _WILDCARD_HOSTS or netloc.split(":")[0] in _WILDCARD_HOSTS:
        netloc = "127.0.0.1" + (f":{parts.port}" if parts.port else "")
    return urlunsplit((parts.scheme, netloc, parts.path, "", "")).rstrip("/")


def https_listener_url(prefixes: Any) -> str | None:
    """The plugin's https LAN prefix as a client URL (the one ``etch setup --allow-remote`` adds), else None."""
    if not isinstance(prefixes, list):
        return None
    for prefix in prefixes:
        parts = urlsplit(str(prefix))
        if parts.scheme == "https" and parts.hostname and parts.hostname not in _WILDCARD_HOSTS:
            return urlunsplit((parts.scheme, parts.netloc, parts.path, "", "")).rstrip("/")
    return None


def unregistered_loopback_hint(url: str | None, server_path: Path | str | None) -> str | None:
    """Hint for a local client whose plain loopback URL gets no answer (HTTP 503 / refused) although the plugin's
    server.json lists that prefix beside an https one: the running plugin registers its prefixes when Altium
    starts, so a listener rewritten since then (``etch setup --allow-remote``) answers on https only. The client
    never falls back by itself: the https route is signed and pinned, and switching transports silently would hide
    a stale listener. None when this is not that situation."""
    if not url or not server_path or urlsplit(url).scheme != "http" or not is_loopback_url(url):
        return None
    try:
        prefixes = read_server_config(Path(server_path)).get("prefixes")
    except (OSError, ValueError):
        return None
    https = https_listener_url(prefixes)
    if not https or listener_url(prefixes) != url.rstrip("/"):
        return None
    return (f"the plugin does not answer on {url.rstrip('/')} yet: server.json lists that loopback prefix beside "
            f"{https}, and Altium registers listener prefixes only when it starts. Restart Altium to register the "
            f"loopback prefix; until then use the https listener (signed, pinned local certificate): set "
            f"ETCH_MODE=local and ETCH_URL={https}")


class ServerConfigInvalid(ValueError):
    """The plugin's server.json is not a JSON object; the plugin refuses authenticated requests too."""
    code = "SERVER_CONFIG_INVALID"


def read_server_config(path: Path) -> dict[str, Any]:
    """The plugin's server.json, or {} when absent; a broken file is SERVER_CONFIG_INVALID, never a raw parse error.
    The message names the file and the parse position only, never its content."""
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (ValueError, UnicodeDecodeError) as exc:
        where = f"line {exc.lineno} column {exc.colno}" if isinstance(exc, json.JSONDecodeError) else "encoding"
        raise ServerConfigInvalid(f"{path} is not valid JSON ({where})") from None
    if not isinstance(data, dict):
        raise ServerConfigInvalid(f"{path} must contain a JSON object")
    return data


def listener_facts(path: Path) -> dict[str, Any]:
    """NON-SECRET facts of a plugin server.json (url, roots, signing flag); never the token or secret."""
    data = read_server_config(path)
    return {"url": listener_url(data.get("prefixes")), "allowed_roots": list(data.get("allowedRoots") or []),
            "signed": bool(data.get("requireSignedRequests")),
            "allowed_clients": list(data.get("allowedClientAddresses") or []),
            "has_token": bool(data.get("bearerToken"))}


def ssl_context(ca_file: str | Path) -> Any:
    """Verifying TLS context for a CA file in PEM or DER (the plugin's exported ``.cer`` is DER)."""
    import ssl
    raw = Path(ca_file).expanduser().read_bytes()
    if b"-----BEGIN" in raw:
        return ssl.create_default_context(cafile=str(Path(ca_file).expanduser()))
    return ssl.create_default_context(cadata=raw)


# --------------------------------------------------------------------------- processes

def find_tool(name: str) -> str | None:
    return shutil.which(name)


def require_tool(name: str, why: str) -> None:
    if find_tool(name) is None:
        hint = ("install the Windows OpenSSH client (Settings > Optional features)" if is_windows()
                else "install the OpenSSH client")
        raise RuntimeError(f"`{name}` is not on PATH; it is needed to {why}. {hint}, or run etch in local mode "
                           "on the Altium machine (ETCH_MODE=local)")


def powershell_executable() -> str:
    return find_tool("powershell") or find_tool("pwsh") or "powershell"


#: Prepended to -Command scripts: PowerShell then writes UTF-8 to the redirected stdout.
_UTF8_PREAMBLE = "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); "


def oem_codepage() -> str | None:
    """``cpNNN`` of the console OEM code page (what PowerShell writes by default), None off Windows."""
    try:
        import ctypes
        return f"cp{ctypes.windll.kernel32.GetOEMCP()}"  # type: ignore[attr-defined]
    except (AttributeError, OSError):
        return None


def decode_output(data: bytes | None) -> str:
    """UTF-8 when it decodes cleanly, else the OEM code page, never an exception (errors replaced)."""
    if not data:
        return ""
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError:
        pass
    for codec in (oem_codepage(), "mbcs", "cp850"):
        if not codec:
            continue
        try:
            return data.decode(codec, errors="replace")
        except LookupError:
            continue
    return data.decode("utf-8", errors="replace")


def run_powershell(command: str, *, timeout: float | None = None, file: bool = False,
                   arguments: list[str] | None = None) -> subprocess.CompletedProcess:
    """Run PowerShell on THIS machine (local mode): ``-Command <command>`` (forced UTF-8 output), or
    ``-File <command> args`` (bytes decoded by :func:`decode_output`). stdout/stderr come back as str."""
    if not is_windows():
        raise RuntimeError("local mode runs PowerShell on the Altium machine; this is not Windows "
                           "(use remote mode: `etch setup --connect`)")
    base = [powershell_executable(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass"]
    argv = base + (["-File", command, *(arguments or [])] if file else ["-Command", _UTF8_PREAMBLE + command])
    done = subprocess.run(argv, capture_output=True, timeout=timeout)
    return subprocess.CompletedProcess(argv, done.returncode, decode_output(done.stdout), decode_output(done.stderr))


def last_json(stdout: str) -> dict:
    """The JSON object a windows/*.ps1 prints last on STDOUT; ValueError when there is none."""
    text = stdout.rstrip()
    for start in [index for index, char in enumerate(text) if char == "{" and (index == 0 or text[index - 1] == "\n")][::-1]:
        try:
            value = json.loads(text[start:])
        except ValueError:
            continue
        if isinstance(value, dict):
            return value
    raise ValueError("no JSON result on stdout")


def json_values(stdout: str) -> tuple[list[Any], list[str]]:
    """Every top-level JSON object/array in ``stdout`` in order, plus the stray non-JSON text lines between them.

    Tolerates any number of values, pretty-printed values with nested objects (PowerShell 5.1 ``ConvertTo-Json``),
    CRLF line ends and non-JSON lines (icacls/robocopy chatter); a ``{``/``[`` that does not start valid JSON is
    stray text, not an error."""
    decoder = json.JSONDecoder()
    values: list[Any] = []
    stray: list[str] = []
    text, index, gap = stdout or "", 0, 0
    while index < len(text):
        if text[index] in "{[":
            try:
                value, end = decoder.raw_decode(text, index)
            except ValueError:
                index += 1
                continue
            stray.extend(text[gap:index].splitlines())
            values.append(value)
            index = gap = end
            continue
        index += 1
    stray.extend(text[gap:].splitlines())
    return values, [line.strip() for line in stray if line.strip()]


# --------------------------------------------------------------------------- file locks

def lock_file(handle: Any, *, blocking: bool = True) -> None:
    """Exclusive lock on an open binary file: ``fcntl.flock`` on POSIX, ``msvcrt.locking`` (first byte)
    on Windows. Non-blocking raises OSError when another process holds it."""
    if is_windows():
        import msvcrt
        handle.seek(0)
        while True:
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
                return
            except OSError:
                if not blocking:
                    raise
                import time
                time.sleep(0.05)
    import fcntl
    fcntl.flock(handle.fileno(), fcntl.LOCK_EX | (0 if blocking else fcntl.LOCK_NB))


def unlock_file(handle: Any) -> None:
    if is_windows():
        import msvcrt
        handle.seek(0)
        try:
            msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
        except OSError:
            pass
        return
    import fcntl
    fcntl.flock(handle.fileno(), fcntl.LOCK_UN)


# --------------------------------------------------------------------------- console

def configure_stdio(streams: tuple[Any, ...] | None = None, *, protocol: bool = False) -> None:
    """Windows: never crash on characters the console code page lacks; pipes get UTF-8.
    ``protocol`` (MCP stdio): UTF-8 everywhere and ``\n`` line ends, never ``\r\n``."""
    if not is_windows():
        return
    for stream in streams or (sys.stdout, sys.stderr):
        reconfigure = getattr(stream, "reconfigure", None)
        if reconfigure is None:
            continue
        try:
            if protocol:
                reconfigure(encoding="utf-8", errors="replace", newline="\n")
            elif stream.isatty():
                reconfigure(errors="replace")
            else:
                reconfigure(encoding="utf-8", errors="replace")
        except (OSError, ValueError, TypeError):
            pass
