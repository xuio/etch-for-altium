"""GET /v1/etch/status and POST /v1/etch/sync run on HTTP ThreadPool threads; Altium's object model is
single-threaded, so neither may reach DXPWorkSpace (FocusedManagedDocumentPath, DrainDebounce) there.
They read the focused path the UI tick caches (quality review 2026-12-04, Gemini #3)."""

import re
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
UI_ONLY = ("FocusedManagedDocumentPath(", "FocusedLibraryPath(", "SyncFocused(", "SyncFromUi(", "DrainDebounce(")


def _method(source: str, signature: str) -> str:
    start = source.index(signature)
    depth, i = 0, source.index("{", start)
    while True:
        depth += {"{": 1, "}": -1}.get(source[i], 0)
        if depth == 0:
            return source[start:i + 1]
        i += 1


def test_the_etch_http_routes_only_queue():
    host = (PLUGIN / "ManagedHttpHost.cs").read_text(encoding="utf-8")
    start = host.index('if (path == "/v1/etch/status"')
    routes = host[start:host.index('if (path == "/v1/etch/user-save"', start)]
    assert "EtchLibrarySync.QueueFocused()" in routes
    assert not [name for name in UI_ONLY if name in routes]


def test_http_reachable_sync_methods_never_call_altium():
    sync = (PLUGIN / "EtchLibrarySync.cs").read_text(encoding="utf-8")
    for signature in ("internal static object StatusPayload()", "internal static void QueueFocused()",
                      "internal static void SyncPath(", "internal static void UserSave("):
        body = _method(sync, signature) if "SyncPath" not in signature else sync[sync.index(signature):].split(";", 1)[0]
        assert not [name for name in UI_ONLY if name in body], signature
    tick = _method(sync, "internal static void PollOpenLibrarySaves()")
    assert re.search(r"RefreshFocusedPath\(\);\s*DrainDebounce\(\);", tick), "the UI tick must refresh the focus cache"
    assert "_focusedPath = FocusedManagedDocumentPath();" in _method(sync, "private static void RefreshFocusedPath()")
