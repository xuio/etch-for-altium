"""``etch mcp config`` / ``etch mcp install``: the MCP server entry for common clients.

The entry runs the CURRENT interpreter by absolute path (``python -I -m etch_for_altium.mcp_server``; ``-P``
for a source checkout, see :func:`entry_flags`),
so it works from a venv, a source checkout and on Windows with spaces in paths. It never carries a
token or secret: the server finds credentials through the normal etch config lookup (local mode: the
plugin's own server.json). Only non-secret selectors (ETCH_INSTANCE, ETCH_MODE, ETCH_CONFIG, ETCH_MCP_PROFILE,
and PYTHONPATH for a source checkout) are copied into ``env``. ``--all-tools`` adds the server flag that lists
the full legacy tool set instead of the default hybrid surface. ``install`` also installs the packaged agent
skills (etch_skills; ``--no-skills`` to skip) unless the entry write was declined.
"""
from __future__ import annotations

import json
import os
import sys
import sysconfig
from pathlib import Path
from typing import Any, Callable, Mapping

from . import etch_platform
from . import etch_skills
from . import etch_product as product

CLIENTS = ("claude-code", "claude-desktop", "generic")
#: Non-secret environment selectors copied into the entry when set.
FORWARDED_ENV = ("ETCH_INSTANCE", "ETCH_MODE", "ETCH_CONFIG", "ETCH_SERVER_CONFIG", "ETCH_MCP_PROFILE", "ETCH_MCP_ACCESS")


def _package_src() -> Path:
    return Path(__file__).resolve().parents[1]


def _installed(src: Path) -> bool:
    """True when the package is importable without PYTHONPATH (site-packages, not a source tree)."""
    paths = {Path(value).resolve() for key in ("purelib", "platlib") if (value := sysconfig.get_paths().get(key))}
    return src.resolve() in paths


#: The folders etch-mcp may use besides its working folder (os.pathsep list, read by etch_mcp_catalog.path_roots).
#: MCP clients such as Claude Desktop start servers in / or the home folder, which never count as a root.
ROOTS_ENV = "ETCH_MCP_ROOTS"


def split_roots(text: str | None) -> list[str]:
    return [item.strip() for item in (text or "").split(os.pathsep) if item.strip()]


def _dedupe(roots: list[str]) -> list[str]:
    seen: dict[str, str] = {}
    for root in roots:
        seen.setdefault(os.path.normcase(root.rstrip("\\/") or root), root)
    return list(seen.values())


def install_roots(requested: list[str] | None, *, previous: str | None = None, default: str | Path | None = None,
                  log: Callable[[str], None] = print) -> list[str]:
    """ETCH_MCP_ROOTS for the entry: the previous entry's roots + ``--root`` folders (realpath, existing, not a
    filesystem root / home / parent of etch's protected folders), or by default the folder install runs in when
    the server would accept it as a root. Merged, never duplicated."""
    from .etch_mcp_catalog import cwd_root_problem
    added: list[str] = []
    for raw in requested or []:
        real = os.path.realpath(os.path.expanduser(raw))
        if not os.path.isdir(real):
            raise ValueError(f"--root {raw}: not an existing folder")
        problem = cwd_root_problem(real)
        if problem:
            raise ValueError(f"--root {raw}: refused because {problem}; name your project folder")
        added.append(real)
    if not requested:
        candidate = str(default or os.getcwd())
        problem = cwd_root_problem(candidate)
        if problem is None:
            added.append(os.path.realpath(candidate))
        elif not split_roots(previous):
            log(f"no MCP root written ({candidate}: {problem}); MCP refuses local files outside a root: rerun with "
                "--root <project folder> (repeatable)")
    return _dedupe([*split_roots(previous), *added])


def previous_roots(path: Path | None, name: str = product.MCP_SERVER_NAME) -> str | None:
    """ETCH_MCP_ROOTS of our entry already in a client config (None when absent or unreadable)."""
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig")) if path is not None and path.is_file() else {}
        value = ((data.get("mcpServers") or {}).get(name) or {}).get("env", {}).get(ROOTS_ENV)
    except (OSError, ValueError, AttributeError):
        return None
    return value if isinstance(value, str) else None


def roots_check(env: Mapping[str, str] | None = None) -> tuple[str, str, str, str]:
    """`etch doctor` row: the MCP roots an etch-mcp started like this shell would use, and the roots written
    into the Claude Desktop entry (Desktop starts servers in / or home, so it needs them)."""
    from .etch_mcp_catalog import path_roots
    effective = path_roots()
    desktop = split_roots(previous_roots(desktop_config_path(env)))
    detail = f"here: {'; '.join(effective) or 'none'}; Claude Desktop entry: {'; '.join(desktop) or 'none'}"
    hint = "" if effective and desktop else "`etch mcp install --root <project folder>` (repeatable) adds a root"
    return ("ok" if effective else "warn"), "mcp roots", detail, hint


