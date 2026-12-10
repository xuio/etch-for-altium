"""Source contracts for two pcb.eco back-annotation guards (ANNOT3).

(a) After a rolled-back ECO, the schematic sheets Altium keeps loaded in its data model still hold the
    rolled-back designators; the next plan must reload them from the restored files (and drop the
    project's compile time stamps) instead of reusing the loaded model (was: ECO_PLAN_STALE one job later).
(b) A designator back-annotation (update-source) on a project with board-level annotation (.Annotation
    file) is refused with 409 before any sheet is loaded or any ECO is built: Altium keeps the physical
    designators in the .Annotation document, so no sheet would change.
"""
from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src/Etch.Plugin"
ECO = (SRC / "PcbEcoActions.cs").read_text(encoding="utf-8")
STATE = (SRC / "PcbEcoStateActions.cs").read_text(encoding="utf-8")


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


def test_rollback_marks_restored_sheets_stale_after_restoring_bytes():
    rollback = _between(STATE, "private static void Rollback(IClient client", "private static object NoOp(")
    assert "PcbEcoActions.SchematicSourcesLoaded.MarkStale(" in rollback
    assert rollback.index("File.Copy(entry.Backup, entry.Path, true)") < rollback.index("MarkStale(")


def test_loaded_stale_sheet_is_reloaded_before_the_loaded_skip():
    guard = _between(ECO, "internal sealed class SchematicSourcesLoaded", "internal static void Close(IClient")
    assert "internal static void MarkStale(" in guard
    ctor = _between(guard, "internal SchematicSourcesLoaded(IClient client", "internal IReadOnlyList<string> Loaded")
    # the stale check runs before the "already loaded -> skip" shortcut, else the stale model is reused
    assert ctor.index("TakeStale(path)") < ctor.index("source.DM_DocumentIsLoaded()")
    assert "DoFileLoad()" in guard
    assert "DM_ResetLastCompileTimeForAllDocuments()" in ctor
    # stale marks are per path and thread-safe (jobs and rollbacks may overlap with the HTTP host)
    assert "lock (StaleGate)" in guard


def test_board_level_annotation_refused_before_sheets_load_in_plan():
    plan = _between(STATE, "internal static object Plan(IClient client", "internal static object Apply(IClient client")
    assert plan.index("RefuseBoardLevelAnnotation(projectPath, selection)") < plan.index("LoadSheets(client, projectPath)")
    guard = _between(STATE, "private static void RefuseBoardLevelAnnotation(", "private static PcbEcoActions.SchematicSourcesLoaded LoadSheets(")
    assert 'new ApiException(409, "ECO_BOARD_LEVEL_ANNOTATION"' in guard
    assert '"*.Annotation"' in guard
    assert 'DefaultAction != "update-source"' in guard
    assert "eDifference_ComponentDesignator" in guard


def test_board_level_annotation_refused_in_apply_before_compare():
    apply = _between(STATE, "internal static object Apply(IClient client", "private static void RefuseBoardLevelAnnotation(")
    assert apply.index("RefuseBoardLevelAnnotation(projectPath, Selection.FromParameters(parameters))") < apply.index("LoadSheets(client, projectPath)")
    assert apply.index("RefuseBoardLevelAnnotation(projectPath, selection)") < apply.rindex("freshComparison = Compare(")


def test_error_code_is_in_the_generated_surface():
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))
    assert "ECO_BOARD_LEVEL_ANNOTATION" in json.dumps(params)


def test_rollback_stamps_restored_files_with_the_restore_time():
    """ANNOT4 root cause of the one-job stale plan after a rollback (live, par7): File.Copy keeps the backup's
    older last-write time, so the restored sheet looks older than the copy Altium saved during the ECO and
    Altium keeps serving its loaded content for one more job. With the restore time stamped on the file the
    plan right after the rollback matched the plan before it (97 ops / 76 selected, same hash)."""
    rollback = _between(STATE, "private static void Rollback(IClient client", "private static object NoOp(")
    copy = rollback.index("File.Copy(entry.Backup, entry.Path, true)")
    stamp = rollback.index("File.SetLastWriteTimeUtc(entry.Path, ")
    assert copy < stamp < rollback.index("MarkStale(")
    # the stamp is taken once per rollback, after the copies, and never moves backwards
    assert "DateTime.UtcNow" in rollback
