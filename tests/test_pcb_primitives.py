"""Free PCB primitives (pcb.primitives.inspect / pcb.primitives.apply) and assembly designators
(pcb.assembly_designators.apply). The pure parts (AssemblyDesignatorFit, PrimitiveKeyLedger) are checked through
ProviderDataCli `pcb-primitives`; the Altium-bound wiring gets static checks here and a live check on a demo copy."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
ACTIONS = ("pcb.primitives.inspect", "pcb.primitives.apply", "pcb.assembly_designators.apply")


def run(tmp_path: Path, *extra: str, **document) -> dict:
    cli = ensure_cli()
    path = tmp_path / "pcb-primitives-input.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    result = subprocess.run(["dotnet", str(cli), "pcb-primitives", "--input", str(path), *extra], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def fit(tmp_path: Path, long_nm: int, short_nm: int, chars: int, **extra) -> dict:
    return run(tmp_path, op="fit", long_nm=long_nm, short_nm=short_nm, chars=chars, **extra)


def test_height_follows_the_short_side_on_long_bodies(tmp_path: Path) -> None:
    # SOIC-8 body 4.9 x 3.9 mm, "U12": half the short side would be 1.95 mm -> clamped to 1.0 mm.
    assert fit(tmp_path, 4_900_000, 3_900_000, 3) == {"height_nm": 1_000_000, "stroke_nm": 100_000}
    # 0805 body 2.0 x 1.25 mm, "C7": min(0.625 mm, 0.9*2.0/(0.8*2)=1.125 mm) = 0.625 mm.
    assert fit(tmp_path, 2_000_000, 1_250_000, 2)["height_nm"] == 625_000


def test_height_follows_the_long_side_for_long_designators(tmp_path: Path) -> None:
    # 1206 body 3.2 x 1.6 mm, "R1234": min(0.8 mm, 0.9*3.2/(0.8*5)=0.72 mm) = 0.72 mm.
    out = fit(tmp_path, 3_200_000, 1_600_000, 5)
    assert out == {"height_nm": 720_000, "stroke_nm": 72_000}


def test_height_and_stroke_are_clamped_on_tiny_bodies(tmp_path: Path) -> None:
    # 0201 body 0.6 x 0.3 mm: below the 0.2 mm floor -> 0.2 mm text, 0.05 mm stroke floor.
    assert fit(tmp_path, 600_000, 300_000, 4) == {"height_nm": 200_000, "stroke_nm": 50_000}
    # Empty designator counts as one character, zero-size body still yields the floor.
    assert fit(tmp_path, 0, 0, 0)["height_nm"] == 200_000


def test_match_tolerates_small_centre_offsets_and_equivalent_rotations(tmp_path: Path) -> None:
    base = [1_000_000, 2_000_000, 625_000, 90.0]
    assert fit(tmp_path, 1, 1, 1, expected=base, actual=[1_050_000, 1_950_000, 625_005, 450.0])["matches"] is True
    assert fit(tmp_path, 1, 1, 1, expected=[0, 0, 625_000, 0.0], actual=[0, 0, 625_000, 359.995])["matches"] is True
    assert fit(tmp_path, 1, 1, 1, expected=base, actual=[1_050_001, 2_000_000, 625_000, 90.0])["matches"] is False
    assert fit(tmp_path, 1, 1, 1, expected=base, actual=[1_000_000, 2_000_000, 625_011, 90.0])["matches"] is False
    assert fit(tmp_path, 1, 1, 1, expected=base, actual=[1_000_000, 2_000_000, 625_000, 270.0])["matches"] is False


def ledger(tmp_path: Path, *runs: dict) -> dict:
    board = tmp_path / "board" / "Demo.PcbDoc"
    board.parent.mkdir(exist_ok=True)
    return run(tmp_path, "--board", str(board), op="ledger", runs=list(runs))


def test_ledger_proves_the_same_key_across_runs(tmp_path: Path) -> None:
    out = ledger(
        tmp_path,
        {"place": [{"index": 7, "key": "logo", "kind": "text"}]},
        {"place": [{"index": 7, "key": "logo", "kind": "fill"}], "existing": {"7": 1}},
    )
    assert [r["decisions"] for r in out["runs"]] == [["free"], ["proven"]]
    assert all(r["written"] for r in out["runs"])
    path = Path(out["ledger_path"])
    assert path.parent.name == ".etch-primitive-keys" and path.name == "Demo.PcbDoc.json"
    assert out["sidecar"] is True
    assert json.loads(path.read_text())["entries"] == {"7": {"key": "logo", "kind": "fill"}}


def test_cross_run_collision_is_refused_never_replaced(tmp_path: Path) -> None:
    # Two different keys whose 16-bit ownership index collides: the second run must not replace the first object.
    out = ledger(
        tmp_path,
        {"place": [{"index": 4242, "key": "fid-a", "kind": "text"}]},
        {"place": [{"index": 4242, "key": "fid-b", "kind": "text"}], "existing": {"4242": 1}},
    )
    assert out["runs"][1] == {"decisions": ["collision"], "written": False}
    assert json.loads(Path(out["ledger_path"]).read_text())["entries"]["4242"]["key"] == "fid-a"


def test_owned_object_without_ledger_entry_is_unproven(tmp_path: Path) -> None:
    out = ledger(tmp_path, {"place": [{"index": 9, "key": "x", "kind": "region"}], "existing": {"9": 1}})
    assert out["runs"][0] == {"decisions": ["unproven"], "written": False}
    assert not Path(out["ledger_path"]).exists()


def test_removed_index_frees_the_key(tmp_path: Path) -> None:
    out = ledger(
        tmp_path,
        {"place": [{"index": 3, "key": "a", "kind": "text"}]},
        {"remove": [3]},
        {"place": [{"index": 3, "key": "b", "kind": "text"}]},
    )
    assert [r["decisions"] for r in out["runs"]] == [["free"], [], ["free"]]
    assert json.loads(Path(out["ledger_path"]).read_text())["entries"] == {"3": {"key": "b", "kind": "text"}}


def test_apply_refuses_unproven_keys_and_writes_the_ledger_after_readback() -> None:
    source = (PLUGIN / "PcbPrimitiveActions.cs").read_text(encoding="utf-8")
    assert '"PRIMITIVE_KEY_COLLISION"' in source and '"PRIMITIVE_KEY_UNPROVEN"' in source
    apply = source[source.index("internal static object Apply("):source.index("static void RequireProven(")]
    # Every placed key passes the ledger proof before any removal is planned.
    assert apply.index("RequireProven(ledger, spec.Index") < apply.index("toRemove.AddRange(existing)")
    # The ledger is written only after the reopen readback passed (inside the rollback scope).
    assert apply.index('"PRIMITIVES_READBACK_MISMATCH"') < apply.index("WriteLedger(") < apply.index("PcbTopologyActions.Rollback(")
    assert "ReadOnlyDocumentGuard.Begin" in source[source.index("internal static object Inspect("):source.index("internal static object Apply(")]


def test_actions_are_registered_everywhere() -> None:
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    dispatch = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium.etch_mcp_capabilities import ACTIONS as caps  # noqa: PLC0415

    for action in ACTIONS:
        assert f'new("{action}", "pcb"' in catalog
        assert action in caps
    assert caps["pcb.primitives.inspect"]["effect"] == "read"
    assert caps["pcb.primitives.apply"]["effect"] == caps["pcb.assembly_designators.apply"]["effect"] == "write-design"
    for action, method in zip(ACTIONS, ("Inspect", "Apply", "AssemblyApply")):
        assert f'"{action}" => PcbPrimitiveActions.{method}(client, parameters)' in dispatch
    assert "PcbPrimitiveActions.cs" in worker


def test_inspect_lists_dimensions_on_request_and_writes_stay_on_design_pcb() -> None:
    source = (PLUGIN / "PcbPrimitiveActions.cs").read_text(encoding="utf-8")
    state = (PLUGIN / "PcbDimensionState.cs").read_text(encoding="utf-8")
    # Opt-in kind: the default list stays the four placeable kinds, so existing callers get the same rows.
    assert 'static readonly string[] InspectKinds = [.. Kinds, "dimension", "keepout"];' in source
    assert 'var kinds = StringList(parameters, "kinds") ?? Kinds;' in source
    # apply validates against the placeable kinds only: dimensions are written through design.pcb (one way per result).
    apply = source[source.index("internal static object Apply("):]
    assert "InspectKinds" not in apply
    inspect = source[source.index("internal static object Inspect("):source.index("internal static object Apply(")]
    assert "PcbDimensionState.Compact(value, name, owned)" in inspect and "PcbDimensionState.Snapshot(" in inspect
    assert "PcbMirrorCodec.IsDimensionOwnershipIndex(value.GetState_UnionIndex())" in inspect
    compact = state[state.index("internal static JsonObject Compact("):state.index("internal static void Validate(")]
    # TextValue is in internal coordinates: lengths convert through NativeUnits; leader/center measure nothing.
    assert "NativeUnits.CoordToNanometers((int)Math.Round(measured))" in compact
    assert 'kindName is not ("eLeaderDimension" or "eCenterDimension")' in compact
    # Only enum members AD26 has (the surface probe demotes an action that names a missing one, e.g. TUnitStyle.eUnits).
    assert '"eUnits"' not in compact and '"eNoUnits"' in compact


def test_inspect_lists_keepouts_with_the_stable_id_unions_create_accepts() -> None:
    """Keepout tracks/arcs are not text/fill/region/coordinate, so the default inspect walk never lists them.
    Opt-in kind "keepout" lists free keepout primitives (PcbKeepoutState.IsKeepout, no component) with the same
    stable_id, so a keepout can be named in pcb.unions.create like a dimension."""
    source = (PLUGIN / "PcbPrimitiveActions.cs").read_text(encoding="utf-8")
    assert 'static readonly string[] InspectKinds = [.. Kinds, "dimension", "keepout"];' in source
    inspect = source[source.index("internal static object Inspect("):source.index("internal static JsonObject WithStableId(")]
    assert 'if (kinds.Contains("keepout"))' in inspect
    assert "PcbKeepoutState.IsKeepout(value) && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null" in inspect
    adds = [line.strip() for line in inspect.splitlines() if "rows.Add(" in line]
    assert adds[2].startswith("rows.Add(WithStableId(full ? PcbKeepoutState.Snapshot(")
    assert "ProviderData.PcbMirrorCodec.IsKeepoutOwnershipIndex(value.GetState_UnionIndex())" in inspect


def test_inspect_row_stable_id_is_the_id_unions_create_accepts() -> None:
    """Round trip: every pcb.primitives.inspect row (compact, full, dimension) carries `stable_id`, computed by the
    same RoomActions.StableId over the same PcbTopologyActions.Objects walk that pcb.unions.create matches its
    `stable_ids` against, so an inspect id passes the create member check (UNION_MEMBER_NOT_FOUND otherwise)."""
    source = (PLUGIN / "PcbPrimitiveActions.cs").read_text(encoding="utf-8")
    finish = (PLUGIN / "PcbBoardFinishActions.cs").read_text(encoding="utf-8")
    room = (PLUGIN / "RoomActions.cs").read_text(encoding="utf-8")
    inspect = source[source.index("internal static object Inspect("):source.index("internal static JsonObject WithStableId(")]
    adds = [line.strip() for line in inspect.splitlines() if "rows.Add(" in line]
    assert len(adds) == 3
    assert "WithStableId(RoomActions.PrimitiveDetail(context.Board, value), value)" in adds[0]
    assert ": Compact(" in adds[0]
    assert adds[1].startswith("rows.Add(WithStableId(full ? PcbDimensionState.Snapshot(")
    helper = source[source.index("internal static JsonObject WithStableId("):source.index("static object Compact(")]
    assert 'node["stable_id"] = RoomActions.StableId(value);' in helper
    compact = source[source.index("static object Compact("):]
    compact = compact[:compact.index("\n    }\n")]
    assert "var id = RoomActions.StableId(value);" in compact and '["stable_id"] = id' in compact
    # Inspect rows come from the topology walk ...
    assert "FreeCandidates(PCB.IPCB_Board board) => PcbTopologyActions.Objects(board)" in source
    # ... and unions.create resolves stable_ids on the same walk with the same function.
    create = finish[finish.index("internal static object UnionsCreate("):finish.index("internal static RT_PCB.IPCB_BoardUnionManager? UnionManager(")]
    assert '"stable_ids"' in create
    assert 'PcbTopologyActions.Objects(context.Board).Where(value => ids.Contains(RoomActions.StableId(value) ?? ""))' in create
    # Text and fill have no dedicated case: they take the bounding-rectangle default, never null on a readable object.
    stable = room[room.index("internal static string? StableId(PCB.IPCB_Primitive primitive)"):room.index("internal static string StableIdOf(")]
    assert '"eTextObject"' not in stable and '"eFillObject"' not in stable and '"eRegionObject"' in stable
    assert "default:" in stable and "BoundingRectangle(primitive)" in stable


def test_dimension_rows_report_raw_reference_anchors_and_opt_in_binding_probe() -> None:
    """C03-REF2: compact dimension rows carry the raw SDimensionReference.Anchor per reference (read only, never in
    the design.pcb geometry), and reference_probe adds a public-SDK References_IndexOf diagnostic under the guard."""
    source = (PLUGIN / "PcbPrimitiveActions.cs").read_text(encoding="utf-8")
    state = (PLUGIN / "PcbDimensionState.cs").read_text(encoding="utf-8")
    compact = state[state.index("internal static JsonObject Compact("):state.index("internal static JsonArray ReferenceProbe(")]
    assert "anchors.Add(reference.Anchor);" in compact and '["reference_anchors"] = anchors' in compact
    # The desired-state snapshot and its writable field list stay unchanged (a pulled anchor would fail Validate).
    snapshot = state[state.index("internal static JsonObject Snapshot("):state.index("internal static JsonObject Compact(")]
    assert "Anchor" not in snapshot
    assert "reference_anchors" not in state[state.index("private static readonly string[] GeometryFields"):state.index("private static readonly string[] AngularFields")]
    probe = state[state.index("internal static JsonArray ReferenceProbe("):state.index("internal static void Validate(")]
    assert "PCB.IPCB_DimensionHelper.References_IndexOf(dimension, candidate.Primitive, k)" in probe
    assert "Take(ProbeCandidateLimit)" in probe and "SetState" not in probe and "BeginModify" not in probe
    assert 'ProbeFamilies = ["eArcObject", "eTrackObject", "ePadObject", "eViaObject"]' in state
    assert "DefaultProbeIndices = [-1, 0, 1, 2, 3]" in state
    inspect = source[source.index("internal static object Inspect("):source.index("internal static JsonObject WithStableId(")]
    assert '"reference_probe", "probe_indices", "probe_tolerance_nm");' in inspect
    # The probe runs inside the read-only guard: Begin precedes it, Seal follows it.
    assert inspect.index("ReadOnlyDocumentGuard.Begin(") < inspect.index("PcbDimensionState.ReferenceProbe(") < inspect.index("guard.Seal(")
    options = source[source.index("internal static (int[] Indices, long ToleranceNm)? ProbeOptions("):]
    for code in ("REFERENCE_PROBE_OPTION_WITHOUT_PROBE", "REFERENCE_PROBE_NEEDS_DIMENSION_KIND", "REFERENCE_PROBE_INDICES_INVALID",
                 "REFERENCE_PROBE_TOLERANCE_INVALID"):
        assert code in options
    caps = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text(encoding="utf-8")
    entry = caps[caps.index("'pcb.primitives.inspect'"):caps.index("'pcb.query'")]
    assert '"reference_probe": "value"' in entry and '"probe_indices": "value"' in entry