def access_check(env: Mapping[str, str] | None = None) -> tuple[str, str, str, str]:
    """`etch doctor` row: the MCP agent access mode an etch-mcp started like this shell would use."""
    from .etch_mcp_catalog import ACCESS_ENV, access_mode, read_config_access
    env = dict(os.environ if env is None else env)
    mode = access_mode(env)
    detail = f"{mode} (config: {read_config_access(env)}; {ACCESS_ENV}: {env.get(ACCESS_ENV) or 'unset'})"
    if mode == "read-only":
        from .etch_mcp_catalog import artifact_root
        detail += f"; artifacts: {artifact_root()}"
    hint = ("agents may run approvals, risk rows, releases and clean; `etch mcp access restricted` (or read-only) "
            "when agents read untrusted content" if mode == "full" else "")
    return "ok", "mcp access", detail, hint


def set_access(mode: str | None, *, env: Mapping[str, str] | None = None,
               log: Callable[[str], None] = print) -> dict[str, Any]:
    """Show or set the MCP agent access mode in the etch config file (``mcp_access``). Only the user runs this:
    the config folder is on the MCP deny list, so an agent cannot change it."""
    from .etch_mcp_catalog import ACCESS_CONFIG_KEY, ACCESS_MODES, access_mode
    env = dict(os.environ if env is None else env)
    path = etch_platform.config_file(env)
    if mode is not None:
        if mode not in ACCESS_MODES:
            raise ValueError(f"mcp access is one of {', '.join(ACCESS_MODES)}")
        data: Any = {}
        if path.is_file():
            data = json.loads(path.read_text(encoding="utf-8-sig"))
            if not isinstance(data, dict):
                raise ValueError(f"{path} must contain a JSON object")
        data[ACCESS_CONFIG_KEY] = mode
        path.parent.mkdir(parents=True, exist_ok=True)
        _write_private(path, json.dumps(data, indent=2) + "\n", (path.stat().st_mode & 0o777) if path.is_file() else None)
        log(f"MCP agent access: {mode} (written to {path}; restart the MCP client)")
    effective = access_mode(env)
    if mode is None:
        log(f"MCP agent access: {effective}")
    return {"mcp_access": effective, "config": str(path)}


def entry_flags(installed: bool) -> list[str]:
    """Interpreter flags of the entry. MCP clients start the server in the project folder and ``-m`` puts that
    folder first on ``sys.path``: without a flag a ``json.py`` there would run as the user. An installed package
    runs isolated (``-I``: no cwd, no PYTHONPATH, no user site); a source checkout needs PYTHONPATH, which ``-I``
    ignores, so it gets ``-P`` (no cwd on ``sys.path``, Python 3.11+)."""
    return ["-I"] if installed else ["-P"]


def server_entry(*, instance: str | None = None, env: Mapping[str, str] | None = None,
                 python: str | None = None, src: Path | None = None, all_tools: bool = False,
                 roots: list[str] | None = None, restricted: bool = False,
                 read_only: bool = False) -> dict[str, Any]:
    env = os.environ if env is None else env
    python = python or sys.executable
    src = src or _package_src()
    entry_env = {name: env[name] for name in FORWARDED_ENV if env.get(name)}
    if roots:
        entry_env[ROOTS_ENV] = os.pathsep.join(roots)
    if restricted or read_only:      # the env only tightens the config mode (read-only is the strictest)
        entry_env["ETCH_MCP_ACCESS"] = "read-only" if read_only else "restricted"
    if instance and instance != "default":
        entry_env["ETCH_INSTANCE"] = instance
    installed = _installed(src)
    if not installed:
        entry_env["PYTHONPATH"] = str(src)
    # abspath, never resolve(): a venv's python is a symlink and must stay the venv's interpreter.
    entry: dict[str, Any] = {"command": os.path.abspath(python),
                             "args": [*entry_flags(installed), "-m", product.MCP_MODULE,
                                      *(["--all-tools"] if all_tools else [])]}
    if entry_env:
        entry["env"] = dict(sorted(entry_env.items()))
    return entry


#: Overrides the per-OS Claude Desktop config path (`etch mcp install --client claude-desktop`, `mcp roots`).
DESKTOP_CONFIG_ENV = "ETCH_CLAUDE_DESKTOP_CONFIG"


