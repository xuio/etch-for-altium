"""Shared pytest setup."""

import os
import shutil
import sys
from pathlib import Path

import pytest

DOTNET = shutil.which("dotnet")

# Tests always run this checkout's code, never an installed etch: src (then tests) go first on sys.path and on
# PYTHONPATH, which child Pythons started by CLI subprocess tests inherit (pytest's ini pythonpath reaches only
# this process). Entries already on PYTHONPATH (the gate's overlay helpers) stay after them.
_ROOT = Path(__file__).resolve().parents[1]
_FIRST = [str(_ROOT / "src"), str(_ROOT / "tests")]
sys.path[:] = _FIRST + [entry for entry in sys.path if entry not in _FIRST]
os.environ["PYTHONPATH"] = os.pathsep.join(
    _FIRST + [entry for entry in os.environ.get("PYTHONPATH", "").split(os.pathsep) if entry and entry not in _FIRST])
_loaded = sys.modules.get("etch_for_altium")
if _loaded is not None and not Path(_loaded.__file__ or "").resolve().is_relative_to(_ROOT / "src"):
    raise pytest.UsageError(f"etch_for_altium was imported from {_loaded.__file__} before the checkout src")


def pytest_configure(config):
    config.addinivalue_line("markers", "server_proof: run the real server identity check (F4) instead of the "
                                       "suite-wide stub")


def _drives_dotnet(path: Path, cache: dict[Path, bool]) -> bool:
    """Whether a test module runs the .NET tools (ProviderDataCli etc.): it names the dotnet command."""
    if path not in cache:
        text = path.read_text(encoding="utf-8", errors="replace")
        cache[path] = '"dotnet"' in text or "providerdata_cli" in text
    return cache[path]


def pytest_collection_modifyitems(config, items):
    if DOTNET is None:
        # A Python-only checkout: modules that drive the .NET checkers skip. With the .NET 8 SDK on PATH they
        # run, and providerdata_cli builds a missing or stale CLI first, so nothing skips silently there.
        no_dotnet = pytest.mark.skip(reason="needs the .NET 8 SDK (dotnet) on PATH")
        cache: dict[Path, bool] = {}
        for item in items:
            if _drives_dotnet(Path(str(item.fspath)), cache):
                item.add_marker(no_dotnet)


# The developer's own etch setup: the variables a user shell may export and that load_settings reads.
_USER_SCOPE_ENV = ("ETCH_CONFIG", "ETCH_STATE_DIR", "ETCH_MODE", "ETCH_URL", "ETCH_TOKEN_FILE",
                   "ETCH_HMAC_SECRET_FILE", "ETCH_CA_FILE", "ETCH_HOST_WORK_ROOT", "ETCH_INSTANCE",
                   "ETCH_CLAUDE_DESKTOP_CONFIG")


@pytest.fixture(autouse=True)
def _isolated_user_config(tmp_path_factory, monkeypatch):
    """No test reads the real ~/.config/etch (config.json, token, hmac-secret, host-ca.pem, instances/),
    ~/.cache/etch, Claude Desktop's config (home / app-support folder), %ProgramData% or the user's ETCH_* shell variables:
    every test starts from an absent config in a fresh temp folder (= the built-in defaults), also in child processes, which inherit the environment. A test
    that needs a mode, url or config sets it itself (monkeypatch.setenv or its own ETCH_CONFIG)."""
    for name in _USER_SCOPE_ENV:
        monkeypatch.delenv(name, raising=False)
    root = tmp_path_factory.mktemp("etch-user")
    monkeypatch.setenv("ETCH_CONFIG", str(root / "config.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(root / "state"))
    monkeypatch.setenv("ETCH_CLAUDE_DESKTOP_CONFIG", str(root / "claude_desktop_config.json"))
    # %ProgramData% fallbacks (plugin config root, upgrade-gate qualification records): the literal C:\ProgramData is
    # relative on macOS/Linux (a stray folder in the cwd) and the real machine folder on Windows.
    monkeypatch.setenv("PROGRAMDATA", str(root / "programdata"))


@pytest.fixture(autouse=True)
def _server_proof_stub(request, monkeypatch):
    """Most tests fake the host with a patched urlopen that answers only the call under test, so the client's
    server identity check (managed_bridge._check_server_proof) is stubbed suite-wide. Tests of the check itself
    carry @pytest.mark.server_proof and run it for real (tests/test_client_transport.py)."""
    from etch_for_altium import managed_bridge
    managed_bridge.forget_server_proof()
    if "server_proof" not in request.keywords:
        monkeypatch.setattr(managed_bridge, "_check_server_proof", lambda *args, **kwargs: None)


@pytest.fixture(autouse=True)
def _mcp_roots_include_pytest_temp(tmp_path_factory, monkeypatch):
    """MCP confines client-local paths to the project folder + allowed roots (decision D); suite tests work in
    pytest temp folders, so those are an extra root. tests/test_client_transport.py sets its own roots."""
    monkeypatch.setenv("ETCH_MCP_ROOTS", str(tmp_path_factory.getbasetemp()))


@pytest.fixture(autouse=True)
def _mcp_access_full(monkeypatch):
    """MCP access mode: tests never read the developer's real etch config; the default (full) applies unless a
    test asks for restricted_mcp. ETCH_MCP_ACCESS from the shell is dropped too."""
    from etch_for_altium import etch_mcp_catalog
    monkeypatch.delenv("ETCH_MCP_ACCESS", raising=False)
    monkeypatch.setattr(etch_mcp_catalog, "_config_access", lambda env=None: "full")


@pytest.fixture
def restricted_mcp(monkeypatch):
    """Restricted MCP access (the user steps are refused), as set by `etch mcp install --restricted`."""
    monkeypatch.setenv("ETCH_MCP_ACCESS", "restricted")
