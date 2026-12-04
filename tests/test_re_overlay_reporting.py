"""etch doctor re_overlay row and etch actions overlay flags (session S3, owner D3 2026-12-04)."""

from __future__ import annotations

import pytest

from etch_for_altium import etch_actions, etch_ops
from etch_for_altium.managed_bridge import ManagedBridgeError


class _Bridge:
    def __init__(self, overlay):
        self.overlay = overlay

    def call(self, action, params):
        assert action == "system.native_bindings.status" and params == {"operations": []}
        if isinstance(self.overlay, Exception):
            raise self.overlay
        return {"result": {"re_overlay": self.overlay} if self.overlay is not None else {}}


def _row(overlay, monkeypatch, expect=False):
    if expect:
        monkeypatch.setenv("ETCH_EXPECT_RE_OVERLAY", "1")
    else:
        monkeypatch.setenv("ETCH_EXPECT_RE_OVERLAY", "0")
    rows = []
    etch_ops.re_overlay_check(_Bridge(overlay), lambda status, name, detail, hint="": rows.append((status, name, detail)))
    assert rows[0][1] == "re_overlay" and all(row[1] == etch_ops.ACTIVE_BAR_CHECK for row in rows[1:])
    return rows[0]


ABSENT = {"present": False, "unavailable_actions": ["draftsman.apply", "multiboard.reconcile"], "degraded_actions": ["render.document"]}


def test_absent_overlay_is_ok_for_a_public_build(monkeypatch):
    assert _row(ABSENT, monkeypatch) == ("ok", "re_overlay", "absent (public build): 2 actions unavailable, 1 degraded")


def test_absent_overlay_fails_when_the_host_expects_it(monkeypatch):
    assert _row(ABSENT, monkeypatch, expect=True)[0] == "fail"


def test_present_overlay_reports_version_and_contract(monkeypatch):
    assert _row({"present": True, "version": "1.0.0", "contract": 1}, monkeypatch, expect=True) == \
        ("ok", "re_overlay", "present (version 1.0.0, contract 1)")


@pytest.mark.parametrize("overlay", [None, ManagedBridgeError(500, {"error": {"code": "X"}})])
def test_unknown_overlay_state_warns_or_fails(monkeypatch, overlay):
    assert _row(overlay, monkeypatch)[0] == "warn"
    assert _row(overlay, monkeypatch, expect=True)[0] == "fail"


def test_actions_listing_flags_overlay_only_and_degraded_actions():
    overlay = etch_actions.overlay_requirements()
    assert "draftsman.apply" in overlay["unavailable"] and "render.document" in overlay["degraded"]
    assert etch_actions.describe("multiboard.reconcile")["re_overlay"].startswith("unavailable without the private overlay")
    assert etch_actions.describe("render.document")["re_overlay"].startswith("degraded without the private overlay")
    assert "re_overlay" not in etch_actions.describe("pcb.query")
    rows = {name: flags for family in etch_actions.listing()["families"].values() for name, flags, _ in family}
    assert rows["multiboard.reconcile"].endswith("ovl") and rows["render.document"].endswith("ovl~")
