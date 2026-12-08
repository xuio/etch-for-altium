"""design.show focuses a PcbLib/SchLib and makes the named footprint/symbol current (the headless setup for
ipc_footprint.finalize_focused); PcbDoc/SchDoc keep their target kinds."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SHOW = (ROOT / "native/managed-plugin/src/Etch.Plugin/ShowActions.cs").read_text()


def test_library_extensions_and_target_kinds():
    assert 'var library = extension switch { ".pcblib" => "pcblib", ".schlib" => "schlib", _ => null };' in SHOW
    assert 'string[] allowedKinds = library switch { "pcblib" => ["footprint"], "schlib" => ["symbol"],' in SHOW
    assert '"UNSUPPORTED_DOCUMENT_KIND", path, new { allowed = new[] { ".PcbDoc", ".SchDoc", ".PcbLib", ".SchLib" } }' in SHOW


def test_library_item_is_made_current_and_read_back_under_the_read_only_guard():
    body = SHOW[SHOW.index("private static object ShowLibraryItem("):]
    body = body[:body.index("\n    }\n") + 6]
    assert "IPCB_LibraryHelper.SetState_CurrentComponent(pcbLib, component)" in body
    assert "ISch_LibHelper.SetState_Current_SchComponent(schLib, component)" in body
    assert '"SHOW_LIBRARY_ITEM_NOT_CURRENT"' in body
    show = SHOW[SHOW.index("internal static object Show("):]
    assert show.index("ReadOnlyDocumentGuard.Begin(") < show.index("ShowLibraryItem(path, library, target)") \
        < show.index("guard.Verify()")


def test_finalize_focused_falls_back_to_the_current_view_for_a_free_pcblib():
    ipc = (ROOT / "native/managed-plugin/src/Etch.Plugin/IpcFootprintActions.cs").read_text()
    body = ipc[ipc.index("internal static object FinalizeFocused("):]
    assert "var viewPath = focused is null ? WorkspaceActions.CurrentViewDocumentPath(client) : null;" in body
    assert body.index("FOCUSED_DOCUMENT_NOT_PCBLIB") < body.index("SaveComponentWithLibrary(")
