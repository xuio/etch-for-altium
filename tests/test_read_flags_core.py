"""Unit tests of the pure decisions behind read-action flag restore, FILE_NOT_FOUND mapping, the rounded-pad Simple
switch, the group designator sizes and the no-op group re-plan (ProviderDataCli read-flags-check / groups-plan)."""

import copy
import math

from providerdata_cli import run_json
from test_pcb_groups import board, derived, plan_input, run

H = "a" * 64


def check(*cases):
    return run_json("read-flags-check", list(cases))


def test_refusal_reasons():
    assert check(
        {"kind": "refusal", "hash_before": H, "hash_after": H, "fingerprint_before": "1:x", "fingerprint_after": "1:x"},
        {"kind": "refusal", "hash_before": H, "hash_after": H.upper(), "fingerprint_before": "1:x", "fingerprint_after": "1:x"},
        {"kind": "refusal", "hash_before": None, "hash_after": H, "fingerprint_before": "1:x", "fingerprint_after": "1:x"},
        {"kind": "refusal", "hash_before": H, "hash_after": "b" * 64, "fingerprint_before": "1:x", "fingerprint_after": "1:x"},
        {"kind": "refusal", "hash_before": H, "hash_after": H, "fingerprint_before": None, "fingerprint_after": "1:x"},
        {"kind": "refusal", "hash_before": H, "hash_after": H, "fingerprint_before": "1:x", "fingerprint_after": "1:y"},
    ) == [None, None, "file-unreadable", "file-hash-changed", "in-memory-unverifiable", "in-memory-changed"]


def test_restore_allowlist():
    actions = ["pcb.connectivity.inspect", "pcb.drc", "pcb.components.validate_placement", "pcb.routing.context",
               "pcb.routing.quality", "design.state.inspect", "pcb.readouts.inspect", "pcb.inspect", "schematic.inspect",
               "multiboard.inspect", None]
    # pcb.readouts.inspect refreshes connectivity for its unrouted count (RO-BOARD4B: a board with open connections
    # failed READ_ONLY_INSPECTION_MUTATED_FILE)
    assert check(*({"kind": "restore_allowed", "action": a} for a in actions)) == [True] * 7 + [False] * 4


def test_restored_paths_merge_guard_and_job_restores_once():
    a, b = "C:\\w\\a.PcbDoc", "C:\\w\\b.SchDoc"
    assert check(
        {"kind": "restored_paths", "guard": [], "report": None},
        {"kind": "restored_paths", "guard": [a, a.upper()], "report": None},
        {"kind": "restored_paths", "guard": [a], "report": {"restored": [b, a], "kept_modified": []}},
        {"kind": "restored_paths", "guard": [], "report": {"restored": [], "kept_modified": [{"path": b, "reason": "file-hash-changed"}]}},
    ) == [[], [a], [a, b], []]


def test_quoted_path():
    assert check(
        {"kind": "quoted_path", "message": "Could not find a part of the path 'C:\\w\\a b.PcbDoc'."},
        {"kind": "quoted_path", "message": "Could not find file ''."},
        {"kind": "quoted_path", "message": "no quotes"},
    ) == ["C:\\w\\a b.PcbDoc", None, None]


def test_declared_paths_walk_path_keys_only_absolute_and_deduplicated():
    params = {"path": "C:\\w\\a.PcbDoc", "artifact_path": "C:\\w\\out.json", "name": "C:\\w\\n.SchDoc",
              "documents": [{"path": "c:\\W\\A.pcbdoc"}, {"path": "D:/x/s.SchDoc"}], "relative_path": "a.SchDoc",
              "share_path": "\\\\srv\\s\\b.SchDoc", "paths": ["C:\\w\\c.SchDoc", 3]}
    docs, every = check({"kind": "declared_paths", "params": params, "extensions": [".PcbDoc", ".SchDoc"]},
                        {"kind": "declared_paths", "params": params, "extensions": []})
    assert docs == ["C:\\w\\a.PcbDoc", "D:/x/s.SchDoc", "\\\\srv\\s\\b.SchDoc", "C:\\w\\c.SchDoc"]
    assert every == ["C:\\w\\a.PcbDoc", "C:\\w\\out.json", "D:/x/s.SchDoc", "\\\\srv\\s\\b.SchDoc", "C:\\w\\c.SchDoc"]


