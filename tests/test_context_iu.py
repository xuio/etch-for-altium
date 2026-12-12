"""PADNM1B: routing.context 1.1.0 carries exact integer IU columns (iu_nm, *_iu, points_iu) next to the 4-decimal mm
columns; copper_check / copper_digest / copper_preview read the IU columns first and report pad_resolution_nm."""
import json
import pathlib

from etch_for_altium import copper_check, copper_digest, copper_ir, copper_preview

IU_NM = 2.54
ROOT = pathlib.Path(__file__).resolve().parents[1]
PAD_COLS = ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape", "hole_mm", "hole_width_mm",
            "hole_rotation_deg", "plated", "hole_shape", "corner_radius_mm", "layers"]
IU_COLS = ["x_iu", "y_iu", "size_x_iu", "size_y_iu", "hole_iu", "hole_width_iu", "corner_radius_iu", "layers_iu"]
# FINEPULLX2: R6.2 centre 25078740 IU, size_x 393700 IU -> right edge 25275590 IU (context mm said 64.2)
R62_MM = ["R6.2", "LEDG_A", 63.7, 10.0, "Top Layer", 1.0, 0.95, 0.0, "rect"] + [None] * 7
R62_IU = [25078740, 3937008, 393700, 374015, None, None, None, None]


def _ctx(new: bool, **extra):
    pads = {"columns": PAD_COLS + (IU_COLS if new else []), "rows": [R62_MM + (R62_IU if new else [])]}
    value = {"schema": "org.etch.pcb-routing-context", "version": "1.1.0" if new else "1.0.0", "units": "mm",
             "frame": "board", "board_origin_nm": [0, 0], "layers": {"columns": ["name", "kind"], "rows": [["Top Layer", "signal"]]}, "pads": pads}
    if new:
        value["iu_nm"] = IU_NM
    value.update(extra)
    return value


def test_writer_emits_iu_columns_and_version():
    src = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbRoutingPathActions.cs").read_text()
    assert 'ContextVersion = "1.2.0"' in src and '["iu_nm"] = IuNm' in src
    assert '"x_iu", "y_iu", "size_x_iu", "size_y_iu", "hole_iu", "hole_width_iu", "corner_radius_iu", "layers_iu",' in src
    assert '"ref", "l_iu", "b_iu", "r_iu", "t_iu"]' in src and '["points_iu"]' in src


