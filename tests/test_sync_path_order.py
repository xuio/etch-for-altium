"""Review F10: /v1/etch/sync and /v1/etch/user-save must refuse a path outside the allowed roots (e.g. a UNC
path, which would make Windows authenticate to that host) before any filesystem call touches it. The plugin
needs Altium, so this pins the statement order in the handlers and the shared classifier."""
from __future__ import annotations

from pathlib import Path
import re

POC = Path(__file__).parents[1] / "native/managed-plugin/src/Etch.Plugin"
SYNC = (POC / "EtchLibrarySync.cs").read_text(encoding="utf-8")
FS_CALL = re.compile(r"File\.Exists\(|Directory\.Exists\(|new FileInfo\(|TryClassify\(|Classify\(|HashFile\(|IsManagedDocument\(|RequestPull\(")


def body(signature: str) -> str:
    start = SYNC.index(signature)
    brace = SYNC.find("{", start)
    arrow = SYNC.find("=>", start)
    if arrow != -1 and (brace == -1 or arrow < brace):
        return SYNC[arrow:SYNC.index(";", arrow) + 1]
    depth, index = 0, brace
    while True:
        depth += {"{": 1, "}": -1}.get(SYNC[index], 0)
        index += 1
        if depth == 0:
            return SYNC[brace:index]


def first_allowed_check_precedes_any_fs_call(text: str) -> bool:
    allowed = text.find("RequireAllowedPath(")
    fs = FS_CALL.search(text)
    return allowed != -1 and (fs is None or allowed < fs.start())


def test_classifier_checks_the_allowed_roots_before_touching_the_path():
    assert first_allowed_check_precedes_any_fs_call(body("internal static bool IsManagedDocument(string path)"))


def test_sync_and_user_save_refuse_outside_the_roots_first():
    sync = body("internal static void SyncPath(string path)")
    assert "RequestPull(ServerConfig.Load().RequireAllowedPath(path)" in sync
    assert first_allowed_check_precedes_any_fs_call(body("internal static void UserSave(string path)"))


def test_old_order_is_detected():
    """The pre-fix classifier (File.Exists and TryClassify before RequireAllowedPath) fails the order check."""
    old = ("if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;"
           " if (!ManagedDocumentSyncContract.TryClassify(path, out var kind, out var managed)) return false;"
           " ServerConfig.Load().RequireAllowedPath(path);")
    assert not first_allowed_check_precedes_any_fs_call(old)


def test_require_allowed_path_itself_touches_nothing_before_the_root_match():
    config = (POC / "ServerConfig.cs").read_text(encoding="utf-8")
    start = config.index("internal string RequireAllowedPath(string supplied)")
    method = config[start:config.index("private static void RejectReparseTraversal", start)]
    loop = method.index("foreach (var root in AllowedRoots)")
    assert not FS_CALL.search(method[:loop])
    # The reparse walk (File.Exists on path segments) runs only after the path matched a configured root.
    assert method.index("StartsWith(allowed") < method.index("RejectReparseTraversal(")
