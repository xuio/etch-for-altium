"""Site defaults kept OUTSIDE this tool tree (docs/STANDALONE.md).

etch itself carries no host, user or repository-layout defaults. A site that embeds etch (for
example a monorepo with ``tools/altium-automation``) may put a small non-secret JSON file next
to the tool tree; etch reads it only as the last fallback after env vars and ~/.config/etch.

Lookup: ``$ETCH_SITE_FILE``, else ``<tool root>/../etch-site.json``. ``ETCH_STANDALONE=1``
ignores the site file (simulates a standalone checkout). Relative paths inside the site file
resolve against the site file's directory. Never put tokens or secrets in it.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Any, Mapping

TOOL_ROOT = Path(__file__).resolve().parents[2]


def standalone(env: Mapping[str, str] | None = None) -> bool:
    env = os.environ if env is None else env
    return env.get("ETCH_STANDALONE", "").strip().lower() not in ("", "0", "false", "no")


def site_file(env: Mapping[str, str] | None = None) -> Path | None:
    env = os.environ if env is None else env
    if standalone(env):
        return None
    explicit = env.get("ETCH_SITE_FILE")
    path = Path(explicit).expanduser() if explicit else TOOL_ROOT.parent / "etch-site.json"
    return path if path.is_file() else None


def site_defaults(env: Mapping[str, str] | None = None) -> dict[str, Any]:
    path = site_file(env)
    if path is None:
        return {}
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(data, dict):
        raise ValueError(f"{path} must contain a JSON object")
    return data


def site_path(value: str | None, env: Mapping[str, str] | None = None) -> Path | None:
    """Resolve a path taken from the site file (relative = relative to the site file)."""
    if not value:
        return None
    path = Path(value).expanduser()
    if not path.is_absolute():
        anchor = site_file(env)
        path = (anchor.parent if anchor else Path.cwd()) / path
    return path.resolve()


def config_data(env: Mapping[str, str] | None = None) -> dict[str, Any]:
    """Non-secret keys of the etch config file ($ETCH_CONFIG or ~/.config/etch/config.json;
    on Windows %APPDATA%\\etch\\config.json when ~/.config/etch does not exist)."""
    from .etch_platform import config_file, read_json
    return read_json(config_file(env))


def host_ssh_target(env: Mapping[str, str] | None = None) -> str:
    """Developer-only SSH target (user@host) of the host: ETCH_HOST_SSH > config host_ssh > site host_ssh.
    Only `etch dev`, tunnels and a remote `etch upgrade check` use it; daily use, setup and dialog recovery never
    need ssh."""
    from .legacy_overlay import config_value, env_value
    env = os.environ if env is None else env
    target = env_value(env, "ETCH_HOST_SSH") or config_value(config_data(env), "host_ssh") or config_value(site_defaults(env), "host_ssh")
    if not target:
        raise ValueError("no developer ssh target: `etch dev` needs ETCH_HOST_SSH=user@host or \"host_ssh\" in the etch config "
                         "(docs/STANDALONE.md, Developer: ssh)")
    return str(target)


def expect_re_overlay(env: Mapping[str, str] | None = None) -> bool:
    """Whether this machine must run the private RE-overlay build (owner hosts): ETCH_EXPECT_RE_OVERLAY (1/0)
    > config "expect_re_overlay" > site "expect_re_overlay". Default False (public builds are normal)."""
    env = os.environ if env is None else env
    raw = env.get("ETCH_EXPECT_RE_OVERLAY", "").strip().lower()
    if raw:
        return raw not in ("0", "false", "no")
    value = config_data(env).get("expect_re_overlay")
    if value is None:
        value = site_defaults(env).get("expect_re_overlay")
    return bool(value)


def dev_server_keys(env: Mapping[str, str] | None = None) -> Path | None:
    """Optional JSON object of extra server.json keys that `etch dev install` applies on every plugin config
    before Altium starts (site policy such as governedCandidateRoots / protectedPathFragments):
    ETCH_DEV_SERVER_KEYS > config "dev_server_keys" > site "dev_server_keys". None when unset."""
    env = os.environ if env is None else env
    explicit = env.get("ETCH_DEV_SERVER_KEYS") or config_data(env).get("dev_server_keys")
    if explicit:
        return Path(str(explicit)).expanduser().resolve()
    return site_path(site_defaults(env).get("dev_server_keys"), env)


def tunnel_command(env: Mapping[str, str] | None = None) -> str:
    try:
        target = host_ssh_target(env)
    except ValueError:
        target = "<user>@<host>"
    return f"ssh -N -L 8766:127.0.0.1:8766 {target}"


def host_ssh_configured(env: Mapping[str, str] | None = None) -> bool:
    try:
        host_ssh_target(env)
        return True
    except ValueError:
        return False