def test_r62_right_edge_round_trips_exactly():
    pad = copper_check._context([_ctx(True)])["pads"]["R6.2"]
    right = pad["core"][1][2]
    assert right == round((25078740 + 393700 // 2) * IU_NM) == round(25275590 * IU_NM) == 64199999
    old = copper_check._context([_ctx(False)])["pads"]["R6.2"]
    assert old["core"][1][2] == 64200000  # 4-decimal mm: 1 nm too far right


def test_pad_resolution_reported():
    assert copper_check._context([_ctx(True)])["pad_resolution_nm"] == IU_NM
    assert copper_check._context([_ctx(False)])["pad_resolution_nm"] == 100.0
    assert copper_check._context([_ctx(False), _ctx(True)])["pad_resolution_nm"] == 100.0  # the coarsest wins


def test_obstacles_holes_layers_and_pours_read_iu():
    obstacles = {"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref", "l_iu", "b_iu", "r_iu", "t_iu"],
                 "rows": [["pad", "GND", "Top Layer", 1.0, 1.0, 1.1, 1.1, "C1.1", 393701, 393701, 433071, 433071],
                          ["via", "GND", "Multi-Layer", 2.0, 2.0, 2.6, 2.6, None, 787401, 787401, 1023622, 1023622]]}
    pours = {"columns": ["net", "layer", "pieces", "shapes"], "rows": [["GND", "Top Layer", 1, [[{
        "hole": False, "points": [[0.0, 0.0], [1.0, 0.0], [1.0, 1.0]],
        "points_iu": [[0, 0], [393701, 0], [393701, 393701]]}]]]]}
    ctx = copper_check._context([_ctx(True, obstacles=obstacles, pours=pours)])
    l, r = round(393701 * IU_NM), round(433071 * IU_NM)  # 1000001, 1100000 (mm columns: 1000000, 1100000)
    assert ctx["pads"]["C1.1"]["size"] == (r - l, r - l) and ctx["pads"]["C1.1"]["core"][1][0] == (l + r) // 2 - (r - l) // 2
    assert ctx["vias"][0]["core"][1] == ((round(787401 * IU_NM) + round(1023622 * IU_NM)) // 2,) * 2
    outer = ctx["pour_shapes"][("GND", "Top Layer")][0][0][0]
    assert outer[1] == (round(393701 * IU_NM), 0)  # 1000000.54 -> 1000001, not the mm 1000000
    row = dict(zip(PAD_COLS + IU_COLS, R62_MM + R62_IU))
    row.update(layer="Multi-Layer", hole_mm=0.6, hole_iu=236221, layers=[["Bottom Layer", 1.2, 1.2, "round", None, False]],
               layers_iu=[[472441, 472441, None]])
    hole = copper_check._pad_hole(row, 0, 0, IU_NM)
    assert hole["r"] == round(236221 * IU_NM) / 2
    pads = {"R6.2": copper_check._pad("R6.2", "LEDG_A", "Multi-Layer", 0, 0, 1, 1, "rect")}
    copper_check._pad_layers(pads, row, 0, 0, IU_NM)
    assert pads["R6.2@Bottom Layer"]["size"] == (round(472441 * IU_NM),) * 2


def test_old_context_unchanged_and_mismatched_iu_ignored():
    old = _ctx(False)
    assert copper_check._context([old])["pads"]["R6.2"]["core"] == ("rect", (63200000, 9525000, 64200000, 10475000))
    noscale = _ctx(True); del noscale["iu_nm"]  # IU columns without iu_nm: read the mm columns
    assert copper_check._context([noscale])["pads"]["R6.2"]["core"][1][2] == 64200000


def test_digest_reads_iu_and_reports_resolution():
    board = copper_digest.load(_ctx(True))
    assert board.pad_resolution_nm == IU_NM and board.pads[0].r == 64199999
    assert "pad_res 2.54nm" in copper_digest.digest(board)
    old = copper_digest.load(_ctx(False))
    assert old.pad_resolution_nm == 100.0 and old.pads[0].r == 64200000


def test_check_and_preview_reply_carry_resolution(tmp_path):
    xp = tmp_path / "ctx.json"; xp.write_text(json.dumps(_ctx(True)))
    cp = tmp_path / "copper.json"
    cp.write_text(json.dumps({"resources": [{"schema": "org.etch.pcb-copper-net", "version": 1,
                  "address": copper_ir.address("LEDG_A"), "net": "LEDG_A", "grid_nm": 10, "members": [
                      {"kind": "track", "layer": "Top Layer", "start_nm": [64300000, 10000000], "end_nm": [65000000, 10000000],
                       "width_nm": 200000}]}]}))
    v = copper_check.check_files([str(cp)], [str(xp)], top=5)
    assert v["pad_resolution_nm"] == IU_NM
    assert copper_preview._scene([json.loads(cp.read_text())], [_ctx(True)])["pad_resolution_nm"] == IU_NM


def test_odd_iu_size_gives_whole_iu_edges():
    """PADGEOM1B (u-r1128, PADNMLIVE1 Flag 1): pad edges are whole IU, centre_iu +- size_iu // 2 (rounded inward), then
    nm. R6.2 at an odd 393701 IU: right edge 25275590 IU (not 25275590.5), left 24881890; the own size of a rotated
    pad (pad_size_*_iu) uses the same half-sizes."""
    ctx = _ctx(True)
    ctx["pads"]["rows"][0] = R62_MM + [25078740, 3937008, 393701, 374015, None, None, None, None]
    core = copper_check._context([ctx])["pads"]["R6.2"]["core"]
    assert core[0] == "rect" and core[1][2] == round(25275590 * IU_NM) == 64199999
    assert core[1][0] == round((25078740 - 196850) * IU_NM)
    assert core[1][1] == round((3937008 - 187007) * IU_NM) and core[1][3] == round((3937008 + 187007) * IU_NM)
    row = {"rotation": 45, "pad_size_x": 1.0, "pad_size_y": 0.5, "pad_size_x_iu": 393701, "pad_size_y_iu": 196851}
    own, rot = copper_check._row_frame(row, 0, 0, IU_NM)
    assert rot == 45 and own == (393700 * IU_NM, 196850 * IU_NM)


def _short_rows(tmp_path, start_x):
    ctx = _ctx(True)
    ctx["pads"]["rows"][0] = ["R6.2", "+3V3"] + R62_MM[2:] + [25078740, 3937008, 393701, 374015, None, None, None, None]
    xp = tmp_path / "ctx.json"; xp.write_text(json.dumps(ctx))
    cp = tmp_path / "copper.json"
    cp.write_text(json.dumps({"resources": [{"schema": "org.etch.pcb-copper-net", "version": 1,
                  "address": copper_ir.address("LEDG_A"), "net": "LEDG_A", "grid_nm": 1, "members": [
                      {"kind": "track", "layer": "Top Layer", "start_nm": [start_x, 10000001],
                       "end_nm": [start_x + 50000, 10000001], "width_nm": 200000}]}]}))
    rows = copper_check.check_files([str(cp)], [str(xp)], top=50)["top"]
    return [r for r in rows if r["class"] == "ShortCircuit"], [r for r in rows if r["class"] == "Clearance"]


def test_one_iu_gap_is_no_short_in_an_iu_context(tmp_path):
    """PADGEOM1C (u-r1128 X-iu replay): in an exact IU context a pad and a track 1 IU apart (R6.2 right edge 64199999 nm,
    LEDG_A track edge 64200001 nm: gap 2 nm) do not touch (native: Clearance, no ShortCircuit); the touch band there is
    half an IU (1.27 nm), not the 10 nm grid band of mm contexts. A real touch (gap 0) stays a ShortCircuit."""
    shorts, clear = _short_rows(tmp_path, 64300001)
    assert shorts == [] and len(clear) == 1
    shorts, _ = _short_rows(tmp_path, 64299999)
    assert len(shorts) == 1
