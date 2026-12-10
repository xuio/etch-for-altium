#!/usr/bin/env python3
"""Builds the demo board end to end on the Altium host with etch only, from public inputs and two empty native
templates, and checks the result.

Starting point: an empty host work folder, a native PcbLib to copy and clear (``etch new --template``) and a SchDoc
sheet template (``etch sheets --template``). Everything else comes from ``examples/demo-usb-ldo``:

 1. ``schlib``    etch new + etch apply EtchDemo.SchLib (EtchDemo.desired.json)
 2. ``pcblib``    etch new --template + etch apply EtchDemoFootprints.PcbLib (desired bundle + STEP assets)
 3. ``sheets``    etch sheets apply EtchDemo.book.json into the empty project folder (both sheets, netlist check)
 4. ``pcb``       pcb.initialize (40 x 30 mm outline) + project.documents.add (PcbDoc, PcbLib), then
                  schematic.sheet_book.accept (project file) so the book stays plannable
 5. ``eco``       etch open + etch eco --apply (components, nets, classes from the schematic)
 6. ``place``     design.pcb.pull, component transforms + the two GND pours into the desired bundle,
                  design.pcb.plan + design.pcb.apply (a candidate work root applies without an approval)
 7. ``rules``     pcb.rules.apply (board.json rules; Component Clearance into the batch DRC set)
 8. ``routes``    pcb.routing.topology.apply (board.json routing), pcb.maintenance.run repour-all
 9. ``stitch``    pcb.stitching.apply (GND stitching)
10. ``silk``      pcb.silkscreen.apply placements (designator at X/Y, rotation, size)
11. ``finish``    pcb.maintenance.run reanalyze-nets, then reset-error-markers (no saved violation objects)
12. ``check``     pcb.drc with the component clearance (3D) pass: 0 rows, 0 violation objects left
13. ``render``    Altium renders: 2D top, bottom layers, 3D top/bottom/isometric, orthographic and perspective

Run it with the etch environment of this checkout (``python3 scripts/build_demo_board.py --help``); the instance,
URL and token come from the etch config like any etch command. A step reads the state the previous one left in
``--state`` (a local JSON file), so ``--from`` resumes after a failure.
"""
from __future__ import annotations

import argparse
import contextlib
import io
import json
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(ROOT / "scripts"))
EX = ROOT / "examples" / "demo-usb-ldo"
STEPS = ["schlib", "pcblib", "sheets", "pcb", "eco", "place", "rules", "routes", "stitch", "silk", "finish", "check", "render"]
PROJECT = "EtchDemoUsbLdo"


