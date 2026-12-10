"""Source assertions for the board apply fixes: an all-noop teardrop/testpoint apply writes nothing, the teardrop
DRC guard rolls back on new violations, and pcb.testpoints.release only clears rows of an allocate result."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
TOPOLOGY = (POC / "PcbTopologyActions.cs").read_text(encoding="utf-8")
TUNING = (POC / "PcbTuningActions.cs").read_text(encoding="utf-8")
MANAGED = (POC / "ManagedActions.cs").read_text(encoding="utf-8")
CATALOG = (POC / "CapabilityCatalog.cs").read_text(encoding="utf-8")
DOCS = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")


def between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


TEARDROPS = between(TOPOLOGY, "internal static object TeardropsApply(", "internal static object TestpointsInspect(")
ALLOCATE = between(TOPOLOGY, "internal static object TestpointsAllocate(", "private static (bool Top, bool Bottom) TestpointFlags(")
RELEASE = between(TOPOLOGY, "internal static object TestpointsRelease(", "internal static object TestpointsValidate(")


def test_teardrops_noop_returns_before_any_write_or_drc():
    noop = TEARDROPS.index('status = "noop"')
    assert TEARDROPS.index("TeardropsUnchanged(context.Board, scope, specs)") < noop
    # The noop answer keeps the file: it comes before the DRC baseline, the backup and every save.
    assert noop < TEARDROPS.index("DrcCounts(client, context.Path, \"before\"") < TEARDROPS.index("Backup(context.Path)")
    assert noop < TEARDROPS.index("SaveReopen(client, context)")
    assert "output_sha256 = Hash(context.Path)" in TEARDROPS[:TEARDROPS.index("DrcCounts(")]
    unchanged = between(TOPOLOGY, "private static object[]? TeardropsUnchanged(", "\n    }\n")
    # Legacy ownership to migrate or a stale managed region means there is something to write.
    assert "IsLegacyOwned(" in unchanged and "!desired.Contains(value.GetState_UnionIndex())" in unchanged
    assert "RoomActions.GeometryMatches(board, owned[0], props)" in unchanged and "MatchesPlacement(board, owned[0], props)" in unchanged


def test_teardrops_drc_guard_rolls_back_after_repour_and_save():
    assert 'JsonFields.Bool(parameters, "drc", true)' in TEARDROPS
    assert '"TEARDROP_REPOUR_INVALID"' in TEARDROPS and 'repour is not ("auto" or "never")' in TEARDROPS
    try_at = TEARDROPS.index("try\n")
    repour = TEARDROPS.index("var repoured = RepourTouched(context, repour, touchedLayers);")
    save = TEARDROPS.index("SaveReopen(client, context)")
    after = TEARDROPS.index("DrcCounts(client, context.Path, \"after\"")
    regression = TEARDROPS.index('"TEARDROP_DRC_REGRESSION"')
    catch = TEARDROPS.index("catch (Exception error) { Rollback(client, context.Path, backup, error")
    # Repour first (the DRC must see the real pour clearance), then save, then DRC, all inside the rollback try.
    assert try_at < repour < save < after < regression < catch
    # Any new rule or a higher total refuses; the throw sits inside the try so Rollback restores the original.
    assert "var (added, regressed) = PcbTuningActions.DrcDelta(baseline ?? before, after);" in TEARDROPS and "if (regressed)" in TEARDROPS
    assert TEARDROPS.rindex("return new", 0, catch) > regression


def test_teardrops_repour_only_polygons_on_touched_layers():
    # A whole-board repour would refresh and save unrelated stale pours and let the DRC delta refuse for them.
    assert "RepourAllPolygons" not in TEARDROPS
    window = between(TOPOLOGY, "static List<PCB.IPCB_Primitive> TouchedPours(", "private static void MigrateLegacy(")
    assert "RepourAllPolygons" not in window and "RepourPolygons(list)" in window
    assert '"ePolyObject"' in window and "layers.Any(layer => RenderLayerResolver.SameLayerName(" in window
    assert "CreatePCBPrimitiveList()" in window and "list.Add((RT_PCB.IPCB_Primitive)(object)polygon)" in window
    assert "if (pours.Count == 0)" in window and "repoured_polygons = repourPolygons.Count" in TEARDROPS
    assert "var repourPolygons = TouchedPours(context, repour, touchedLayers);" in TEARDROPS
    assert 'internal static DrcSummary DrcCounts(IClient client, string path, string tag, string kind = "tuning")' in TUNING
    assert '"-" + kind + "-drc-" + tag + ".html"' in TUNING


def test_testpoints_allocate_noop_returns_before_backup():
    noop = ALLOCATE.index('status = "noop"')
    assert ALLOCATE.index("picks.All(pick => TestpointFlags(pick.candidate.value, assembly) == (pick.top, pick.bottom))") < noop
    assert noop < ALLOCATE.index("Backup(context.Path)") < ALLOCATE.index("SaveReopen(client, context)")


def test_testpoints_release_matches_refuses_and_noops_before_backup():
    assert '"pcb.testpoints.release" => PcbTopologyActions.TestpointsRelease(client, parameters)' in MANAGED
    backup = RELEASE.index("Backup(context.Path)")
    guard = RELEASE.index('GuardHash(context.Path, Required(parameters, "expected_sha256"))')
    refused = RELEASE.index('"TESTPOINT_RELEASE_REFUSED"')
    noop = RELEASE.index('status = "noop"')
    # Hash guard, then every row is matched; one unmatched row refuses the whole call before anything is written.
    assert guard < refused < noop < backup
    assert "matches.Length != 1" in RELEASE and '"testpoint-not-found"' in RELEASE and '"testpoint-ambiguous"' in RELEASE
    # A match needs net + exact x/y, and family / ownership index when the row carries them.
    match = between(RELEASE, "var matches = objects.Where(", ".ToArray();")
    # Family compares the flag-free kind: a flagged via reads "testpoint", a released one "via" (live: repeat release refused).
    for part in ["RoomActions.NetName(value), net", "at[0] == x && at[1] == y", "FlagFreeFamily(value), FlagFreeFamily(family)", "value.GetState_UnionIndex() == ownership"]:
        assert part in match
    # Rows can be passed back exactly as allocate returns them (camelCase chosen list), or in snake_case.
    assert '"netName", "uniqueId", "ownershipIndex", "xNm", "yNm", "diameterNm"' in RELEASE
    assert 'Key(item, "net_name", "netName")' in RELEASE and 'Key(item, "x_nm", "xNm")' in RELEASE and 'Key(item, "ownership_index", "ownershipIndex")' in RELEASE
    assert '"TESTPOINT_RELEASE_ITEM_INVALID"' in RELEASE and 'itemSide is not ("top" or "bottom")' in RELEASE
    # Already clear = noop; only set flags are cleared, then verified after save/reopen inside the rollback try.
    assert "plan.All(step => !step.Set)" in RELEASE[:noop]
    assert 'op = step.Set ? "clear" : "noop"' in RELEASE
    assert "foreach (var step in plan.Where(step => step.Set))" in RELEASE
    clear = RELEASE.index("SetState_IsTestPoint_Top(false)")
    readback = RELEASE.index('"TESTPOINT_RELEASE_READBACK_MISMATCH"')
    assert backup < clear < RELEASE.index("SaveReopen(client, context)") < readback < RELEASE.index('"TESTPOINT_RELEASE_ROLLED_BACK"')
    for setter in ["SetState_IsAssyTestPoint_Top(false)", "SetState_IsAssyTestPoint_Bottom(false)", "SetState_IsTestPoint_Bottom(false)"]:
        assert setter in RELEASE


def test_testpoints_release_is_catalogued_with_its_limit():
    assert '"pcb.testpoints.release", "validation", "available", true' in CATALOG
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    text = json.dumps(actions)
    assert "pcb.testpoints.release" in text and "a flag a human set on the same pad/via is cleared too" in text
    assert "TEARDROP_DRC_REGRESSION" in DOCS and "TESTPOINT_RELEASE_REFUSED" in DOCS
    assert "cannot tell a flag a human set on the same pad/via" in DOCS


def test_testpoints_release_family_ignores_the_flag_state():
    helper = between(TOPOLOGY, "private static string FlagFreeFamily(string family)", "\n")
    assert '"testpoint"' in helper and '? "via" : family' in helper


def test_teardrop_stale_pour_rows_refuse_unless_opted_in():
    assert '"allow_stale_pour_rows"' in TEARDROPS and 'JsonFields.Bool(parameters, "allow_stale_pour_rows", false)' in TEARDROPS
    refuse = TEARDROPS.index("RefuseStalePourRows(StaleRows(before, baseline), allowStale,")
    assert TEARDROPS.index('"repoured-baseline"') < refuse < TEARDROPS.index("var initial = Objects(context.Board);")

