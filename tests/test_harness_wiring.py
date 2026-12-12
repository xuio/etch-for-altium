"""Harness wiring diagram content: the action source (HarnessWiringActions.cs) and the two-board planner."""
from pathlib import Path

import pytest

from etch_for_altium.harness_wiring import MIL, PITCH, apply_params, plan_from_harnesses

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "HarnessWiringActions.cs").read_text()


def _apply_body() -> str:
    return SOURCE[SOURCE.index("internal static object Apply("):SOURCE.index("private const string Authority")]


def test_writes_through_the_typed_schematic_sdk_only():
    for object_id in ("eHarnessComponent", "eHarnessPin", "eHarnessWire"):
        assert f'AltiumEnum.Value<SCH.TObjectId>("{object_id}")' in SOURCE
    assert "wiring.RegisterSchObjectInContainer(component);" in SOURCE
    assert "wiring.RegisterSchObjectInContainer(wire);" in SOURCE
    assert 'document.DoSafeFileSave("");' in SOURCE
    for forbidden in ("ReOverlay", "File.WriteAllBytes", "File.WriteAllText", "SendInput", "PostMessage", "RunProcess"):
        assert forbidden not in SOURCE, forbidden


def test_apply_is_hash_bound_with_backup_rollback_and_idempotence():
    body = _apply_body()
    assert '"NATIVE_STATE_STALE"' in body and '"UNSAVED_DOCUMENT_CHANGES"' in body
    assert body.index("Matches(before, connectors, wires).Count == 0") < body.index("File.Copy(path, backup, false);")
    assert 'status = "unchanged"' in body
    assert "File.Copy(backup, path, true);" in body and '"ROLLBACK_FAILED"' in body
    # Readback after close/reopen must match, else the apply fails (and rolls back).
    assert body.index('ClosePath(client, path);') < body.index("var after = ReadContent(client, path);")
    assert '"HARNESS_WIRING_READBACK_MISMATCH"' in body


def test_apply_failure_replies_rolled_back_with_verdict_instead_of_rethrowing():
    # ROLLBACKSITES1: a fault (readback mismatch, native error) restores the WirDoc and answers
    # HARNESS_WIRING_APPLY_ROLLED_BACK with the verdict; the raw apply error is never rethrown.
    body = _apply_body()
    catch = body[body.index("catch (Exception error)"):]
    assert "if (error is ApiException) throw;" not in catch
    assert '"HARNESS_WIRING_APPLY_FAILED"' not in body
    clear = catch.index("IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);")
    close = catch.index("ClosePath(client, path);")
    restore = catch.index("File.Copy(backup, path, true);")
    hashed = catch.index('throw new IOException("restored hash mismatch")')
    assert clear < close < restore < hashed < catch.index("reloaded &= priorDoc.ReloadRestored(client);")
    reply = catch[catch.index('"HARNESS_WIRING_APPLY_ROLLED_BACK"'):]
    reply = reply[:reply.index("});")]
    for field in ("rollback_verified = rollbackVerified", "reloaded,", "phase,", "code = (error as ApiException)?.Code",
                  "details = (error as ApiException)?.Details", "error_type =", "hresult =", "backup_cleanup = backupCleanup",
                  "backup_path ="):
        assert field in reply, field
    # Success keeps its backup; only the rolled-back path runs the cleanup.
    success = body[body.index('status = "applied"'):body.index("catch (Exception error)")]
    assert "backup," in success and "RollbackBackupCleanup" not in success


def test_apply_refuses_a_wiring_diagram_outside_a_harness_project_before_any_write():
    # HARNESS-WIRE-ENDPOINTS-NULL: Altium's harness engine models a WirDoc only in a .PrjHar or as a free
    # document; in a .PrjPcb its wire ends stay unconnected, so the apply refuses before it touches the file.
    body = _apply_body()
    guard = body.index("RequireSupportedWiringProject(UnsupportedWiringProject(path), path);")
    assert guard < body.index("var before = ReadContent(client, path);") < body.index("File.Copy(path, backup, false);")
    helper = SOURCE[SOURCE.index("internal static string? UnsupportedWiringProject("):]
    assert '".PrjHar"' in helper and "DM_LogicalDocuments(project," in helper
    require = SOURCE[SOURCE.index("internal static void RequireSupportedWiringProject("):]
    assert '422, "HARNESS_WIRING_PROJECT_UNSUPPORTED"' in require and "Free Documents" in require


def test_readback_checks_altiums_connectivity_and_text_positions():
    matches = SOURCE[SOURCE.index("private static List<object> Matches("):]
    assert '"connectivity"' in matches and "actual.End1Connected, actual.End2Connected" in matches
    assert '"designator location"' in matches and '"label location"' in matches


def test_readback_compiles_before_reading_connectivity():
    # Wire ends and pin wire lists are compile output (Altium clears them on reopen); read them only after a compile.
    reader = SOURCE[SOURCE.index("internal static HarnessContent ReadContent(IClient client"):SOURCE.index("internal static HarnessContent ReadContent(SCH.ISch_Document")]
    assert "CompileConnectivity(" in reader
    assert reader.index("CompileConnectivity(") < reader.index("ReadContent(document, kind)")
    compile_ = SOURCE[SOURCE.index("private static HarnessCompile CompileConnectivity("):]
    assert "DM_ScrapCompile(true)" in compile_
    assert "DM_Compile()" in compile_
    assert "SetModified(modified)" in compile_
    assert "HARNESS_READBACK_MUTATED_FILE" in compile_


