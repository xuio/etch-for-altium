"""Job result folders (<work root>\\_results\\<job or key>\\) are work slots of kind "result": `etch clean` removes
the ones older than --older-than days like any stale slot, and nothing outside _results ever counts as one."""
from __future__ import annotations

from pathlib import Path

from etch_for_altium import etch_daily, etch_ops
from providerdata_cli import run_json
from test_etch_ops import RecordingBridge

ROOT = Path(__file__).resolve().parents[1]
WORK = ROOT / "native/managed-plugin/src/Etch.Plugin/WorkActions.cs"


def test_only_plain_folders_directly_below_results_are_result_slots():
    root = "C:\\Etch\\work"
    yes = [root + "\\_results\\job-0123abcd", root + "\\_results\\0123abcd4567\\", "c:/etch/WORK/_Results/k"]
    no = [root + "\\_results", root + "\\_results\\", root + "\\_results\\job-1\\result.json",
          root + "\\_results\\..", root + "\\_results\\.hidden", root + "\\_results\\a:stream",
          root + "\\_resultsx\\k", root + "\\_export\\k", root + "\\_local\\k", "D:\\other\\_results\\k",
          root + "\\_results\\k. ", root + "\\_results\\..\\..\\Windows"]
    cases = [{"path": path, "work_root": root} for path in yes + no] + [{"path": yes[0], "work_root": None}]
    assert run_json("work-result-slot", cases) == [True] * len(yes) + [False] * (len(no) + 1)


def test_work_inventory_lists_result_folders_and_remove_refuses_links():
    text = WORK.read_text(encoding="utf-8")
    slots = text[text.index("private static IEnumerable<string> Slots("):text.index("private static bool IsLocalSlot(")]
    assert "ArtifactDownloadLimitCore.IsResultSlot(directory, root) && !IsLink(directory)" in slots
    assert "Under(directory, results)" in slots                       # never listed twice (as a repo slot)
    assert 'IsResultSlot(slot) ? "result"' in text
    remove = text[text.index("internal static object Remove("):text.index("private static IEnumerable<string> Slots(")]
    assert remove.index("ArtifactDownloadLimitCore.IsResultSlot(path, ResultWorkRoot(path))") < remove.index("Directory.Delete(path, true)")


def test_clean_removes_old_result_folders_and_keeps_recent_ones(tmp_path):
    old, new = "2026-01-01T00:00:00Z", "2999-01-01T00:00:00Z"
    slots = [{"path": "C:\\w\\_results\\job-a", "kind": "result", "newest_utc": old, "size_bytes": 300_000_000,
              "open_documents": [], "design_documents": []},
             {"path": "C:\\w\\_results\\0123abcd4567", "kind": "result", "newest_utc": new, "size_bytes": 10,
              "open_documents": [], "design_documents": []}]
    bridge = RecordingBridge({"work.inventory": {"slots": slots}, "work.remove": {"status": "removed"}})
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    summary = etch_ops.clean(bridge, etch_daily.Stager(bridge, settings, log=lambda line: None), older_than_days=14, yes=True)
    assert bridge.calls[-1] == ("work.remove", {"paths": ["C:\\w\\_results\\job-a"]})
    assert summary["bytes"] == 300_000_000 and [row["path"] for row in summary["kept"]] == ["C:\\w\\_results\\0123abcd4567"]
