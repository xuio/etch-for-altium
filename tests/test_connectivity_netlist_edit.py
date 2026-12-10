"""Netlist editing in pcb.connectivity: merge-nets, remove-net, remove-empty-nets and assign-copper-nets (netlist from
connected copper). The flood is CopperNetFloodCore, checked here on values through ProviderDataCli; the operation wiring
is checked on the source."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from test_copper_inspect import CLI

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/ConnectivityActions.cs").read_text(encoding="utf-8")


def flood(tmp_path: Path, shapes: list[dict], only: list[str] | None = None) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "flood.json"
    document: dict = {"shapes": shapes}
    if only is not None:
        document["only"] = only
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "copper-net-flood", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def track(id: str, x1, y1, x2, y2, layer=1, net=None, hw=5):
    return {"id": id, "kind": "track", "layer": layer, "net": net, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "hw": hw}


def pad(id: str, x1, y1, x2, y2, net, layer=1, multi=False):
    return {"id": id, "kind": "pad", "layer": layer, "multi": multi, "net": net, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "rect": True}


def via(id: str, x, y, net=None, size=20):
    return {"id": id, "kind": "via", "layer": 74, "multi": True, "net": net, "x1": x, "y1": y, "x2": x, "y2": y, "hw": size / 2}


def test_free_copper_takes_the_net_through_a_chain_across_layers(tmp_path: Path) -> None:
    shapes = [
        pad("P1", 0, 0, 20, 20, "GND"),
        track("T1", 10, 10, 100, 10),                   # starts inside the pad
        via("V1", 100, 10),                             # at the track end
        track("T2", 100, 10, 100, 200, layer=32),       # bottom layer, joined by the via
        track("T3", 500, 500, 600, 500),                # touches nothing
    ]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["T1", "GND"], ["T2", "GND"], ["V1", "GND"]]
    assert out["conflicts"] == [] and out["free_unreached"] == 1


def test_free_copper_between_two_nets_is_a_conflict_and_stays_free(tmp_path: Path) -> None:
    shapes = [pad("A", 0, 0, 20, 20, "N1"), pad("B", 200, 0, 220, 20, "N2"), track("T", 10, 10, 210, 10)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [] and out["conflicts"] == [{"ids": ["T"], "nets": ["N1", "N2"]}]


def test_touching_netted_copper_never_joins_two_nets(tmp_path: Path) -> None:
    shapes = [track("A", 0, 0, 100, 0, net="N1"), track("B", 50, -50, 50, 50, net="N2"), track("F", 100, 0, 200, 0)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["F", "N1"]] and out["conflicts"] == []


def test_other_layer_and_crossing_segments(tmp_path: Path) -> None:
    shapes = [track("A", 0, 0, 100, 100, net="N1"), track("X", 0, 100, 100, 0), track("Y", 0, 100, 100, 0, layer=2)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["X", "N1"]] and out["free_unreached"] == 1


def test_nets_filter_limits_the_assignments(tmp_path: Path) -> None:
    shapes = [pad("A", 0, 0, 20, 20, "N1"), track("T1", 10, 10, 50, 10), pad("B", 300, 0, 320, 20, "N2"), track("T2", 310, 10, 350, 10)]
    out = flood(tmp_path, shapes, only=["N2"])
    assert out["assignments"] == [["T2", "N2"]]


def test_arc_chords_share_one_id(tmp_path: Path) -> None:
    shapes = [pad("A", 0, 0, 20, 20, "N1"), track("ARC", 10, 10, 60, 10), track("ARC", 60, 10, 60, 60), track("T", 60, 60, 60, 100)]
    out = flood(tmp_path, shapes)
    assert out["assignments"] == [["ARC", "N1"], ["T", "N1"]]


@pytest.mark.parametrize("kind", ["merge-nets", "remove-net", "remove-empty-nets", "assign-copper-nets"])
def test_operation_is_validated_targeted_applied_and_read_back(kind: str) -> None:
    assert SOURCE.count(f'"{kind}"') >= 3, kind


def test_whole_board_operations_run_alone_and_bind_their_effects_into_the_plan() -> None:
    assert "CONNECTIVITY_OPERATION_MUST_RUN_ALONE" in SOURCE
    assert "operations = values,\n            effects\n" in SOURCE
    assert 'wrapper.GetProperty("plan").GetProperty("effects")' in SOURCE


def test_remove_net_refuses_a_net_with_members() -> None:
    assert '"NET_NOT_EMPTY"' in SOURCE


def test_merge_target_is_the_kept_net_not_the_from_list() -> None:
    # "from" is an array for merge-nets: reading it as a string failed the apply after the mutation (rolled back live).
    assert 'JsonFields.String(op, "into") ?? JsonFields.String(op, "from")' in SOURCE


def rules(tmp_path: Path, document: dict) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "rules.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "net-edit-rules", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


GUID = "{865C495B-27B9-4DF0-B072-B0B8D3E72873}"


def test_source_is_named_by_exactly_one_of_unique_id_or_guid(tmp_path: Path) -> None:
    assert rules(tmp_path, {"op": "source", "unique_id": "ABCDEFGH"}) == {"field": "unique_id", "value": "ABCDEFGH", "key": "uid:ABCDEFGH"}
    by_guid = rules(tmp_path, {"op": "source", "guid": GUID})
    assert by_guid["field"] == "guid" and by_guid["value"] == "865c495b-27b9-4df0-b072-b0b8d3e72873"
    assert rules(tmp_path, {"op": "source", "guid": GUID.lower().strip("{}")})["value"] == by_guid["value"]
    assert rules(tmp_path, {"op": "source"}) == {"error": "CONVERT_SOURCE_IDENTITY"}
    assert rules(tmp_path, {"op": "source", "unique_id": "ABCDEFGH", "guid": GUID}) == {"error": "CONVERT_SOURCE_IDENTITY"}
    for bad in ["", "not-a-guid", "{00000000-0000-0000-0000-000000000000}"]:
        assert rules(tmp_path, {"op": "source", "guid": bad}) == {"error": "CONVERT_SOURCE_GUID_INVALID"}, bad


def test_source_by_fingerprint_is_the_reopen_stable_locator_hash(tmp_path: Path) -> None:
    fp = "A7E82A8D686532778B6E6BD971396A1A1B27314D80FB4BE50C6A1B4C2D0D98EE"
    assert rules(tmp_path, {"op": "source", "fingerprint": fp}) == {"field": "fingerprint", "value": fp.lower(), "key": "fp:" + fp.lower()}
    assert rules(tmp_path, {"op": "source", "fingerprint": fp, "guid": GUID}) == {"error": "CONVERT_SOURCE_IDENTITY"}
    for bad in ["", fp[:-1], fp[:-1] + "g"]:
        assert rules(tmp_path, {"op": "source", "fingerprint": bad}) == {"error": "CONVERT_SOURCE_FINGERPRINT_INVALID"}, bad


def test_member_key_is_unique_id_else_geometry_never_guid(tmp_path: Path) -> None:
    # guids regenerate on every open (live 1.8.6), so receipts key members by unique id or net-independent geometry
    assert rules(tmp_path, {"op": "member-key", "unique_id": "U1", "geometry_key": "3:74:1,2,3,4"})["key"] == "uid:U1"
    assert rules(tmp_path, {"op": "member-key", "unique_id": "", "geometry_key": "3:74:1,2,3,4"})["key"] == "geo:3:74:1,2,3,4"
    assert rules(tmp_path, {"op": "member-key", "guid": GUID})["key"] is None


def test_merge_replan_converges_only_when_every_former_member_is_on_the_target(tmp_path: Path) -> None:
    members = ["uid:A", "guid:865c495b-27b9-4df0-b072-b0b8d3e72873"]
    on_target = {"uid:A": "NetC18_2", "guid:865c495b-27b9-4df0-b072-b0b8d3e72873": "netc18_2"}

    def decide(**kw) -> str:
        return rules(tmp_path, {"op": "replan", "into": "NetC18_2", **kw})["decision"]

    assert decide(from_present=True, former_members=members, nets=on_target) == "Plan"
    assert decide(from_present=False, former_members=members, nets=on_target) == "AlreadyMerged"
    # fail closed: no receipt members, one member elsewhere, one member gone
    assert decide(from_present=False, nets=on_target) == "NetNotFound"
    assert decide(from_present=False, former_members=[], nets=on_target) == "NetNotFound"
    assert decide(from_present=False, former_members=members, nets={**on_target, "uid:A": "GND"}) == "NetNotFound"
    assert decide(from_present=False, former_members=members + ["uid:GONE"], nets=on_target) == "NetNotFound"


CONVERT = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbConvertActions.cs").read_text(encoding="utf-8")


def test_convert_names_its_source_by_unique_id_or_guid_everywhere() -> None:
    # plan (Effect) and apply (Execute) resolve the source through FindSource; every operation kind accepts "guid".
    assert CONVERT.count("FindSource(board, objects, op)") == 2
    assert CONVERT.count('"unique_id", "guid", "fingerprint"') == 3
    assert "locator.fingerprint_sha256 == sourceRef.Value" in CONVERT and '"geo:" + GeoKey(source)' in CONVERT
    assert "NetEditRulesCore.Source(" in CONVERT and "PRIMITIVE_ID_AMBIGUOUS" in CONVERT


def test_convert_readback_and_replan_converge() -> None:
    # removed objects are checked by their key (uid: or guid:), created ones by unique id or geometry
    assert 'removed.GetProperty("key")' in CONVERT and "FindByGeometry(afterBoard, after, c)" in CONVERT
    assert CONVERT.count("already_applied = true") == 3 and 'effect.TryGetProperty("already_applied", out _)' in CONVERT
    # receipt carries the created geometry key; a re-plan passes it back as applied_geometry (pad-to-via / via-to-pad)
    assert 'created_geometry = createdGeometry' in CONVERT and 'geometry_key = "geo:" + GeoKey(hit)' in CONVERT
    assert CONVERT.count('"fingerprint", "applied_geometry"') == 2 and "NetEditRulesCore.ConvertReplanDecision(" in CONVERT


def test_convert_replan_by_receipt_geometry_converges_and_refuses_ambiguity(tmp_path: Path) -> None:
    def decide(key, matches, object_id=3):
        doc = {"op": "convert-replan", "replacement_object_id": object_id, "matches": matches}
        if key is not None:
            doc["applied_geometry"] = key
        return rules(tmp_path, doc).get("decision") or rules(tmp_path, doc)["error"]
    via = "geo:3:74:1000,2000,3000,4000"
    assert decide(via, 1) == "AlreadyApplied"
    assert decide(via, 2) == "Ambiguous"
    assert decide(via, 0) == "NotFound"
    assert decide(None, 1) == "NotFound"  # no receipt key: fail closed as before
    assert decide(via, 1, object_id=2) == "NotFound"  # key of another object type
    for bad in ["", "3:74:1,2,3,4", "geo:3:74:1,2,3", "geo:x:74:1,2,3,4"]:
        assert decide(bad, 1) == "CONVERT_APPLIED_GEOMETRY_INVALID", bad


def test_merge_replan_uses_the_receipt_members_and_apply_skips_merged_nets() -> None:
    assert "MemberKey(v.GetState_UniqueId(), PcbConvertActions.GeoKey(v))" in SOURCE
    assert '"former_members"' in SOURCE and "NetEditRulesCore.Replan(false, into" in SOURCE
    assert 'former_members = phase == "merge-nets"' in SOURCE and "already_merged = " in SOURCE


def test_convert_execute_never_type_tests_a_new_object_against_another_interface() -> None:
    # live 2026-12-09: `case PCB.IPCB_Via` on a new pad raised "Interface not supported" and rolled via-to-pad back
    assert "case PCB.IPCB_Via" not in CONVERT and "switch (family)" in CONVERT


def test_via_mask_round_trip_rules(tmp_path: Path) -> None:
    def mask(**doc):
        out = rules(tmp_path, {"op": "via-mask", **doc})
        return out.get("error") or out
    tented = mask(mode="rule", tenting_top=True, tenting_bottom=True)
    assert tented == {"mode": "rule", "expansion_nm": 0, "tenting_top": True, "tenting_bottom": True, "from_hole_edge": False}
    assert mask(mode="manual", expansion_nm=-25400, tenting_top=False, tenting_bottom=False, from_hole_edge=True)["expansion_nm"] == -25400
    assert mask(mode="rule", expansion_nm=5000, tenting_top=False, tenting_bottom=False)["expansion_nm"] == 0  # only manual keeps it
    for bad in [dict(mode="open", tenting_top=True, tenting_bottom=True), dict(mode="rule", tenting_top=True),
                dict(mode="manual", tenting_top=True, tenting_bottom=True), dict(mode="manual", expansion_nm=20_000_000, tenting_top=True, tenting_bottom=True)]:
        assert mask(**bad) == "CONVERT_VIA_MASK_INVALID", bad


def test_via_to_pad_records_and_pad_to_via_restores_the_via_mask() -> None:
    # via-to-pad: the plan effect and the receipt carry the removed via's mask; pad-to-via takes it back (via_mask) and the
    # created via gets it before it is added; the reopen readback compares it (CONVERT_READBACK_MISMATCH otherwise).
    assert "via_mask = MaskJson(ReadViaMask(via))" in CONVERT
    assert '"fingerprint", "applied_geometry", "via_mask")' in CONVERT and "via_mask = MaskJson(restoreMask)" in CONVERT
    assert "SetViaMask(via, ParseViaMask(mask))" in CONVERT and "NetEditRulesCore.ViaMaskMatches(mask, actualMask)" in CONVERT
    assert "via_mask = mask is null ? null : MaskJson(mask)" in CONVERT
    assert CONVERT.index("SetViaMask(via, ParseViaMask(mask))") < CONVERT.index("board.AddPCBObject(value)")


def test_no_change_rules(tmp_path: Path) -> None:
    def no_change(**doc):
        return rules(tmp_path, {"op": "no-change", **doc})["no_change"]
    assert no_change(kind="assign-copper-nets", assignment_count=0) is True
    assert no_change(kind="assign-copper-nets", assignment_count=2) is False
    assert no_change(kind="remove-empty-nets", net_count=0) is True
    assert no_change(kind="remove-empty-nets", net_count=1) is False
    assert no_change(kind="via-to-pad", already_applied=True) is True
    assert no_change(kind="merge-nets") is False and no_change(kind="outline") is False


def test_apply_with_zero_effective_change_writes_nothing() -> None:
    conn = (ROOT / "native/managed-plugin/src/Etch.Plugin/ConnectivityActions.cs").read_text(encoding="utf-8")
    apply = conn[conn.index("internal static object Apply("):]
    assert apply.index('status = "unchanged"') < apply.index("var backup = Backup(path);") < apply.index('document.DoSafeFileSave("")')
    assert "output_sha256 = inputHash" in apply and "plannedOps.Length > 0" in apply
    convert = CONVERT[CONVERT.index("internal static object Apply("):]
    assert convert.index('status = "unchanged"') < convert.index("var backup = ConnectivityActions.Backup(path);") < convert.index('document.DoSafeFileSave("")')


def test_geometry_keyed_shape_is_read_back_by_geometry(tmp_path: Path) -> None:
    def match(id, family="arc", layer=1, box=(46796261, 45994095, 47111221, 46309055)):
        return rules(tmp_path, {"op": "shape-match", "id": id, "family": family, "layer": layer, "x1": box[0], "y1": box[1], "x2": box[2], "y2": box[3]})
    key = "arc@1:46796261,45994095,47111221,46309055"
    assert match(key)["matches"] is True
    assert match(key + "#2")["matches"] is True
    assert match(key, box=(46796265, 45994095, 47111221, 46309055))["matches"] is True  # 4 coords
    assert match(key, box=(46796266, 45994095, 47111221, 46309055))["matches"] is False
    assert match(key, family="track")["matches"] is False and match(key, layer=32)["matches"] is False
    assert match("OJMHAVSS") == {"geometry": False}
    assert "ShapesAt(objects, key, 4)" in SOURCE and "shape.Count == 1" in SOURCE



def test_assign_copper_nets_assigns_tracks_vias_and_pads_only(tmp_path: Path) -> None:
    # Live NETEDIT5: a netted outline arc was gone after save/reopen, so free shapes (arcs, fills) are not assigned.
    def supported(family):
        return rules(tmp_path, {"op": "assign-supported", "family": family})["supported"]
    assert [supported(f) for f in ("track", "via", "pad")] == [True, True, True]
    assert [supported(f) for f in ("arc", "fill", "region", "")] == [False, False, False, False]


def test_reassign_adds_only_identified_or_component_primitives_to_net_members(tmp_path: Path) -> None:
    # Live B11-ASSIGN-READBACK (PCB-LIVE2): net.AddPCBObject on free route copper without a unique id (outline tracks)
    # made the save drop the tracks; the reopened board had no shape within 1000 coords. Such copper keeps its net by
    # SetState_Net alone; pads (component members, #60) and identified primitives still join the member list.
    def add(has_uid, in_component, member):
        return rules(tmp_path, {"op": "net-member-add", "has_unique_id": has_uid, "in_component": in_component, "member": member})["add"]
    assert add(False, False, False) is False
    assert add(True, False, False) is True
    assert add(False, True, False) is True
    assert add(True, True, False) is True
    assert [add(u, c, True) for u in (False, True) for c in (False, True)] == [False] * 4


def test_reassign_recreates_free_copper_without_a_unique_id(tmp_path: Path) -> None:
    # Live B11-FIX1/FIX2: free route copper without a unique id kept its geometry but lost the net on save, with
    # SetState_Net alone and with a minted id plus net member (Idea B, refuted). B11-FIX3 (Idea A): such copper is
    # replaced by a replica whose net is set before board.AddPCBObject (the canonical creation order).
    def recreate(has_uid, in_component):
        return rules(tmp_path, {"op": "net-member-recreate", "has_unique_id": has_uid, "in_component": in_component})["recreate"]
    assert recreate(False, False) is True
    assert recreate(True, False) is False and recreate(False, True) is False and recreate(True, True) is False
    conn = (ROOT / "native/managed-plugin/src/Etch.Plugin/ConnectivityActions.cs").read_text(encoding="utf-8")
    assert "MintUniqueId" not in conn and "board.RemovePCBObject(primitive);" in conn


def test_readback_accepts_a_track_split_into_collinear_pieces(tmp_path: Path) -> None:
    # Live B11-FIX4 (par4): the replica of a straight track that another track ends on came back from
    # board.AddPCBObject as two collinear tracks split at that point, both with the assigned net; the readback looked
    # for the planned single-track key and failed. Pieces that tile the planned rectangle (same minor-axis bounds,
    # inside it, no gap) stand in for it; a diagonal track, a gap or an off-axis piece do not.
    tid = "track@1:42194253,48650945,42667953,48690315"
    def pieces(rects, id=tid):
        return rules(tmp_path, {"op": "split-pieces", "id": id, "rects": rects})["pieces"]
    left, right = [42194253, 48650945, 42450788, 48690315], [42411418, 48650945, 42667953, 48690315]
    assert pieces([left, right]) == [0, 1]
    assert pieces([[42381103, 48424410, 42481103, 48720630], right, left]) == [1, 2]
    assert pieces([left]) is None and pieces([right]) is None
    assert pieces([left, [42460000, 48650945, 42667953, 48690315]]) is None
    assert pieces([left, [42411418, 48650900, 42667953, 48690315]]) is None
    assert pieces([[0, 0, 50, 50], [40, 40, 100, 100]], "track@1:0,0,100,100") is None
    conn = (ROOT / "native/managed-plugin/src/Etch.Plugin/ConnectivityActions.cs").read_text(encoding="utf-8")
    assert "ProviderData.NetEditRulesCore.SplitPieces(" in conn


def test_apply_refuses_free_shape_assignments_before_any_write() -> None:
    conn = (ROOT / "native/managed-plugin/src/Etch.Plugin/ConnectivityActions.cs").read_text(encoding="utf-8")
    assert "unsupported_free_shape = rows.Where(v => !ProviderData.NetEditRulesCore.AssignSupported(v.family))" in conn
    assert "assignments = assignable," in conn and "assigned_count = assignable.Length," in conn
    apply = conn[conn.index("internal static object Apply("):]
    assert apply.index("RefuseFreeShapeAssignments(plannedEffects);") < apply.index('status = "unchanged"') < apply.index("var backup = Backup(path);")
    refuse = conn[conn.index("private static void RefuseFreeShapeAssignments("):conn.index("private static bool NoChangeEffect(")]
    assert '"ASSIGN_COPPER_FREE_SHAPE_UNSUPPORTED"' in refuse and '"unsupported_free_shape", "assignments"' in refuse