class Build:
    def __init__(self, args: argparse.Namespace):
        from etch_for_altium import etch_daily
        self.args, self.work = args, args.work.rstrip("\\")
        self.state_path = Path(args.state)
        self.state = json.loads(self.state_path.read_text()) if self.state_path.exists() else {}
        ns = argparse.Namespace(url=None, url_explicit=False, token_file=None, config=None, timeout=None, instance=args.instance,
                                command="build-demo", snapshot=None)
        self.bridge = etch_daily.configured_bridge(ns)
        self.stager = etch_daily.Stager(self.bridge, etch_daily.load_settings())
        self.log: list[dict] = self.state.setdefault("log", [])

    # ---------------------------------------------------------------- paths and plumbing
    def host(self, *parts: str) -> str:
        return "\\".join([self.work, *parts])

    @property
    def pcb(self) -> str:
        return self.host(PROJECT, PROJECT + ".PcbDoc")

    @property
    def prj(self) -> str:
        return self.host(PROJECT, PROJECT + ".PrjPcb")

    def save(self) -> None:
        self.state_path.write_text(json.dumps(self.state, indent=1))

    def record(self, step: str, kind: str, name: str, result: dict | None) -> dict:
        row = {"step": step, "via": kind, "name": name, "status": (result or {}).get("status"),
               "sha256": (result or {}).get("output_sha256") or (result or {}).get("after_sha256")}
        self.log.append(row)
        print(json.dumps(row))
        return result or {}

    def call(self, step: str, action: str, params: dict) -> dict:
        from etch_for_altium.managed_bridge import ManagedBridgeError
        try:
            result = self.bridge.call(action, params)
        except ManagedBridgeError as error:
            raise SystemExit(f"{action} failed: {json.dumps(error.payload or str(error))[:8000]}")
        return self.record(step, "action", action, result)

    def cli(self, step: str, *argv: str) -> dict:
        """One etch CLI command in-process; returns its JSON output."""
        from etch_for_altium import etch_cli
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = etch_cli.main(["--instance", self.args.instance, *argv])
        text = out.getvalue()
        start = text.find("{")
        result = json.loads(text[start:]) if start >= 0 else {"output": text}
        if code != 0 or (isinstance(result, dict) and result.get("error")):
            raise SystemExit(f"etch {' '.join(argv)} failed ({code}): {text[-3000:]}")
        return self.record(step, "cli", "etch " + argv[0], result)

    def sha(self, path: str | None = None) -> str:
        value = self.stager.remote_sha256(path or self.pcb)
        if value is None:
            raise SystemExit(f"missing on the host: {path or self.pcb}")
        return value

    # ---------------------------------------------------------------- steps
    def schlib(self) -> None:
        lib = self.host("EtchDemo.SchLib")
        self.cli("schlib", "new", lib)
        self.cli("schlib", "apply", lib, str(EX / "EtchDemo.desired.json"), "--json")
        self.state["schlib_sha256"] = self.sha(lib)

    def pcblib(self) -> None:
        lib = self.host("EtchDemoFootprints.PcbLib")
        self.cli("pcblib", "new", lib, "--template", self.args.pcblib_template)
        self.cli("pcblib", "apply", lib, str(EX / "EtchDemoFootprints.desired.json"), "--assets",
                 str(EX / "EtchDemoFootprints.desired.assets"), "--json")

    def sheets(self) -> None:
        lib = self.host("EtchDemo.SchLib")
        book = EX / "EtchDemo.book.json"
        native = self.state["schlib_sha256"]
        with tempfile.TemporaryDirectory() as tmp:
            hashes = Path(tmp) / "library-hashes.json"
            hashes.write_text(json.dumps({lib: {"bundle_content_hash": "sha256:" + native, "native_sha256": native,
                                                "published_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}}))
            if json.loads(book.read_text()).get("schlib_content_hash") != "sha256:" + native:
                # The book binds to the library's content hash: rebind a copy to the library this run built.
                import runpy
                book = Path(tmp) / "EtchDemo.book.json"
                argv, sys.argv = sys.argv, ["generate_demo_book.py", str(book), "sha256:" + native]
                try:
                    runpy.run_path(str(ROOT / "scripts" / "generate_demo_book.py"), run_name="__main__")
                finally:
                    sys.argv = argv
            self.cli("sheets", "sheets", "apply", str(book), "--project", self.prj, "--target", "Power.SchDoc",
                     "--library", lib, "--library-hashes", str(hashes), "--template", self.args.schdoc_template, "--json")

    def pcb_doc(self) -> None:
        board = json.loads((EX / f"{PROJECT}.board.json").read_text())
        w, h = (round(v * 1_000_000) for v in board["board_mm"])
        self.call("pcb", "pcb.initialize", {"output_path": self.pcb, "vertices_nm": [[0, 0], [w, 0], [w, h], [0, h], [0, 0]]})
        self.call("pcb", "project.documents.add", {"project_path": self.prj, "expected_project_sha256": self.sha(self.prj),
                                                   "paths": [self.pcb, self.host("EtchDemoFootprints.PcbLib")]})
        # The sheet book recorded the PrjPcb hash at its apply; adding the documents changes it. Accept the completed
        # project file as the book's baseline (project file only, like `etch project complete`), or every later book
        # plan on this project blocks with PLAN_STALE.
        self.call("pcb", "schematic.sheet_book.accept", {"target_path": self.host(PROJECT, "Power.SchDoc"), "project_path": self.prj,
                                                         "project": True})

    def eco(self) -> None:
        self.cli("eco", "open", self.prj)
        self.cli("eco", "eco", self.prj, "--pcb", self.pcb, "--apply", "--json")

    def place(self) -> None:
        """Component transforms and the two GND pours, declared in the pulled desired bundle and applied natively."""
        from etch_for_altium.design_merkle import build_bundle, read_collections, read_root_document
        import generate_demo_board as g
        state = self.host(".build", "pull")
        self.call("place", "design.pcb.pull", {"path": self.pcb, "output_directory": state})
        with tempfile.TemporaryDirectory() as tmp:
            local = Path(tmp) / "pull"
            self.download_tree(state, local)
            manifest = json.loads((local / "manifest.json").read_text())
            cols = read_collections(local / "manifest.json", local)
            for row in cols["components"]:
                x, y, rot = g.PLACE[row["spec"]["designator"]]
                row["spec"]["at_nm"], row["spec"]["rotation_udeg"], row["ownership"] = [g.nm(x), g.nm(y)], rot * 1_000_000, "managed"
            gnd = next(r["address"] for r in cols["nets"] if r["spec"].get("net_name") == "GND")
            cols["polygons"] = [polygon(p, gnd) for p in g.board()["pours"]]
            cols["polygon-managers"] = [polygon_manager([p["address"] for p in cols["polygons"]])]
            desired = Path(tmp) / "desired"
            build_bundle({"document_kind": manifest["document_kind"], "document_id": manifest["document_id"],
                          "native": manifest["native"], "policy_hash": manifest["policy_hash"], "collections": cols,
                          "loss_report": read_root_document(local / "manifest.json", local, "loss"),
                          "assets": read_root_document(local / "manifest.json", local, "assets")}, desired)
            run = time.strftime("%Y%m%d%H%M%S")
            self.upload_tree(desired, self.host(".build", "desired-" + run))
        from etch_for_altium.schema_migrations import REGISTRY_FINGERPRINT
        b = self.host(".build")
        plan = {"path": self.pcb, "migration_registry_fingerprint": REGISTRY_FINGERPRINT, "desired_bundle_path": b + "\\desired-" + run, "observed_bundle_path": state,
                "plan_path": b + "\\place-plan.json", "approval_request_path": b + "\\place-request.json"}
        planned = self.call("place", "design.pcb.plan", plan)
        self.call("place", "design.pcb.apply", {**plan, "expected_plan_hash": planned["plan_hash"],
                                                "journal_path": b + "\\place-journal.json", "receipt_path": b + "\\place-receipt.json"})

    def rules(self) -> None:
        board = json.loads((EX / f"{PROJECT}.board.json").read_text())
        self.call("rules", "pcb.rules.apply", {"path": self.pcb, "expected_sha256": self.sha(), "allow_replace": True, "rules": board["rules"],
                                               "batch_check": board["batch_check"]})

    def routes(self) -> None:
        board = json.loads((EX / f"{PROJECT}.board.json").read_text())
        self.call("routes", "pcb.routing.topology.apply", {"path": self.pcb, "expected_sha256": self.sha(), "reconnect": [],
                                                           "managed_prefix": board["routing"]["managed_prefix"],
                                                           "routes": board["routing"]["routes"]})
        self.call("routes", "pcb.maintenance.run", {"path": self.pcb, "expected_sha256": self.sha(), "operation": "repour-all"})

    def stitch(self) -> None:
        board = json.loads((EX / f"{PROJECT}.board.json").read_text())
        self.call("stitch", "pcb.stitching.apply", {"path": self.pcb, "expected_sha256": self.sha(), "stitching": board["stitching"]})

    def silk(self) -> None:
        board = json.loads((EX / f"{PROJECT}.board.json").read_text())
        self.call("silk", "pcb.silkscreen.apply", {"path": self.pcb, "expected_sha256": self.sha(), "placements": board["designators"]})

    def finish(self) -> None:
        for operation in ("reanalyze-nets", "reset-error-markers"):
            result = self.call("finish", "pcb.maintenance.run", {"path": self.pcb, "expected_sha256": self.sha(), "operation": operation})
        if result.get("remaining_violation_count"):
            raise SystemExit(f"violation objects left after the reset: {result['remaining_violation_count']}")

    def check(self) -> None:
        result = self.call("check", "pcb.drc", {"path": self.pcb})
        rows = result.get("violations") or []
        collision = result.get("collision") or {}
        self.state["drc"] = {"passed": result.get("drc_passed"), "rows": len(rows), "collision_rows": collision.get("violation_count"),
                             "sha256": self.sha()}
        for row in rows:
            print("DRC", row.get("short_descriptor"))
        if rows or not result.get("drc_passed") or collision.get("violation_count"):
            raise SystemExit(f"DRC is not clean: {len(rows)} rows, collision {collision.get('violation_count')}")

    def render(self) -> None:
        out = self.host(".build", "render")
        jobs = [("2d", {}), ("layers", {"layers": ["Top Layer", "Bottom Layer", "Top Overlay", "Bottom Overlay"]}),
                ("ortho", {"views": ["top", "bottom", "isometric"], "projection": "orthographic"}),
                ("persp", {"views": ["top", "bottom", "isometric"], "projection": "perspective"})]
        for name, extra in jobs:
            result = self.call("render", "render.document", {"path": self.pcb, "output_directory": out + "\\" + name, "force": True, **extra})
            if self.args.renders:
                for capture in captures(result):
                    target = Path(self.args.renders) / name / capture["path"].replace("\\", "/").rsplit("/", 1)[-1]
                    target.parent.mkdir(parents=True, exist_ok=True)
                    self.bridge.download_artifact(capture["path"], capture["sha256"], target)

    # ---------------------------------------------------------------- bundle transfer (etch artifact routes)
    def download_tree(self, native_dir: str, local: Path) -> None:
        """A pulled bundle is content-addressed (objects/sha256/xx/rest): fetch the manifest, then every object it
        reaches, each verified against its own hash."""
        import re
        from etch_for_altium.managed_bridge import ManagedBridgeError
        local.mkdir(parents=True, exist_ok=True)
        manifest = native_dir + "\\manifest.json"
        self.bridge.download_artifact(manifest, self.sha(manifest), local / "manifest.json")
        queue, seen = [local / "manifest.json"], set()
        while queue:
            for digest in set(re.findall(r"sha256:([0-9a-f]{64})", queue.pop().read_text())) - seen:
                seen.add(digest)
                target = local / "objects" / "sha256" / digest[:2] / digest[2:]
                target.parent.mkdir(parents=True, exist_ok=True)
                try:
                    self.bridge.download_artifact(f"{native_dir}\\objects\\sha256\\{digest[:2]}\\{digest[2:]}", digest, target)
                except ManagedBridgeError:
                    continue   # a hash that names no object (the native file, a policy)
                queue.append(target)

    def upload_tree(self, local: Path, native_dir: str) -> None:
        for path in sorted(p for p in local.rglob("*") if p.is_file()):
            self.bridge.upload_artifact(path, native_dir + "\\" + str(path.relative_to(local)).replace("/", "\\"), overwrite=False)


def captures(value) -> list[dict]:
    """Every rendered PNG (path + sha256) anywhere in a render result."""
    if isinstance(value, dict):
        own = [value] if str(value.get("path", "")).lower().endswith(".png") and value.get("sha256") else []
        return own + [c for v in value.values() for c in captures(v)]
    return [c for v in value for c in captures(v)] if isinstance(value, list) else []


def polygon(pour: dict, gnd: str) -> dict:
    nm = lambda v: round(round(v * 1e6 / 2.54) * 2.54)  # noqa: E731
    settings = {"polygon_type": 0, "pour_over": 1 if pour["pour_over_same_net"] else 0, "hatch_style": 5 if pour["solid"] else 0,
                "track_width_nm": nm(0.254), "grid_nm": nm(0.127), "min_track_nm": nm(0.254), "border_width_nm": 0,
                "arc_approximation_nm": nm(0.00127), "neck_width_threshold_nm": nm(0.127), "island_area_threshold_nm2": 2_500_000_000,
                "remove_dead": pour["remove_dead_copper"], "use_octagons": False, "avoid_obstacles": True, "expand_outline": False,
                "remove_islands_by_area": True, "remove_narrow_necks": True, "clip_acute_corners": False, "mitre_corners": False,
                "draw_removed_necks": False, "draw_removed_islands": False, "draw_dead_copper": False, "ignore_violations": False,
                "auto_generate_name": False, "arc_pour_mode": False}
    layer_id = {"Top Layer": 1, "Bottom Layer": 32}[pour["layer"]]
    return {"schema": "org.etch.pcb-resource", "version": "2.0.0", "address": "pcb/polygon/" + pour["name"].lower().replace("_", "-"),
            "resource_type": "polygon", "ownership": "managed",
            "spec": {"name": pour["name"], "layer_id": layer_id, "layer_name": pour["layer"], "net_address": gnd,
                     "boundary": [{"kind": "line", "vertex_nm": v} for v in pour["outline_nm"]], "pour_settings": settings,
                     "enabled": True, "locked": False},
            "altium": {"object_kind": "IPCB_Polygon", "round_trip_required": True,
                       "properties": {"identity": "unique native name correlated from prior observation"}},
            "ignore_changes": ["/altium/properties/derived_result"]}


def polygon_manager(order: list[str]) -> dict:
    return {"schema": "org.etch.pcb-resource", "version": "2.0.0", "address": "pcb/polygon-manager/main",
            "resource_type": "polygon-manager", "ownership": "managed", "spec": {"order": order, "shelved_polygon_addresses": []},
            "altium": {"object_kind": "IPCB_Polygon collection", "round_trip_required": True, "properties": {
                "ordering_authority": "IPCB_Polygon.PourIndex ascending; numeric gaps are canonicalized away",
                "shelving_authority": "PCBInterfaces.IPCB_Polygon2 Shelve/UnShelve and GetState_Shelved; poured copper remains derived"}}}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--instance", default="default", help="etch instance (profile)")
    parser.add_argument("--work", required=True, help="empty host work folder (a candidate work root)")
    parser.add_argument("--pcblib-template", required=True, help="host path of a native PcbLib to copy and clear")
    parser.add_argument("--schdoc-template", required=True, help="host path of the trusted SchDoc sheet template")
    parser.add_argument("--state", default="demo-board-build.json", help="local state file (resume with --from)")
    parser.add_argument("--from", dest="start", choices=STEPS, default=STEPS[0])
    parser.add_argument("--to", dest="stop", choices=STEPS, default=STEPS[-1])
    parser.add_argument("--renders", help="local folder for the downloaded renders")
    args = parser.parse_args(argv)
    build = Build(args)
    for step in STEPS[STEPS.index(args.start):STEPS.index(args.stop) + 1]:
        getattr(build, "pcb_doc" if step == "pcb" else step)()
        build.state["done"] = step
        build.save()
    print(json.dumps({"done": build.state.get("done"), "drc": build.state.get("drc")}))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