def desktop_config_path(env: Mapping[str, str] | None = None) -> Path:
    """Claude Desktop's config file per OS; ``ETCH_CLAUDE_DESKTOP_CONFIG`` names another file (tests, portable setups)."""
    env = os.environ if env is None else env
    if env.get(DESKTOP_CONFIG_ENV):
        return Path(env[DESKTOP_CONFIG_ENV]).expanduser()
    if etch_platform.is_windows():
        return Path(env.get("APPDATA") or Path.home() / "AppData" / "Roaming") / "Claude" / "claude_desktop_config.json"
    if sys.platform == "darwin":
        return Path.home() / "Library" / "Application Support" / "Claude" / "claude_desktop_config.json"
    return Path(env.get("XDG_CONFIG_HOME") or Path.home() / ".config") / "Claude" / "claude_desktop_config.json"


def target_path(client: str, *, project: Path | None = None, env: Mapping[str, str] | None = None) -> Path | None:
    if client == "claude-desktop":
        return desktop_config_path(env)
    if client == "claude-code":
        return (project or Path.cwd()) / ".mcp.json"      # project scope; `claude mcp add` for user scope
    return None


def _quote(value: str) -> str:
    if etch_platform.is_windows():
        return f'"{value}"' if any(ch in value for ch in ' \t&()^') else value
    import shlex
    return shlex.quote(value)


def claude_code_command(entry: Mapping[str, Any], name: str = product.MCP_SERVER_NAME) -> str:
    parts = ["claude", "mcp", "add", name, "--scope", "user"]        # name first: -e is variadic
    for key, value in (entry.get("env") or {}).items():
        parts += ["-e", _quote(f"{key}={value}")]
    parts += ["--", _quote(entry["command"]), *(_quote(arg) for arg in entry["args"])]
    return " ".join(parts)


def render(client: str, entry: Mapping[str, Any], *, name: str = product.MCP_SERVER_NAME) -> str:
    snippet = json.dumps({"mcpServers": {name: entry}}, indent=2)
    if client == "claude-code":
        return (f"# user scope (all projects):\n{claude_code_command(entry, name)}\n\n"
                f"# or project scope: .mcp.json in the project folder (etch mcp install --client claude-code)\n{snippet}")
    return snippet


def merged(path: Path, entry: Mapping[str, Any], *, name: str = product.MCP_SERVER_NAME) -> tuple[str, str, Any]:
    """(before text, after text, previous entry) of a client config with ``mcpServers.<name>`` set;
    every other key is kept untouched."""
    before = path.read_text(encoding="utf-8-sig") if path.is_file() else ""
    data = json.loads(before) if before.strip() else {}
    if not isinstance(data, dict):
        raise ValueError(f"{path} must contain a JSON object")
    servers = data.setdefault("mcpServers", {})
    if not isinstance(servers, dict):
        raise ValueError(f"{path}: mcpServers must be an object")
    previous = servers.get(name)
    servers[name] = dict(entry)
    return before, json.dumps(data, indent=2) + "\n", previous


def redacted(entry: Any) -> Any:
    """An entry safe to print: ``env`` values (possibly API keys) replaced."""
    if not isinstance(entry, dict):
        return entry
    shown = dict(entry)
    if isinstance(shown.get("env"), dict):
        shown["env"] = {key: "<redacted>" for key in shown["env"]}
    return shown


def entry_change(name: str, previous: Any, entry: Mapping[str, Any]) -> str:
    """Before/after of ONLY our entry, env values redacted; other servers are never printed."""
    before = json.dumps(redacted(previous), indent=2) if previous is not None else "(none)"
    return f"mcpServers.{name} before:\n{before}\nmcpServers.{name} after:\n{json.dumps(redacted(dict(entry)), indent=2)}"


def _write_private(path: Path, text: str, mode: int | None) -> None:
    """Write ``text`` atomically, keeping ``mode`` (the original file's) or 0600 for a new file on POSIX."""
    temporary = path.with_name(path.name + ".etch-tmp")
    flags = os.O_WRONLY | os.O_CREAT | os.O_TRUNC | getattr(os, "O_BINARY", 0)
    descriptor = os.open(temporary, flags, 0o600)
    with os.fdopen(descriptor, "w", encoding="utf-8", newline="") as handle:
        handle.write(text)
    if mode is not None:
        os.chmod(temporary, mode)
    os.replace(temporary, path)


