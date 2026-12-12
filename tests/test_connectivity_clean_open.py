"""pcb.connectivity.apply leaves the next read-only open clean, and refuses to move a pad off a net that still has copper on it.

Clean open: IPCB_Board.ConnectivelyValidateNets materialises a connection (ratsnest) object for every unrouted connection on
the board and the save wrote it; the next open's connectivity refresh replaced it and set the modified flag, so a read-only
inspection after any connectivity apply on a board with an unrouted connection failed READ_ONLY_INSPECTION_MUTATED_FILE. The
apply now analyses every net that owns a connection object (plus the touched nets) before the save.

Refusal: re-assigning a pad whose old net still has copper touching it shorts the two nets by construction. Plan and apply
refuse it with CONNECTIVITY_PRIMITIVE_HAS_ROUTED_COPPER (422) before anything is written; the contact geometry is the pure
PadCopperContactCore, checked here on values through ProviderDataCli."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from test_copper_inspect import CLI

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _section(text: str, start: str, end: str) -> str:
    begin = text.index(start)
    return text[begin:text.index(end, begin)]


def _source() -> str:
    return (PLUGIN / "ConnectivityActions.cs").read_text(encoding="utf-8")


def test_apply_analyses_every_net_with_a_connection_object_before_the_save():
    body = _section(_source(), "internal static object Apply(", "private static object[] Classes(")
    analyse = body.index("reanalyzedNets = PcbConnectionLines.ValidateNetsForSave(board, touchedNets, reanalyzeGeometry);")
    post = body.index("server.PostProcess();", analyse)
    save = body.index('document.DoSafeFileSave("");', post)
    assert analyse < post < save
    shared = (PLUGIN / "PcbConnectionLines.cs").read_text(encoding="utf-8")
    validate = _section(shared, "internal static string[] ValidateNetsForSave(", "/// <summary>ReanalyzeNetsOf for the components")
    assert validate.index("board.ConnectivelyValidateNets();") < validate.index(
        "return ReanalyzeNetsNamed(board, touchedNets.Concat(NetsWithConnectionLines(board)), geometry);")
    helper = _section(shared, "internal static string[] NetsWithConnectionLines(", "/// <summary>ReanalyzeNetsOf for the components")
    assert 'AltiumEnum.Value<PCB.TObjectId>("eConnectionObject")' in helper
    assert "RoomActions.NetName(primitive)" in helper and "PcbRuleActions.Objects(board)" in helper


def test_routed_pad_is_refused_in_the_plan_before_any_write():
    source = _source()
    plan = _section(source, "internal static object Plan(", "internal static object Apply(")
    assert plan.index("ValidateTargets(board, objects, values);") < plan.index("var plan = new")
    apply = _section(source, "internal static object Apply(", "private static object[] Classes(")
    # Apply re-plans first: the refusal is thrown before the backup, the open-document check and any mutation.
    assert apply.index("var planned = Plan(client, planParams, linksOnly);") < apply.index("var backup = Backup(path);")
    targets = _section(source, "private static void ValidateTargets(", "private static string? EffectiveNet(")
    assign = _section(targets, 'case "assign-primitive-net":', 'case "upsert-net-class":')
    order = [assign.index(step) for step in (
        'AltiumEnum.Value<PCB.TObjectId>("ePadObject")',
        "EffectiveNet(primitive, reassigned, renamed) is { Length: > 0 } oldNet",
        "copper ??= new RoutedCopper(board, objects);",
        "throw RoutedCopperRefusal(",
        'reassigned[uid] = RequiredString(op, "net");',
    )]
    assert order == sorted(order)
    refusal = _section(source, "private static ApiException RoutedCopperRefusal(", "private sealed class RoutedCopper")
    assert 'new ApiException(422, "CONNECTIVITY_PRIMITIVE_HAS_ROUTED_COPPER"' in refusal
    for field in ("old_net = oldNet", "new_net = newNet", "connected_copper = copper", "hint = "):
        assert field in refusal
    # A rename earlier in the job maps native names to current ones, so copper and pad compare in one name space.
    assert "renamed.TryAdd(RequiredString(op, \"from\"), RequiredString(op, \"to\"));" in targets


def test_routed_copper_reads_copper_only_and_uses_the_pure_contact_core():
    body = _section(_source(), "private sealed class RoutedCopper", "private static void ValidatePostconditions(")
    assert 'RoomActions.LayerKind(value) != "copper" || PcbKeepoutState.IsKeepout(value)' in body
    for call in ("PadCopperContactCore.TrackTouches(", "PadCopperContactCore.ViaTouches(", "PadCopperContactCore.RectsTouch(", "PadCopperContactCore.LayersShare("):
        assert call in body
    assert 'value.GetState_InPolygon() ? "pour" : family' in body


def run(tmp_path: Path, **document) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "contact.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "pad-copper-contact", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


PAD = [0, 0, 10, 6]   # corners in any order


def test_track_ending_on_inside_or_crossing_the_pad_touches(tmp_path):
    assert run(tmp_path, op="track", pad=PAD, ax=5, ay=3, bx=50, by=3, width=1)["touches"]          # ends inside
    assert run(tmp_path, op="track", pad=PAD, ax=-5, ay=3, bx=20, by=3, width=1)["touches"]         # crosses
    assert run(tmp_path, op="track", pad=[10, 6, 0, 0], ax=10, ay=8, bx=10, by=20, width=0)["distance"] == 2
    assert run(tmp_path, op="track", pad=PAD, ax=10, ay=8, bx=10, by=20, width=4)["touches"]        # edge within half width
    assert not run(tmp_path, op="track", pad=PAD, ax=10, ay=8, bx=10, by=20, width=3)["touches"]


def test_track_passing_a_corner_uses_the_true_distance(tmp_path):
    out = run(tmp_path, op="track", pad=PAD, ax=13, ay=6, bx=10, by=9, width=0)   # diagonal past the (10, 6) corner
    assert out["distance"] == pytest.approx((3 / 2) * 2 ** 0.5)
    assert not out["touches"]


def test_via_and_rectangle_contact(tmp_path):
    assert run(tmp_path, op="via", pad=PAD, cx=13, cy=3, diameter=6)["touches"]
    assert not run(tmp_path, op="via", pad=PAD, cx=13, cy=3, diameter=5.9)["touches"]
    assert run(tmp_path, op="via", pad=PAD, cx=5, cy=3, diameter=1)["touches"]
    assert run(tmp_path, op="rects", a=PAD, b=[10, 6, 20, 20])["touches"]                      # shared corner
    assert not run(tmp_path, op="rects", a=PAD, b=[10.5, 0, 20, 6])["touches"]


def test_layers_share_only_on_same_layer_or_multi_layer(tmp_path):
    assert run(tmp_path, op="layers", pad=1, copper=1, multi=74)["share"]
    assert run(tmp_path, op="layers", pad=74, copper=32, multi=74)["share"]
    assert run(tmp_path, op="layers", pad=1, copper=74, multi=74)["share"]
    assert not run(tmp_path, op="layers", pad=1, copper=32, multi=74)["share"]


def test_summary_counts_kinds_and_sorted_layers(tmp_path):
    out = run(tmp_path, op="summary", hits=[["track", "Top Layer"], ["via", "Multi-Layer"], ["track", "Top Layer"], ["arc", None]])
    assert out == {"count": 4, "by_kind": {"arc": 1, "track": 2, "via": 1}, "layers": ["Multi-Layer", "Top Layer"]}


def test_every_pcbdoc_writer_that_validates_connectivity_goes_through_the_shared_pre_save_step():
    # ConnectivelyValidateNets is what materialises the connection objects that a save writes and the next open replaces.
    # Outside the shared step only the read-only refresh may call it (it never saves).
    callers = sorted(path.name for path in PLUGIN.glob("*.cs") if "ConnectivelyValidateNets();" in path.read_text(encoding="utf-8"))
    assert callers == ["ConnectivityActions.cs", "PcbConnectionLines.cs"]
    refresh = _section(_source(), "internal static object RefreshConnectivity(", "internal static object Plan(")
    assert _source().count("ConnectivelyValidateNets();") == refresh.count("ConnectivelyValidateNets();") == 1
    assert "DoSafeFileSave" not in refresh

    room = (PLUGIN / "RoomActions.cs").read_text(encoding="utf-8")
    body = _section(room, "internal static object Apply(", "internal static object ApplyCutouts(")
    order = [body.index(step) for step in (
        "if (topologyChanged)",
        "reanalyzedNets = PcbConnectionLines.ValidateNetsForSave(board, [], reanalyzeGeometry);",
        "server.PostProcess();",
        "reanalyzedNets.Union(PcbConnectionLines.ReanalyzeNetsOfDesignators(board, placed, reanalyzeGeometry), StringComparer.Ordinal)",
        'document.DoSafeFileSave("");',
        "reanalyzed_nets = reanalyzedNets,",
    )]
    assert order == sorted(order)
    # pcb.cutouts.apply is the same writer.
    assert "return Apply(client, parameters);" in _section(room, "internal static object ApplyCutouts(", "internal static object Verify(")

    topology = (PLUGIN / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    body = _section(topology, "internal static object TeardropsApply(", "internal static object TestpointsInspect(")
    order = [body.index(step) for step in (
        'string[] reanalyzedNets = [];',
        "reanalyzedNets = PcbConnectionLines.ValidateNetsForSave(context.Board, [], reanalyzeGeometry);",
        "finally { context.Server.PostProcess(); }",
        "SaveReopen(client, context);",
        "reanalyzed_nets = reanalyzedNets,",
    )]
    assert order == sorted(order)