def test_no_cross_kind_type_tests_on_altium_objects():
    # Altium 26.12 raises "Interface not supported" on a type test against an object of another kind:
    # dispatch on the object id, then cast.
    reader = SOURCE[SOURCE.index("internal static HarnessContent ReadContent(SCH.ISch_Document document"):SOURCE.index("private static string[] BundleEnds(")]
    assert " is SCH." not in reader and " as SCH." not in reader
    assert 'objectName == "eHarnessWire"' in reader
    assert " is SCH." not in SOURCE[SOURCE.index("private static (int X, int Y) PinEnd("):SOURCE.index("private static string ObjectName(")]


def test_registered_in_dispatch_worker_catalogue_and_mcp():
    assert '"harness.wiring.apply" => HarnessWiringActions.Apply(client, parameters),' in (PLUGIN / "ManagedActions.cs").read_text()
    assert "HarnessWiringActions.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    assert 'new("harness.wiring.apply", "harness-multiboard", "available", true,' in (PLUGIN / "CapabilityCatalog.cs").read_text()
    assert "'harness.wiring.apply'" in (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert "HarnessWiringActions.ReadContent(schematic, kind.Value.Kind)" in (PLUGIN / "HarnessDocumentActions.cs").read_text()


def test_render_accepts_harness_sheets_and_leases_them():
    render = (PLUGIN / "RenderActions.cs").read_text()
    assert 'path.EndsWith(".WirDoc", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".LdrDoc"' in render
    assert "if (harnessSheet)\n            AutomationModule.LeaseDocumentPaths([path]);" in render


def _inspection(entries, harness="I2C"):
    return {"definitions": [{"harness_id": harness, "entries": entries}]}


def _sheet(entries, harness="I2C"):
    return {"primitives": [{"specific": {"kind": "harness-connector", "name": harness,
                                         "entries": [{"name": entry} for entry in entries]}},
                           {"specific": {"kind": "wire"}}]}


def test_plan_joins_two_boards_pin_to_pin_with_stable_ids():
    plan = plan_from_harnesses([
        {"id": "Controller", "designator": "J1", "inspection": _inspection(["SDA", "SCL", "GND", "3V3"])},
        {"id": "Sensor", "designator": "J2", "inspection": _sheet(["3V3", "GND", "SCL", "SDA"])},
    ])
    left, right = plan["connectors"]
    assert (left["id"], left["designator"], left["side"]) == ("Controller_I2C", "J1", "right")
    assert (right["id"], right["designator"], right["side"]) == ("Sensor_I2C", "J2", "left")
    assert [pin["name"] for pin in left["pins"]] == ["3V3", "GND", "SCL", "SDA"]
    assert left["pitch_internal"] == PITCH and right["at_internal"][0] > left["at_internal"][0]
    assert [(w["from"], w["to"], w["designator"]) for w in plan["wires"]] == [
        (f"Controller_I2C.{n}", f"Sensor_I2C.{n}", f"W{n}") for n in range(1, 5)]
    assert all("color_name" not in wire for wire in plan["wires"])
    assert plan["unmatched"] == [] and plan["harnesses"] == ["I2C"]
    # Re-planning gives the same document (the action is idempotent by these ids).
    assert plan == plan_from_harnesses([
        {"id": "Controller", "designator": "J1", "inspection": _inspection(["3V3", "GND", "SCL", "SDA"])},
        {"id": "Sensor", "designator": "J2", "inspection": [_inspection([]), _sheet(["SDA", "SCL", "GND", "3V3"])]},
    ])


def test_plan_reports_entries_only_one_board_has_and_cycles_colours():
    plan = plan_from_harnesses([
        {"id": "A", "designator": "J1", "inspection": _inspection(["SDA", "SCL", "INT"])},
        {"id": "B", "designator": "J2", "inspection": _inspection(["SDA", "SCL"])},
    ], colors=["Red", "Black"])
    assert plan["unmatched"] == [{"board": "B", "harness": "I2C", "entry": "INT"}]
    assert [w["color_name"] for w in plan["wires"]] == ["Red", "Black"]
    assert [p["name"] for p in plan["connectors"][1]["pins"]] == ["SCL", "SDA"]
    assert {w["from"].split(".")[1] for w in plan["wires"]} == {"2", "3"}


def test_plan_needs_two_boards_with_a_shared_harness():
    with pytest.raises(ValueError):
        plan_from_harnesses([{"id": "A", "designator": "J1", "inspection": _inspection(["X"])}])
    with pytest.raises(ValueError):
        plan_from_harnesses([
            {"id": "A", "designator": "J1", "inspection": _inspection(["X"], "SPI")},
            {"id": "B", "designator": "J2", "inspection": _inspection(["X"], "I2C")},
        ])


def test_apply_params_binds_the_inspected_document():
    plan = plan_from_harnesses([
        {"id": "A", "designator": "J1", "inspection": _inspection(["SDA"])},
        {"id": "B", "designator": "J2", "inspection": _inspection(["SDA"])},
    ])
    params = apply_params(plan, "C:/work/Cable.WirDoc", "ab" * 32)
    assert set(params) == {"path", "expected_sha256", "connectors", "wires"}
    assert params["connectors"][0]["at_internal"][1] % MIL == 0
