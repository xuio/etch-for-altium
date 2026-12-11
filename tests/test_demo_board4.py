"""Demo board round 4: designator at X/Y, saved violation objects, third-party and IPC 3D bodies, the end-to-end build."""
import ast
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
EX = ROOT / "examples/demo-usb-ldo"


def test_reset_error_markers_removes_violation_objects_and_saves():
    advanced = (PLUGIN / "PcbAdvancedActions.cs").read_text(encoding="utf-8")
    body = advanced[advanced.index("internal static object Maintain("):advanced.index("internal static object Inspect(")]
    assert '"reset-error-markers"' in body
    # native reset only (SAVEREOPEN1): removing violation objects before the reset faults ADVPCB
    assert body.index("PcbActions.ResetViolations(client, path)") < body.index("DoSafeFileSave")
    assert "ClearTransientViolations" not in body
    assert "remaining_violation_count" in body
    selection = (ROOT / "native/managed-plugin/src/Etch.ProviderData/MaintenanceSelection.cs").read_text(encoding="utf-8")
    assert '"reset-error-markers"' in selection
    params = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]["pcb.maintenance.run"]["params"]
    assert "reset-error-markers" in params["operation"]["enum"]


def test_designator_placement_goes_manual_before_the_move_and_reads_back():
    finish = (PLUGIN / "PcbBoardFinishActions.cs").read_text(encoding="utf-8")
    apply = finish[finish.index("internal static object SilkscreenApply("):finish.index("internal sealed record ClipRequest(")]
    manual = apply.index('raw.ChangeNameAutoposition(AutoPos("eAutoPos_Manual"))')
    assert manual < apply.index("SetState_Rotation(rotation") < apply.index(".MoveByXY(")
    assert "PlanPlacements(reopened, request, tolerance)" in apply   # save/reopen readback of every placement
    assert '"placements"' in finish and "PLACEMENT_AUTOPOSITION_CONFLICT" in finish
    params = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]["pcb.silkscreen.apply"]["params"]
    assert "placements" in params


def test_board_designators_sit_inside_the_board_and_do_not_overlap():
    board = json.loads((EX / "EtchDemoUsbLdo.board.json").read_text())
    w, h = (v * 1_000_000 for v in board["board_mm"])
    names = {row["designator"] for row in board["designators"]}
    assert names == set(board["placement"])
    boxes = []
    for row in board["designators"]:
        x, y = row["centre_nm"]
        height = row["text_height_nm"]
        width = height * 0.9 * len(row["designator"])             # stroke font: about 0.9 x height per character
        half = (width / 2, height / 2) if row["rotation_udeg"] % 180_000_000 == 0 else (height / 2, width / 2)
        box = (x - half[0], y - half[1], x + half[0], y + half[1])
        assert box[0] > 0 and box[1] > 0 and box[2] < w and box[3] < h, row["designator"]
        boxes.append((row["designator"], box))
    for i, (a, p) in enumerate(boxes):
        for b, q in boxes[i + 1:]:
            assert p[2] <= q[0] or q[2] <= p[0] or p[3] <= q[1] or q[3] <= p[1], (a, b)


def test_footprint_bodies_come_from_model_files_and_courtyards_are_0_05_mm():
    bundle = json.loads((EX / "EtchDemoFootprints.desired.json").read_text())
    assets = {a["path"] for a in bundle["assets"]}
    for resource in bundle["resources"]:
        prims = resource["spec"]["primitives"]
        courtyard = [p for p in prims if p["kind"] == "track" and p["layer"] == "Mechanical 15"]
        outline = [p for p in courtyard if p["width"] != "0.05mm"]
        assert not outline, (resource["name"], outline[:1])
        body = [p for p in prims if p["kind"] == "component-body"]
        assert len(body) == 1 and body[0]["model_sha256"] + ".step" in assets
    for name in ("chip-resistor-0603.step", "chip-capacitor-0603.step", "ipc-chip-led-0603.step", "ipc-sot23-5.step", "ipc-soic-8.step"):
        assert (EX / "models" / name).is_file()
    for path in (EX / "models").glob("*.step"):
        file_name = re.search(r"FILE_NAME\s*\(\s*'([^']*)'", path.read_text(errors="ignore")).group(1)
        assert "/" not in file_name and "\\" not in file_name, path.name   # no local path in the model header


