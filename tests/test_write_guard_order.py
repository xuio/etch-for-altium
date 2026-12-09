"""Source-order checks for write guards that need a live Altium host to exercise.

Each test pins the order of a refusal against the first destructive step (backup, delete, save) so a refusal can
never come after the files it protects were already touched.
"""

from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def body(source: str, signature: str) -> str:
    start = source.index(signature)
    depth = 0
    for index in range(source.index("{", start), len(source)):
        depth += {"{": 1, "}": -1}.get(source[index], 0)
        if depth == 0:
            return source[start:index + 1]
    raise AssertionError(signature)


def test_sheet_from_symbol_refuses_unsaved_project_or_parent_before_backup() -> None:
    core = body((PLUGIN / "ReusableBlockHierarchy.cs").read_text(encoding="utf-8"), "private static object SheetFromSymbolCore(")
    # The parent flag is read before the call opens the sheet (a hidden open can set it without an edit).
    assert core.index("GetDocumentByPath(client, path)?.GetModified() == true") < core.index("sheets.Open(path);")
    refusal = core.index('"UNSAVED_DOCUMENT_CHANGES"')
    assert core.index("IProjectHelper.DM_ServerDocument(project)?.GetModified() == true") < refusal
    assert refusal < core.index("Backup(projectPath)") < core.index("DoSafeFileSave")
    # Plans and unchanged applies still return before the refusal.
    assert core.index('if (!apply || state == "unchanged")') < refusal


def test_sheet_from_symbol_rollback_deletes_partial_child_of_a_create() -> None:
    core = body((PLUGIN / "ReusableBlockHierarchy.cs").read_text(encoding="utf-8"), "private static object SheetFromSymbolCore(")
    rollback = core[core.index("catch (Exception applyError)"):]
    # The delete keys on the planned state, not on a flag set only after CreateNativeDocument returned.
    assert 'if (state == "create" && File.Exists(childPath))' in rollback
    assert "created = true" not in core and "var created" not in core
    # state "create" is only planned when no child file existed.
    assert 'var state = differences is null ? "create"' in core
    assert "File.Exists(childPath) ? SheetHierarchyPlan.PortDifferences" in core


def test_library_report_deletes_old_reports_only_after_the_modified_refusal() -> None:
    source = (PLUGIN / "LibraryProcessActions.cs").read_text(encoding="utf-8")
    assert "File.Delete" not in body(source, "private static string RequireOutput(")
    report = body(source, "internal static object Report(IClient client, JsonElement parameters)")
    delete = report.index("foreach (var file in replaced)")
    assert report.index("RequireOutput(") < report.index('"LIBRARY_MODIFIED"') < report.index('if (mode == "probe")') < delete
    assert delete < report.index("Snapshot(directory)") < report.index("DispatchWithPolicy(") if "DispatchWithPolicy(" in report else delete < report.index("Snapshot(directory)")


def test_make_from_board_backs_up_the_existing_library_after_the_modified_refusal() -> None:
    source = (PLUGIN / "LibraryProcessActions.cs").read_text(encoding="utf-8")
    entry = body(source, "internal static object MakeFromBoard(IClient client, JsonElement parameters)")
    # No plain delete of the existing library before the refusals; it is backed up first, then removed.
    refusal = entry.index('"BOARD_MODIFIED"')
    backup = entry.index("PcbTopologyActions.Backup(output)")
    assert entry.index('"OUTPUT_EXISTS"') < refusal < backup < entry.index("File.Delete(output)")
    assert entry.count("File.Delete(") == 1
    # Any failure restores it; a probe restores it too.
    assert "catch (Exception error) when (displaced is not null)" in entry and "RestoreDisplaced();" in entry
    assert "File.Copy(displaced, output, true)" in entry
    core = body(source, "private static object MakeFromBoardCore(")
    probe = body(core, 'if (mode == "probe")')
    assert "restoreDisplaced();" in probe


def test_primitive_remove_by_id_refuses_objects_of_other_etch_features() -> None:
    source = (PLUGIN / "PcbPrimitiveActions.cs").read_text(encoding="utf-8")
    match = source.index("free.Where(value => RoomActions.StableId(value) == target)")
    refusal = source.index('"PRIMITIVE_OWNED_BY_OTHER_FEATURE"')
    assert match < refusal < source.index("toRemove.AddRange(matches)")
    assert "byKey ? [] : matches.Where(OwnedByOtherEtchFeature)" in source
    band = body(source, "internal static bool OtherEtchBand(int index)")
    assert "EtchOwnership.TopologyBand | EtchOwnership.RoomBand" in band
    assert "OwnershipNamespace(Prefix)" in band and "LegacyOwnershipNamespace(Prefix)" in band
