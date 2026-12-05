"""work.inventory lists every slot once: the work root's own _results is handled by its own branch, so the folder
itself must not also enter the nested-_results branch (it did, and `etch clean` and the doctor size sum counted
its slots twice). The client also de-duplicates, for hosts that still send the doubled list."""
from __future__ import annotations

from pathlib import Path

from etch_for_altium import etch_daily, etch_ops
from test_etch_ops import RecordingBridge

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "native/managed-plugin/src/Etch.Plugin/WorkActions.cs"


def test_root_results_folder_itself_is_skipped_by_the_nested_scan():
    text = WORK.read_text(encoding="utf-8")
    slots = text[text.index("private static IEnumerable<string> Slots("):text.index("private static bool IsLocalSlot(")]
    scan = slots[slots.index("SearchOption.AllDirectories"):]
    skip = scan[:scan.index("continue;")]
    assert "SamePath(directory, results)" in skip and "SamePath(directory, local)" in skip
    assert skip.index("SamePath(directory, results)") < scan.index("ArtifactDownloadLimitCore.ResultsFolder")
    assert "private static bool SamePath(string path, string other)" in text


def _slot(path: str, size: int) -> dict:
    return {"path": path, "kind": "result", "newest_utc": "2026-01-01T00:00:00Z", "size_bytes": size,
            "open_documents": [], "design_documents": []}


def test_clean_counts_a_doubled_slot_once(tmp_path):
    doubled = "C:\\Etch\\work\\_results\\7936e53c73e1"
    slots = [_slot(doubled, 400), _slot(doubled, 400), _slot("C:\\Etch\\work\\p\\_results\\6fd4b5ff2341", 26)]
    bridge = RecordingBridge({"work.inventory": {"slots": slots}, "work.remove": {"status": "removed"}})
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    summary = etch_ops.clean(bridge, etch_daily.Stager(bridge, settings, log=lambda line: None), older_than_days=0)
    assert [row["path"] for row in summary["would_remove"]] == [doubled, "C:\\Etch\\work\\p\\_results\\6fd4b5ff2341"]
    assert summary["bytes"] == 426


def test_unique_slots_compares_windows_paths_case_insensitively():
    slots = [_slot("C:\\W\\_results\\k", 1), _slot("c:\\w\\_RESULTS\\K\\", 1), _slot("C:\\W\\_local\\a", 2)]
    assert [slot["path"] for slot in etch_ops.unique_slots({"slots": slots})] == ["C:\\W\\_results\\k", "C:\\W\\_local\\a"]
