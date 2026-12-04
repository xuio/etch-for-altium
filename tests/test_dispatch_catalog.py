"""The plugin's dispatch switches, its capability catalog and the MCP declarations name the same actions.

An action listed in ``CapabilityCatalog.cs`` but missing from the dispatch fails at run time with
``CAPABILITY_NOT_PROMOTED``; a dispatched action missing from the catalog is ``UNKNOWN_ACTION`` to every
client; an action without an MCP declaration is refused by every MCP route.

Fix a failure by editing the file the message names: add the switch arm in ``ManagedActions.cs`` (or the
host switch in ``MainThreadDispatcher.cs`` for host-owned actions), the row in ``CapabilityCatalog.cs``, or
the declaration in ``src/etch_for_altium/etch_mcp_capabilities.py`` followed by
``python scripts/generate_api_surface.py``.
"""

import re
from pathlib import Path

from etch_for_altium.etch_mcp_capabilities import ACTIONS

PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
ARM = re.compile(r'^\s*"([A-Za-z0-9_.\-]+)"\s*=>', re.M)


def _section(text: str, start: str, end: str) -> str:
    begin = text.index(start)
    return text[begin:text.index(end, begin)]


def _worker_arms() -> list[str]:
    source = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    return ARM.findall(_section(source, "private static object Dispatch(", "private static object ExecuteBulk"))


def _host_arms() -> list[str]:
    source = (PLUGIN / "MainThreadDispatcher.cs").read_text(encoding="utf-8")
    return ARM.findall(_section(source, "var result = job.Action switch", "};"))


def _catalog() -> list[str]:
    source = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    return re.findall(r'^\s*new\("([^"]+)",', source, re.M)


def test_switch_arms_and_catalog_rows_are_unique():
    for name, values in (("ManagedActions.cs", _worker_arms()), ("CapabilityCatalog.cs", _catalog())):
        duplicates = sorted({value for value in values if values.count(value) > 1})
        assert not duplicates, f"{name}: duplicate actions {duplicates}"
    assert len(_worker_arms()) > 200 and len(_catalog()) > 200, "parser no longer finds the switch or the catalog"


def test_every_catalog_row_is_dispatched_and_every_arm_is_listed():
    host = set(_host_arms())
    # Host-owned arms that fall through to the worker (e.g. sync.mutation_guard.probe) may also be worker arms.
    assert {"system.worker.status", "system.worker.reload"} <= host, "MainThreadDispatcher.cs host switch moved"
    dispatched = set(_worker_arms()) | host
    catalog = set(_catalog())
    assert not sorted(catalog - dispatched), (
        f"CapabilityCatalog.cs lists actions no switch dispatches (add the arm in ManagedActions.cs): "
        f"{sorted(catalog - dispatched)}")
    assert not sorted(dispatched - catalog), (
        f"switch arms without a CapabilityCatalog.cs row: {sorted(dispatched - catalog)}")


def test_every_catalog_row_has_an_mcp_declaration():
    catalog = set(_catalog())
    assert not sorted(catalog - set(ACTIONS)), (
        f"catalog actions missing from etch_mcp_capabilities.ACTIONS: {sorted(catalog - set(ACTIONS))}")
    assert not sorted(set(ACTIONS) - catalog), (
        f"etch_mcp_capabilities.ACTIONS declares actions the catalog lacks: {sorted(set(ACTIONS) - catalog)}")