def test_missing_file_is_404_only_for_a_declared_path_of_a_read():
    declared = ["C:\\w\\in\\a.PcbDoc", "C:\\w\\out.json"]
    cases = [
        (True, "C:\\w\\in\\a.PcbDoc", True),
        (True, "c:/w/in/A.PCBDOC", True),
        (True, "C:\\w\\in", True),          # missing directory of a declared file
        (True, "C:\\w\\in2", False),        # sibling prefix is not the directory
        (True, "C:\\Temp\\backup.bak", False),  # internal file
        (True, "Some.Assembly.dll", False),  # assembly load
        (True, None, False),
        (False, "C:\\w\\in\\a.PcbDoc", False),  # mutating action keeps its own failure
    ]
    assert check(*({"kind": "missing_declared", "read": r, "missing": m, "declared": declared} for r, m, _ in cases)) \
        == [want for _, _, want in cases]


def test_pad_switches_back_to_simple_only_when_nothing_is_lost():
    th = {"x_size_internal": 600000, "y_size_internal": 600000, "shape": "Rounded", "mid_x_size_internal": 500000}
    smd = {"x_size_internal": 600000, "y_size_internal": 400000, "shape": "Rounded"}
    assert check(
        {"kind": "pad_simple", "item": dict(smd, pad_mode=0)},
        {"kind": "pad_simple", "item": dict(smd, pad_mode=1)},
        {"kind": "pad_simple", "item": smd},  # no pad_mode, identical layers
        {"kind": "pad_simple", "item": th},   # no pad_mode, mid differs: keeps the stack
        {"kind": "pad_simple", "item": dict(smd, bottom_shape="Rectangular")},
        {"kind": "pad_simple", "item": dict(th, pad_mode=0)},  # explicit Simple wins
    ) == [True, False, True, False, False, True]


def test_designator_size_classes_keep_sizes_and_report_clamps():
    [classes] = check({"kind": "silk_size_classes", "parts": [
        ["R1", 1_000_000, 150_000], ["R2", 800_000, 100_000], ["R3", 1_000_000, 150_000], ["U1", 6_000_000, 20_000]]})
    assert [(c["text_height_nm"], c["stroke_width_nm"], c["designators"]) for c in classes] == [
        (1_000_000, 150_000, ["R1", "R3"]), (800_000, 100_000, ["R2"]), (5_000_000, 50_000, ["U1"])]
    assert [c["changes"] for c in classes[:2]] == [[], []]
    assert classes[2]["changes"] == [{"designator": "U1", "from": {"text_height_nm": 6_000_000, "stroke_width_nm": 20_000},
                                      "to": {"text_height_nm": 5_000_000, "stroke_width_nm": 50_000}}]


def _moved(components, moves, jitter=0):
    """Apply the plan's moves to the component input (rigid move: rotate about the old origin, then translate)."""
    out = copy.deepcopy(components)
    by = {c["designator"]: c for c in out}
    for move in moves:
        c = by[move["designator"]]
        (fx, fy), (tx, ty) = move["from"]["at_nm"], move["to"]["at_nm"]
        turn = math.radians((move["to"]["rotation_udeg"] - move["from"]["rotation_udeg"]) / 1e6)

        def place(p):
            dx, dy = p[0] - fx, p[1] - fy
            return [tx + round(dx * math.cos(turn) - dy * math.sin(turn)), ty + round(dx * math.sin(turn) + dy * math.cos(turn))]

        corners = [place(p) for p in c["courtyard_points_nm"]]
        c["courtyard_points_nm"] = [[min(p[0] for p in corners), min(p[1] for p in corners)],
                                    [max(p[0] for p in corners), max(p[1] for p in corners)]]
        for pin in c["pins"]:
            pin["at_nm"] = place(pin["at_nm"])
        c["at_nm"], c["rotation_udeg"] = [tx + jitter, ty - jitter], move["to"]["rotation_udeg"]
    return out


def test_replanning_a_laid_out_board_gives_no_moves(tmp_path):
    groups = derived(tmp_path)["groups"]
    first = run("groups-plan", plan_input(groups), tmp_path)
    assert first["moves"]
    assert all(m["from"] != m["to"] for m in first["moves"])  # no member is listed without a pose change
    second = run("groups-plan", plan_input(groups, comps=_moved(board(), first["moves"])), tmp_path)
    assert second["moves"] == []
    assert [g["members"] for g in second["groups"]] == [g["members"] for g in first["groups"]]


def test_replanning_with_altium_rounding_gives_no_moves(tmp_path):
    """Altium stores positions in 2.54 nm steps: a part read back 1-5 nm off its target is not moved again."""
    groups = derived(tmp_path)["groups"]
    first = run("groups-plan", plan_input(groups), tmp_path)
    for jitter in (1, 5):
        again = run("groups-plan", plan_input(groups, comps=_moved(board(), first["moves"], jitter)), tmp_path)
        assert again["moves"] == []
    far = run("groups-plan", plan_input(groups, comps=_moved(board(), first["moves"], 6)), tmp_path)
    assert far["moves"]


