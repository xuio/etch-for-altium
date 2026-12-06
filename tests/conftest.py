"""Shared pytest setup."""

import shutil
from pathlib import Path

import pytest

DOTNET = shutil.which("dotnet")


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