def install(client: str, entry: Mapping[str, Any], *, path: Path, yes: bool, confirm: Callable[[str], bool] | None,
            log: Callable[[str], None] = print, name: str = product.MCP_SERVER_NAME) -> dict:
    import stat
    before, after, previous = merged(path, entry, name=name)
    if before == after:
        log(f"{path} already has the {name} entry")
        return {"client": client, "path": str(path), "changed": False}
    change = entry_change(name, previous, entry)
    log(f"{path}:\n{change}")
    if not yes and not (confirm and confirm(f"write {path}? [y/N] ")):
        log("not written (pass --yes to write without asking)")
        return {"client": client, "path": str(path), "changed": False, "change": change}
    path.parent.mkdir(parents=True, exist_ok=True)
    mode = stat.S_IMODE(path.stat().st_mode) if path.is_file() else None
    if path.is_file():
        _write_private(path.with_name(path.name + ".etch-backup"), before,      # 0600: may hold other keys
                       None if etch_platform.is_windows() else 0o600)
    _write_private(path, after, mode)
    log(f"wrote {path}; restart the client to load the {name} server")
    return {"client": client, "path": str(path), "changed": True}


def _same_command(value: Any, command: str) -> bool:
    if not isinstance(value, str):
        return False
    if etch_platform.is_windows() or "\\" in command:
        return os.path.normpath(value.replace("/", "\\")).lower() == os.path.normpath(command.replace("/", "\\")).lower()
    return os.path.normpath(value) == os.path.normpath(command)


def uninstall(client: str, *, path: Path, yes: bool, confirm: Callable[[str], bool] | None,
              log: Callable[[str], None] = print, name: str = product.MCP_SERVER_NAME,
              only_command: str | None = None) -> dict:
    """Remove ``mcpServers.<name>`` from a client config; every other key is kept. With ``only_command`` the entry is
    removed only when its ``command`` is exactly that interpreter (the installer's uninstall: never an entry the user
    pointed elsewhere). The old file is kept as ``<config>.etch-backup``."""
    import stat
    result: dict[str, Any] = {"client": client, "path": str(path), "changed": False}
    if not path.is_file():
        log(f"{path}: no client config; nothing to remove")
        return result
    before = path.read_text(encoding="utf-8-sig")
    data = json.loads(before) if before.strip() else {}
    if not isinstance(data, dict):
        raise ValueError(f"{path} must contain a JSON object")
    servers = data.get("mcpServers")
    previous = servers.get(name) if isinstance(servers, dict) else None
    if previous is None:
        log(f"{path} has no {name} entry")
        return result
    if only_command is not None and not _same_command(previous.get("command") if isinstance(previous, dict) else None,
                                                      only_command):
        log(f"kept the {name} entry in {path}: it does not run {only_command}")
        return {**result, "kept": True}
    del servers[name]
    log(f"{path}:\nmcpServers.{name} before:\n{json.dumps(redacted(previous), indent=2)}\nmcpServers.{name} after:\n(none)")
    if not yes and not (confirm and confirm(f"write {path}? [y/N] ")):
        log("not written (pass --yes to write without asking)")
        return result
    mode = stat.S_IMODE(path.stat().st_mode)
    _write_private(path.with_name(path.name + ".etch-backup"), before, None if etch_platform.is_windows() else 0o600)
    _write_private(path, json.dumps(data, indent=2) + "\n", mode)
    log(f"removed the {name} entry from {path}; restart the client")
    return {**result, "changed": True}