def test_fingerprint_leaves_out_derived_net_and_diff_pair_extents():
    """A net's box is 0,0,0,0 after the open and its members' extent after DRC (1.8.4 self test): not a design edit."""
    lines = ["JKPEMPXO|eNetObject|0|Top Layer||24914606,21643268,36684606,37703268",
             "RAWGFRBG|eDifferentialPairObject|0|Top Layer||30124606,22938268,32327401,29229961",
             "ABCDEFGH|ePadObject|0|Top Layer|GND|1,2,3,4",
             "ABCDEFGH|eViaObject|0|Multi Layer|GND|1,2,3,4|5,6,7,8",
             "short|eNetObject"]
    assert check(*({"kind": "without_derived_extent", "line": line} for line in lines)) == [
        "JKPEMPXO|eNetObject|0|Top Layer||", "RAWGFRBG|eDifferentialPairObject|0|Top Layer||", lines[2], lines[3], lines[4]]


def test_drc_read_flag_outcome():
    """validate_placement after DRC: a document the action opened itself never stays open and modified (the self test
    left its PcbDoc blocking the instance); one that was open before keeps its flag unless the restore proves it clean."""
    def case(initially, now, opened, refusal):
        return {"kind": "drc_read_flag", "initially_modified": initially, "modified_now": now, "opened_by_action": opened, "refusal": refusal}
    assert check(
        case(False, False, True, None),                        # DRC left no flag
        case(True, True, True, "in-memory-changed"),           # modified before: never touched
        case(True, True, False, None),
        case(False, True, True, None),                         # restore proved it clean: lifecycle closes it
        case(False, True, False, None),
        case(False, True, True, "in-memory-changed"),          # opened here, file unchanged: close without saving
        case(False, True, True, "in-memory-unverifiable"),
        case(False, True, True, "action-not-allowed"),
        case(False, True, True, "flag-did-not-clear"),
        case(False, True, True, "file-hash-changed"),          # the file changed: keep and report
        case(False, True, True, "file-unreadable"),
        case(False, True, False, "in-memory-changed"),         # the user's open document: keep and report
    ) == ["unchanged", "unchanged", "unchanged", "restored", "restored", "discard-close", "discard-close", "discard-close",
          "discard-close", "kept-modified", "kept-modified", "kept-modified"]


def test_failed_read_outcome():
    """validate_placement failed after opening the document itself (job FIELD_REQUIRED left the PcbDoc open on par8)."""
    def case(opened, still_open, at_start, now):
        return {"kind": "failed_read", "opened_by_action": opened, "still_open": still_open, "hash_at_start": at_start, "hash_now": now}
    assert check(
        case(True, True, "AB", "ab"),          # bytes unchanged: close without saving
        case(True, True, "AB", "CD"),          # bytes changed: keep, the lifecycle reports it
        case(True, True, None, None),          # unreadable at start: keep
        case(True, True, "AB", None),          # unreadable now: keep
        case(True, False, "AB", "AB"),         # already closed
        case(False, True, "AB", "AB"),         # the user's open document: never touched
    ) == ["discard-close", "kept-file-changed", "kept-file-changed", "kept-file-changed", "none", "none"]


def test_validate_placement_checks_fields_before_opening_and_closes_after_a_failure():
    from pathlib import Path
    text = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbComponentStateActions.cs").read_text(encoding="utf-8")
    outer = text[text.index("internal static object ValidatePlacement("):text.index("private static object ValidatePlacementOpened(")]
    assert outer.index('Required(parameters, "capture_output_directory")') < outer.index("var openedByAction") < outer.index("ValidatePlacementOpened(")
    assert outer.index('Required(parameters, "drc_report_path")') < outer.index("ValidatePlacementOpened(")
    assert "catch (Exception) when (openedByAction)" in outer and "CloseAfterFailedRead(" in outer and "throw;" in outer
    helper = text[text.index("private static void CloseAfterFailedRead("):text.index("private static string? ComponentClassName(")]
    assert "ReadOnlyFlagsCore.FailedReadOutcome(" in helper and "Save" not in helper.replace("without saving", "")


def test_validate_placement_settles_the_drc_flag_through_the_guarded_restore():
    from pathlib import Path
    text = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbComponentStateActions.cs").read_text(encoding="utf-8")
    body = text[text.index("internal static object ValidatePlacement("):]
    body = body[:body.index("bool MainPassMatches(")]
    assert "SetModified(false)" not in body
    assert body.index("var openedByAction = IClientHelper.GetDocumentByPath(") < body.index("var inspect = Inspect(")
    assert body.index("ReadOnlyJobFlags.Fingerprint(nativePath)") < body.index("PcbActions.RunDrc(") < body.index("SettleDrcReadFlag(client, nativePath")
    settle = text[text.index("private static JsonObject SettleDrcReadFlag("):text.index("private static string? ComponentClassName(")]
    assert settle.index("ReadOnlyJobFlags.TryRestore(") < settle.index("ReadOnlyFlagsCore.DrcReadFlagOutcome(") < settle.index('outcome == "discard-close"')
    assert "Save" not in settle.replace("without saving", "").replace("Never saves", "")


