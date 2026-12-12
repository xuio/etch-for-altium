"""QFAULT4B: pcb.query success replies carry view_before/view_now, the view restore retries through the
foreground lease, and describe pcb.query declares ALTIUM_OPERATION_FAILED."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def test_success_reply_has_view_before_and_view_now():
    src = (PLUGIN / "QueryActions.cs").read_text(encoding="utf-8")
    seal = src[src.index("selection_restored = true,"):src.index("recovered = recovery is not null")]
    assert "view_before = viewBefore," in seal
    assert "view_now = PcbBoardLookup.ViewNow(client)," in seal
    assert "view_restored = viewRestored," in seal


def test_query_restore_uses_shared_retrying_restore():
    query = (PLUGIN / "QueryActions.cs").read_text(encoding="utf-8")
    assert "viewRestored = PcbBoardLookup.ScopeFocus.Restore(client, viewBefore, path);" in query
    lookup = (PLUGIN / "PcbBoardLookup.cs").read_text(encoding="utf-8")
    body = lookup[lookup.index("internal static bool? Restore("):]
    body = body[:body.index("return ViewBack(viewBefore, ViewNow(client));")]
    assert "ViewBack(viewBefore, ViewNow(client)) == false" in body
    assert body.index("RestoreCurrentView") < body.index("ForegroundLease.ShowDocument(client, before)")


def test_pcb_query_declares_altium_operation_failed():
    import importlib.util
    spec = importlib.util.spec_from_file_location("action_params_q4b", ROOT / "scripts/action_params.py")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    assert mod.SHARED_CODE_ERRORS["pcb.query"] == {"ALTIUM_OPERATION_FAILED": 500}