def test_end_to_end_build_script_covers_every_step_through_etch():
    source = (ROOT / "scripts/build_demo_board.py").read_text(encoding="utf-8")
    tree = ast.parse(source)
    steps = next(node.value for node in tree.body if isinstance(node, ast.Assign) and getattr(node.targets[0], "id", "") == "STEPS")
    assert [e.value for e in steps.elts] == ["schlib", "pcblib", "sheets", "pcb", "eco", "place", "rules", "routes", "stitch",
                                             "silk", "finish", "check", "render"]
    for action in ("pcb.initialize", "project.documents.add", "design.pcb.pull", "design.pcb.plan", "design.pcb.apply",
                   "pcb.rules.apply", "pcb.routing.topology.apply", "pcb.stitching.apply", "pcb.silkscreen.apply",
                   "reset-error-markers", "pcb.drc", "render.document"):
        assert f'"{action}"' in source, action
    imported = {n.module or "" for n in ast.walk(tree) if isinstance(n, ast.ImportFrom)} | {
        a.name for n in ast.walk(tree) if isinstance(n, ast.Import) for a in n.names}
    assert not {"subprocess", "paramiko", "requests"} & imported      # no side channel: etch's client only


def test_usb_c_land_pattern_matches_the_makers_recommended_layout():
    """TYPE-C-31-M-12 recommended PCB layout: lands, locating holes, shell slots, and X1 on the drawing's edge line."""
    bundle = json.loads((EX / "EtchDemoFootprints.desired.json").read_text())
    usb = next(r for r in bundle["resources"] if r["name"] == "USB_C_RECEPT_TOP_16P")
    pads = [p for p in usb["spec"]["primitives"] if p["kind"] == "pad"]
    mm = lambda v: round(float(v.removesuffix("mm")), 3)
    smd = sorted((mm(p["x"]), mm(p["y"]), mm(p["x_size"]), mm(p["y_size"])) for p in pads if p["layer"] == "Top Layer")
    assert [s[0] for s in smd] == [-3.2, -2.4, -1.75, -1.25, -0.75, -0.25, 0.25, 0.75, 1.25, 1.75, 2.4, 3.2]
    assert {s[1:] for s in smd if abs(s[0]) > 2} == {(0.0, 0.6, 1.14)}
    assert {s[1:] for s in smd if abs(s[0]) < 2} == {(0.0, 0.3, 1.14)}
    holes = sorted((mm(p["x"]), mm(p["y"]), mm(p["hole_size"])) for p in pads if not p["plated"])
    assert holes == [(-2.89, 1.07, 0.6), (2.89, 1.07, 0.6)]
    slots = sorted((mm(p["x"]), mm(p["y"]), mm(p["x_size"]), mm(p["y_size"]), mm(p["hole_size"]), mm(p["hole_width"]))
                   for p in pads if p["layer"] == "Multi-Layer" and p["plated"])
    assert slots == [(-4.325, 0.57, 0.9, 2.0, 0.6, 1.7), (-4.325, 4.75, 0.9, 1.7, 0.6, 1.4),
                     (4.325, 0.57, 0.9, 2.0, 0.6, 1.7), (4.325, 4.75, 0.9, 1.7, 0.6, 1.4)]
    board = (Path(__file__).resolve().parents[1] / "scripts" / "generate_demo_board.py").read_text()
    assert '"X1": (6.86, 15, 90)' in board   # locating holes 5.79 mm from the board edge at x = 0