def test_change_set_end_state():
    cases = [(False, True, False, "closed"), (False, True, True, "closed"), (True, True, False, "open-saved"),
             (True, True, True, "open-modified"), (True, False, False, "not-open"), (False, False, False, "not-open")]
    assert check(*({"kind": "change_set_end", "open_before": b, "open_now": o, "modified_now": m} for b, o, m, _ in cases)) \
        == [want for *_, want in cases]


def _decide(open_before, kind, rolled_back):
    return {"kind": "change_set_decide", "open_before": open_before, "resource_kind": kind, "rolled_back": rolled_back}


def test_change_set_end_decision_per_kind_and_outcome():
    kinds = ["SchDoc", "PcbDoc", "SchLib", "PcbLib", "OutJob", "MbsDoc", "PrjPcb", "MbaDoc", "Harness", "LibPkg", "IntLib"]
    open_kind = {"SchDoc": "SCH", "SchLib": "SCH", "PcbDoc": "PCB", "PcbLib": "PCB", "OutJob": "OUTPUTJOB", "MbsDoc": "SdDoc"}
    cases = [(b, k, r) for k in kinds for b in (True, False) for r in (False, True)]
    got = check(*(_decide(b, k, r) for b, k, r in cases))
    for (before, kind, rolled), d in zip(cases, got):
        if not before:  # the apply opened it: close it, success or rollback
            assert d == {"reopen": False, "close": True, "open_kind": None, "unavailable_state": None, "keep_open_through_verify": False}
        elif kind in open_kind:  # the user had it open: open again, never closed at the end
            assert d == {"reopen": True, "close": False, "open_kind": open_kind[kind], "unavailable_state": None, "keep_open_through_verify": False}
        else:  # no reopen route: left open on success, reported after a rollback
            assert d == {"reopen": False, "close": False, "open_kind": None,
                         "unavailable_state": "closed-not-reopenable" if rolled else None, "keep_open_through_verify": True}


def test_modified_flag_probe_names_first_dirtying_step():
    # INSPECT-DIRTY: schematic.inspect reports the first primitive/getter step after which Altium's flag got set.
    checks = [[0, 28, "iterate"], [0, 28, "unique_id"], [1, 6, "iterate"], [1, 6, "specific"], [2, 6, "iterate"]]
    clean, dirty, at_start = check(
        {"kind": "flag_probe", "flags": [False], "checks": checks},
        {"kind": "flag_probe", "flags": [False, False, False, True], "checks": checks},
        {"kind": "flag_probe", "flags": [True], "checks": checks},
    )
    assert clean == {"fired": False, "reads": 5, "evidence": {}}
    assert dirty["fired"] and dirty["reads"] == 4
    assert dirty["evidence"] == {"first_modified_flag_step": {
        "primitive_index": 1, "object_id": 6, "step": "specific", "last_clean_step": "1:iterate"}}
    assert at_start["evidence"]["first_modified_flag_step"]["last_clean_step"] is None


def test_signal_harness_type_comes_from_the_stored_record_or_is_not_stored():
    # INSPECT-DIRTY2: no stored HarnessType field -> absent "not stored"; the deriving getter is never called.
    stored, lower, missing, empty, none = check(
        {"kind": "harness_record_type", "record": "|RECORD=218|OWNERPARTID=-1|HARNESSTYPE=I2C|LINEWIDTH=2"},
        {"kind": "harness_record_type", "record": "|RECORD=218|%UTF8%HarnessType=SPI"},
        {"kind": "harness_record_type", "record": "|RECORD=218|OWNERPARTID=-1|LINEWIDTH=2|X1=10"},
        {"kind": "harness_record_type", "record": "|RECORD=218|HARNESSTYPE="},
        {"kind": "harness_record_type", "record": None},
    )
    assert stored == {"type": "I2C", "source": "ExportToParameters record field HarnessType", "absent": None}
    assert lower["type"] == "SPI"
    for result in (missing, empty):
        assert result["type"] is None and result["source"] is None and result["absent"].startswith("not stored: the record has no HarnessType")
    assert none == {"type": None, "source": None, "absent": "not stored: ExportToParameters returned no record"}
