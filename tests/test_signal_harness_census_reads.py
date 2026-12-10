"""Signal harness getters cannot abort a sheet census (SCH-HARNESS-READ1).

A sheet holding a signal harness made `sheets apply` roll back at phase inspect-readback with
0x8000FFFF E_UNEXPECTED (BENCH1 B2): the eSignalHarness branches read the native getters unguarded, while
every other kind's graphical reads sit in a catch. Each signal-harness getter now runs through
SignalHarnessRead, which records "<getter>: <error>" in read_errors and leaves the field empty, so one
failing getter is named instead of aborting the census, the state encoder or the script receipt. Live on par4
(B2e) the failing getter was ISchSignalHarness.GetState_HarnessType; the SDK IHarnessTypeHolder getter failed live
too (COMException 0x00000000) and is not tried (a C# type test on a COM object always succeeds, SCH-HARNESS-READ3),
so a type the getter does not read is reported absent with a reason naming both failed routes."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SCHEMATIC = (PLUGIN / "SchematicActions.cs").read_text(encoding="utf-8")
STATE = (PLUGIN / "SchematicStateActions.cs").read_text(encoding="utf-8")
SCRIPT = (PLUGIN / "SystemScriptActions.cs").read_text(encoding="utf-8")

GETTERS = ("GetState_VerticesCount", "GetState_Vertex", "GetState_LineWidth", "GetState_HarnessType")
GRAPHICAL = ("GetState_Location", "GetState_Color", "GetState_AreaColor")


def _body(source: str, marker: str) -> str:
    start = source.index(marker)
    return source[start:source.index("\n    }\n", start)]


def _signal_branch(source: str, marker: str) -> str:
    body = _body(source, marker)
    start = body.index('"eSignalHarness")')
    return body[start:body.index("\n        }\n", start)]


def _unguarded(text: str, getters) -> list[str]:
    """Native getter calls on a signal-harness receiver that are not the read lambda of SignalHarnessRead."""
    bad = []
    for getter in getters:
        for match in re.finditer(rf"\b(signal|signalGraphical)\.{getter}\(", text):
            head = text[max(0, match.start() - 160):match.start()]
            if f'SignalHarnessRead(readErrors, "{getter}' not in head:
                bad.append(getter)
    return bad


def test_read_helper_names_the_getter_and_never_throws_a_com_failure():
    helper = _body(SCHEMATIC, "internal static T SignalHarnessRead<T>(")
    assert "catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidCastException" in helper
    assert "errors.Add($\"{getter}: " in helper and "return default!" in helper


def test_census_detail_reads_every_signal_harness_getter_through_the_helper():
    branch = _signal_branch(SCHEMATIC, "private static object PrimitiveDetail(")
    assert not _unguarded(branch, GRAPHICAL)
    detail = _body(SCHEMATIC, "private static object SignalHarnessDetail(")
    assert not _unguarded(detail, GETTERS)
    assert "read_errors = readErrors" in detail
    # Identifier, description, unique id and the native export of a signal harness are guarded too.
    primitive = _body(SCHEMATIC, "private static object PrimitiveDetail(")
    for getter in ("GetState_IdentifierString", "GetState_DescriptionString", "GetState_UniqueId", "ExportToParameters"):
        assert f'SignalHarnessRead(readErrors, "{getter}"' in primitive, getter


def test_harness_type_reads_one_native_route_and_names_both_failed_routes_when_absent():
    body = _body(SCHEMATIC, "internal static (string? Type, string? Source, string? Absent) SignalHarnessType(")
    first = body.index('SignalHarnessRead(errors, "ISchSignalHarness.GetState_HarnessType", () => (Ok: true, Value: signal.GetState_HarnessType()))')
    # The IHarnessTypeHolder route failed live and a COM type test cannot select it: no type test, no call.
    assert "IHarnessTypeHolder" not in body.replace("HarnessTypeHolderLiveFailure", "")
    assert first < body.index("errors.Add(HarnessTypeHolderLiveFailure);")
    assert 'return (null, null, string.Join("; ", errors));' in body
    assert 'HarnessTypeHolderLiveFailure = "IHarnessTypeHolder.GetState_HarnessType: failed live (COMException 0x00000000' in SCHEMATIC
    detail = _body(SCHEMATIC, "private static object SignalHarnessDetail(")
    assert "harness_type_source = harnessType.Source" in detail and "harness_type_absent = harnessType.Absent" in detail
    encoder = _body(STATE, "private static JsonObject? EncodeDocumentKind(")
    assert "SchematicActions.SignalHarnessType(signal)" in encoder
    assert 'if (harnessType.Absent is not null)' in encoder


def test_state_encoder_reads_signal_harness_getters_through_the_helper():
    assert not _unguarded(_signal_branch(STATE, "private static JsonObject? EncodeDocumentKind("), GETTERS)
    assert not _unguarded(_signal_branch(STATE, "private static JsonObject MergeCommon("), GRAPHICAL)
    # read_errors joins the state only when a getter failed, so healthy state addresses do not move.
    assert 'if (readErrors.Count > 0)' in _body(STATE, "private static JsonObject? EncodeDocumentKind(")


def test_script_receipt_geometry_guards_signal_harness_vertices():
    geometry = _body(SCRIPT, "private static string? SchGeometry(")
    assert "catch (Exception e) when (e is InvalidCastException or System.Runtime.InteropServices.COMException)" in geometry
    assert '"eSignalHarness" when value is SCHInterfaces.ISchSignalHarness signal' in geometry
