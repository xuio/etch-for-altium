"""Enclosure STEP bodies: demo model generator, native source contracts and catalogue wiring."""
from __future__ import annotations

import importlib.util
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "EnclosureActions.cs").read_text(encoding="utf-8")
COLLISION = (PLUGIN / "PcbCollisionActions.cs").read_text(encoding="utf-8")


def _generator():
    spec = importlib.util.spec_from_file_location("generate_demo_enclosure", ROOT / "scripts/generate_demo_enclosure.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def test_demo_enclosure_is_reproducible_and_committed():
    module = _generator()
    text = module.build()
    assert text == module.build()
    assert text == module.OUT.read_text(encoding="ascii")
    # tray floor + four walls + lid + a four-wedge round post
    assert text.count("MANIFOLD_SOLID_BREP(") == 10
    assert text.startswith("ISO-10303-21;") and text.rstrip().endswith("END-ISO-10303-21;")


def test_demo_enclosure_has_exactly_one_intrusion_over_the_regulator():
    module = _generator()
    board = json.loads((ROOT / "examples/demo-usb-ldo/EtchDemoUsbLdo.board.json").read_text(encoding="utf-8"))
    x, y, diameter, bottom = module.POST
    hits = [ref for ref, part in board["placement"].items()
            if abs(part["at_nm"][0] / 1e6 - x) < diameter / 2 + 1.5 and abs(part["at_nm"][1] / 1e6 - y) < diameter / 2 + 1.5]
    assert hits == ["U1"]
    assert 0 < bottom < 1.45            # below the SOT-23-5 body top: a real intrusion
    assert module.LID_Z > 8.5 + 1       # lid clears the 8.5 mm headers
    assert module.FLOOR_Z < -module.BOARD_T - 2.5   # floor clears the through-hole pin tails


def test_step_path_is_confined_to_the_board_folder():
    body = SOURCE[SOURCE.index("internal static string StepPath("):]
    body = body[:body.index("\n    }\n") + 6]
    assert "RequireAllowedPath(supplied)" in body
    assert "ENCLOSURE_STEP_EXTENSION_INVALID" in body
    assert "ENCLOSURE_STEP_OUTSIDE_PROJECT" in body
    assert "FileAttributes.ReparsePoint" in body


def test_apply_is_plan_bound_with_backup_rollback_and_empty_replan():
    apply = SOURCE[SOURCE.index("internal static object Apply("):SOURCE.index("private static object Result(")]
    for marker in ("NATIVE_STATE_STALE", "UNSAVED_DOCUMENT_CHANGES", "ENCLOSURE_PLAN_STALE", "McadActions.Backup(path)",
                   "DoSafeFileSave", "PcbRuleActions.Close(client, path)", "ENCLOSURE_READBACK_MISMATCH",
                   "File.Copy(backup, path, true)", "PCB_ENCLOSURE_APPLY_ROLLED_BACK"):
        assert marker in apply, marker
    assert apply.index('Result(plan, "unchanged")') < apply.index("McadActions.Backup(path)")
    assert apply.index("readback.Ops.Count != 0") > apply.index("IClientHelper.OpenDocument")


def test_plan_is_read_only_and_owns_only_free_enclosure_bodies():
    plan = SOURCE[SOURCE.index("internal static object PlanAction("):SOURCE.index("internal static object Apply(")]
    assert "ReadOnlyDocumentGuard.Begin" in plan and "guard.Seal(" in plan
    assert "SetModified(false)" not in SOURCE
    owned = SOURCE[SOURCE.index("private static bool IsOwned("):]
    assert "IsFreeBody(value)" in owned.splitlines()[0] and "IdentifierPrefix" in owned.splitlines()[0]
    assert 'IdentifierPrefix = "enclosure:"' in SOURCE


def test_headless_public_routes_only():
    for banned in ("RunProcess", "Client.SendMessage", "ImportStep", "STEPImport", "PostMessage", "Internal_ModelFactory"):
        assert banned not in SOURCE, banned
    create = SOURCE[SOURCE.index("private static PCB.IPCB_ComponentBody Create("):]
    order = [create.index(token) for token in ("ModelFactory_FromFilename", "SetModel(body", "GetModel(body)", "SetOrigin",
                                               "model.SetState(", "body.SetState_FromModel()", "SetStandoffHeight")]
    assert order == sorted(order)


def test_collision_check_adds_free_body_pairs_in_aabb_mode_only():
    assert '"include_free_bodies"' in COLLISION
    assert "COLLISION_FREE_BODIES_NEED_AABB" in COLLISION
    assert "free_body_collisions" in COLLISION
    assert re.search(r'internal const string Version = "1\.1\.0";', COLLISION)


def test_catalogue_and_capabilities_list_the_actions():
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    text = json.dumps(actions)
    assert "pcb.enclosure.plan" in text and "pcb.enclosure.apply" in text
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    assert {"bodies", "expected_sha256", "path", "plan_sha256"} <= set(params["pcb.enclosure.apply"]["params"])
    assert "PLAN_SHA256_REQUIRED" in params["pcb.enclosure.apply"]["errors"]
    assert "include_free_bodies" in params["pcb.collision.check"]["params"]
    caps = (ROOT / "src/etch_for_altium/etch_mcp_capabilities.py").read_text(encoding="utf-8")
    assert "'pcb.enclosure.apply': _d('write-design'" in caps
    assert "'pcb.enclosure.plan': _d('read'" in caps
