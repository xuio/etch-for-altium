"""Update placed parts from the library, Make Schematic Library, public back-annotation (LibraryUpdateActions.cs)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "native/managed-plugin"
PLUGIN = ROOT / "src/Etch.Plugin"
SOURCE = (PLUGIN / "LibraryUpdateActions.cs").read_text()
ACTIONS = ("schematic.library.make", "schematic.parts_update.plan", "schematic.parts_update.apply",
           "pcb.footprints_update.plan", "pcb.footprints_update.apply")


def test_registered_in_dispatch_worker_catalogue_and_mcp():
    dispatch = (PLUGIN / "ManagedActions.cs").read_text()
    catalogue = (PLUGIN / "CapabilityCatalog.cs").read_text()
    mcp = (ROOT.parents[1] / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert "LibraryUpdateActions.cs" in (ROOT / "src/Etch.Worker/Etch.Worker.csproj").read_text()
    for action in ACTIONS:
        assert f'"{action}" => LibraryUpdateActions.' in dispatch, action
        assert f'new("{action}",' in catalogue, action
        assert f"'{action}'" in mcp, action


def test_public_typed_routes_only():
    for forbidden in ("ReOverlay", "File.WriteAllBytes", "SendInput", "PostMessage", "GetMethod(", "InvokeMember",
                      "LoadCompFromLibrary", "RunProcess", "ExecuteSelected("):
        assert forbidden not in SOURCE, forbidden
    assert "SCH.ISch_BasicContainerHelper.Replicate((SCH.ISch_BasicContainer)source)" in SOURCE
    assert "PCB.IPCB_PrimitiveHelper.Replicate(primitive)" in SOURCE
    assert "schematic.CreateLibraryFromProject(false, output, true);" in SOURCE


def test_apply_is_plan_bound_and_reads_back_after_reopen():
    for apply in ("internal static object SchematicApply(", "internal static object PcbApply("):
        body = SOURCE[SOURCE.index(apply):]
        body = body[:body.index("\n    }\n")]
        assert "FixedHash(Required(parameters, \"expected_plan_hash\"), planHash)" in body
        assert "DoSafeFileSave" in body and "Close(client, path);" in body
        assert "second_plan_empty = true" in body and "unrelated_objects_identical = true" in body
        assert "File.Copy(backup, path, true);" in body  # rollback


def test_kept_state_and_unrelated_census():
    replace = SOURCE[SOURCE.index("private static void ReplaceComponent("):SOURCE.index("private sealed record TextState")]
    for kept in ("replacement.SetState_UniqueId(uniqueId);", "SetState_CurrentPartID(partId)", "MoveToXY(location.X, location.Y)",
                 "GetState_SchDesignator(replacement)?.SetState_Text(designatorText)", "keep.Contains(name)"):
        assert kept in replace, kept
    assert "eViolationObject" in SOURCE  # DRC markers are derived, not design objects
    assert "excluded.Add(childId)" in SOURCE  # children of a replaced part are not "other" objects
    swap = SOURCE[SOURCE.index("private static void ReplaceFootprint("):SOURCE.index("/// <summary>Pads (name, offset")]
    assert "component.SetState_Rotation(0);" in swap and "component.SetState_Rotation(rotation);" in swap
    assert "text.IsDesignator() || text.IsComment()" in swap


def test_back_annotation_uses_public_perform_ecos():
    eco = (PLUGIN / "PcbEcoStateActions.cs").read_text()
    assert "toSource ? PerformSelectedPublic(freshComparison.Differences, selected.Length)" in eco
    assert "differences.Action_PerformECOs(true)" in eco


def test_back_annotation_follow_ups_are_bounded_and_reported():
    eco = (PLUGIN / "PcbEcoStateActions.cs").read_text()
    # Only the back-annotation direction tolerates designator-derived follow-ups; the forward ECO stays strict.
    assert "toSource ? BackAnnotationFollowUps(" in eco
    assert '"eDifference_NetName", "eDifference_ExtraComponentClassMember", "eDifference_MissingComponentClassMember"' in eco
    helper = eco[eco.index("BackAnnotationFollowUps(IEnumerable<JsonObject>"):eco.index("BackAnnotationFollowUpKinds = new")]
    assert 'value["valid_update_target"]?.GetValue<bool>() == true' in helper
    assert "left > 0" in helper and "vanished[Kind(value)] = left - 1" in helper
    assert "!unselectedIds.Contains(id) && !followUpIds.Contains(id)" in eco
    assert '{ "follow_up_target_differences", followUpSummary.DeepClone() }' in eco
    assert "apply_details = (error as ApiException)?.Details" in eco