def add_arguments(sub: Any) -> None:
    mcp_p = sub.add_parser("mcp", help="Print or install the etch MCP server entry for Claude Code / Claude Desktop / generic clients")
    mcp_sub = mcp_p.add_subparsers(dest="mcp_command", required=True)
    for verb, text in (("config", "Print the MCP server entry (nothing is written)"),
                       ("install", "Show the diff and write the entry into the client's config")):
        parser = mcp_sub.add_parser(verb, help=text)
        parser.add_argument("--client", choices=CLIENTS, default="claude-code" if verb == "install" else "generic")
        parser.add_argument("--name", default=product.MCP_SERVER_NAME, help="server name in the client config")
        parser.add_argument("--project", help="claude-code: project folder for .mcp.json (default: current folder)")
        parser.add_argument("--json", action="store_true")
        parser.add_argument("--root", action="append", metavar="DIR",
                            help="folder MCP may read and write (repeatable; written as ETCH_MCP_ROOTS, merged with "
                                 "the entry's roots; default: the current folder when it is a project folder)")
        parser.add_argument("--restricted", action="store_true",
                            help="restricted agent access: approvals, risk rows, releases, model apply and clean stay "
                                 "the user's steps (written as ETCH_MCP_ACCESS=restricted; default: full access)")
        parser.add_argument("--read-only", action="store_true",
                            help="read-only agent access: agents only read, check, list and render (artifacts in "
                                 "etch's own folder); written as ETCH_MCP_ACCESS=read-only, wins over --restricted")
        parser.add_argument("--all-tools", action="store_true",
                            help="list the full legacy tool set (about 16.5k tokens) instead of the hybrid surface (about 2.2k)")
        if verb == "install":
            parser.add_argument("--yes", action="store_true", help="write without asking")
            parser.add_argument("--path", help="write this config file instead of the client's default")
            parser.add_argument("--no-skills", action="store_true",
                                help="do not install the etch agent skills (default: installed next to the config)")
    remove_p = mcp_sub.add_parser("uninstall", help="Remove the etch entry from the client's config (other servers stay)")
    remove_p.add_argument("--client", choices=CLIENTS, default="claude-code",
                          help="the client whose config to edit (generic needs --path)")
    remove_p.add_argument("--name", default=product.MCP_SERVER_NAME, help="server name in the client config")
    remove_p.add_argument("--project", help="claude-code: project folder of the .mcp.json (default: current folder)")
    remove_p.add_argument("--path", help="edit this config file instead of the client's default")
    remove_p.add_argument("--only-command", metavar="PYTHON",
                          help="remove the entry only when it runs exactly this interpreter (used by the installer)")
    remove_p.add_argument("--no-skills", action="store_true",
                          help="keep the agent skills next to the config (default: remove the unchanged shipped ones)")
    remove_p.add_argument("--yes", action="store_true", help="write without asking")
    remove_p.add_argument("--json", action="store_true")
    access_p = mcp_sub.add_parser("access", help="Show or set what MCP agents may run: full (default), restricted "
                                                 "(approvals, risk rows, releases, model apply and clean stay yours) "
                                                 "or read-only (agents only read, check, list and render)")
    access_p.add_argument("mode", nargs="?", choices=("full", "restricted", "read-only"))
    access_p.add_argument("--json", action="store_true")


def run(args: Any, *, log: Callable[[str], None] = print, confirm: Callable[[str], bool] | None = None) -> dict:
    if args.mcp_command == "access":
        return set_access(args.mode, log=(lambda _line: None) if args.json else log)
    if args.mcp_command == "uninstall":
        log = (lambda line: print(line, file=sys.stderr)) if args.json else log
        if args.client == "generic" and not args.path:
            raise ValueError("generic clients have no default config file: pass --path")
        path = Path(args.path) if args.path else target_path(args.client, project=Path(args.project) if args.project else None)
        result = uninstall(args.client, path=path, yes=args.yes, confirm=confirm, log=log, name=args.name,
                           only_command=args.only_command)
        skills_dir = None if args.no_skills or not result["changed"] else etch_skills.default_directory(args.client, path)
        if skills_dir is not None:
            result["skills"] = etch_skills.uninstall(skills_dir, log=log)
        return result
    path = None
    if args.mcp_command == "install":
        if args.client == "generic" and not args.path:
            raise ValueError("generic clients have no default config file: pass --path, or use `etch mcp config`")
        path = Path(args.path) if args.path else target_path(args.client, project=Path(args.project) if args.project else None)
    roots = install_roots(getattr(args, "root", None), previous=previous_roots(path, args.name),
                          default=getattr(args, "project", None), log=log if args.mcp_command == "install" else (lambda _: None))
    entry = server_entry(instance=getattr(args, "instance", None), all_tools=bool(getattr(args, "all_tools", False)),
                         roots=roots, restricted=bool(getattr(args, "restricted", False)),
                         read_only=bool(getattr(args, "read_only", False)))
    if args.mcp_command == "config":
        if args.json:
            return {"client": args.client, "entry": entry}
        log(render(args.client, entry, name=args.name))
        return {"client": args.client, "entry": entry}
    if roots:
        log(f"MCP roots ({ROOTS_ENV}): {'; '.join(roots)}")
    result = install(args.client, entry, path=path, yes=args.yes, confirm=confirm, log=log, name=args.name)
    result["roots"] = roots
    if getattr(args, "no_skills", False) or ("change" in result and not result["changed"]):
        return result                                   # opted out, or the entry write was declined
    skills_dir = etch_skills.default_directory(args.client, path)
    if skills_dir is None:
        log(f"{args.client} has no skills folder on disk; `etch skills install --dir <path>` copies the skills anywhere")
    else:
        result["skills"] = etch_skills.install(skills_dir, log=log)
    return result
