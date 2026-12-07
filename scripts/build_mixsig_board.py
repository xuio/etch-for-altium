#!/usr/bin/env python3
"""Builds the mixed-signal 4-layer test board (examples/test-boards/mixsig-4l) on the Altium host with etch only.

Same plumbing as ``build_demo_board.py`` (one etch action or CLI command per step, state in a local JSON file,
``--from``/``--to`` to resume). Inputs: the generated SchLib/PcbLib bundles, the sheet book and the board file in
``examples/test-boards/mixsig-4l``; a native PcbLib to copy and clear (``--pcblib-template``).
"""
from __future__ import annotations

import argparse
import json
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(ROOT / "scripts"))
import build_demo_board as demo  # noqa: E402

EX = ROOT / "examples" / "test-boards" / "mixsig-4l"
PROJECT = "MixSig4L"
demo.EX, demo.PROJECT = EX, PROJECT   # the inherited routes/stitch/finish/check steps read this board file
STEPS = ["tmpl", "schlib", "pcblib", "sheets", "pcb", "eco", "setup", "place", "routes", "pours", "stitch", "silk",
         "finish", "check", "fab", "render"]


class Build(demo.Build):
    @property
    def pcb(self) -> str:
        return self.host(PROJECT, PROJECT + ".PcbDoc")

    @property
    def prj(self) -> str:
        return self.host(PROJECT, PROJECT + ".PrjPcb")

    def board(self) -> dict:
        return json.loads((EX / f"{PROJECT}.board.json").read_text())

    def tmpl(self) -> None:
        desired = {"schema": "org.etch.project-scaffold", "version": "1.0.0",
                   "project": {"name": "Tmpl", "options": {}, "class_generation": {}, "connection_matrix": ["N" * 17] * 17},
                   "documents": [{"id": "blank", "kind": "schdoc", "file": "Blank.SchDoc"}]}
        plan = self.call("tmpl", "project.scaffold.plan", {"desired": desired, "destination": self.host("tmpl")})
        self.call("tmpl", "project.scaffold.apply", {"desired": desired, "destination": self.host("tmpl"),
                                                     "expected_desired_hash": plan["desired_hash"]})

    def schlib(self) -> None:
        lib = self.host("MixSig.SchLib")
        self.cli("schlib", "new", lib)
        self.cli("schlib", "apply", lib, str(EX / "MixSig.desired.json"), "--json")
        self.state["schlib_sha256"] = self.sha(lib)

    def pcblib(self) -> None:
        lib = self.host("MixSigFootprints.PcbLib")
        self.cli("pcblib", "new", lib, "--template", self.args.pcblib_template)
        self.cli("pcblib", "apply", lib, str(EX / "MixSigFootprints.desired.json"), "--assets",
                 str(EX / "MixSigFootprints.desired.assets"), "--json")

    def sheets(self) -> None:
        import runpy
        lib = self.host("MixSig.SchLib")
        native = self.state["schlib_sha256"]
        with tempfile.TemporaryDirectory() as tmp:
            hashes = Path(tmp) / "library-hashes.json"
            hashes.write_text(json.dumps({lib: {"bundle_content_hash": "sha256:" + native, "native_sha256": native,
                                                "published_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}}))
            book = Path(tmp) / "MixSig.book.json"
            argv, sys.argv = sys.argv, ["generate_mixsig_book.py", str(book), "sha256:" + native]
            try:
                runpy.run_path(str(ROOT / "scripts" / "generate_mixsig_book.py"), run_name="__main__")
            finally:
                sys.argv = argv
            self.cli("sheets", "sheets", "apply", str(book), "--project", self.prj, "--target", "Main.SchDoc",
                     "--library", lib, "--library-hashes", str(hashes), "--template", self.host("tmpl", "Blank.SchDoc"), "--json")

    def pcb_doc(self) -> None:
        w, h = (round(v * 1_000_000) for v in self.board()["board_mm"])
        self.call("pcb", "pcb.initialize", {"output_path": self.pcb, "vertices_nm": [[0, 0], [w, 0], [w, h], [0, h], [0, 0]]})
        self.call("pcb", "project.documents.add", {"project_path": self.prj, "expected_project_sha256": self.sha(self.prj),
                                                   "paths": [self.pcb, self.host("MixSigFootprints.PcbLib")]})
        self.call("pcb", "schematic.sheet_book.accept", {"target_path": self.host(PROJECT, "Main.SchDoc"), "project_path": self.prj,
                                                         "project": True})

    def eco(self) -> None:
        self.cli("eco", "open", self.prj)
        self.cli("eco", "eco", self.prj, "--pcb", self.pcb, "--apply", "--json")


    def place(self) -> None:
        """Component transforms and the GND pours, declared in the pulled desired bundle and applied natively."""
        from etch_for_altium.design_merkle import build_bundle, read_collections, read_root_document
        from etch_for_altium.schema_migrations import REGISTRY_FINGERPRINT
        import generate_mixsig_board as g
        state, b = self.host(".build", "pull"), self.host(".build")
        self.call("place", "design.pcb.pull", {"path": self.pcb, "output_directory": state})
        with tempfile.TemporaryDirectory() as tmp:
            local = Path(tmp) / "pull"
            self.download_tree(state, local)
            manifest = json.loads((local / "manifest.json").read_text())
            cols = read_collections(local / "manifest.json", local)
            if self.args.dump:
                Path(self.args.dump).write_text(json.dumps({k: v for k, v in cols.items()}, indent=1)[:4_000_000])
            for row in cols["components"]:
                x, y, rot = g.PLACE[row["spec"]["designator"]]
                row["spec"]["at_nm"], row["spec"]["rotation_udeg"], row["ownership"] = [g.nm(x), g.nm(y)], rot * 1_000_000, "managed"
            gnd = next(r["address"] for r in cols["nets"] if r["spec"].get("net_name") == "GND")
            cols["polygons"] = [demo.polygon(p, gnd) for p in g.board()["pours"]]
            cols["polygon-managers"] = [demo.polygon_manager([p["address"] for p in cols["polygons"]])]
            desired = Path(tmp) / "desired"
            build_bundle({"document_kind": manifest["document_kind"], "document_id": manifest["document_id"],
                          "native": manifest["native"], "policy_hash": manifest["policy_hash"], "collections": cols,
                          "loss_report": read_root_document(local / "manifest.json", local, "loss"),
                          "assets": read_root_document(local / "manifest.json", local, "assets")}, desired)
            run = time.strftime("%Y%m%d%H%M%S")
            self.upload_tree(desired, b + "\\desired-" + run)
        plan = {"path": self.pcb, "migration_registry_fingerprint": REGISTRY_FINGERPRINT, "desired_bundle_path": b + "\\desired-" + run,
                "observed_bundle_path": state, "plan_path": b + "\\place-plan-" + run + ".json",
                "approval_request_path": b + "\\place-request-" + run + ".json"}
        planned = self.call("place", "design.pcb.plan", plan)
        self.call("place", "design.pcb.apply", {**plan, "expected_plan_hash": planned["plan_hash"],
                                                "journal_path": b + "\\place-journal-" + run + ".json",
                                                "receipt_path": b + "\\place-receipt-" + run + ".json"})

    def setup(self) -> None:
        """4-layer stackup (GND and +3V3 internal planes) through design.pcb, then net classes, rules and pair constraints."""
        if not self.state.get("stackup_done"):
            self.design_edit("setup", self._stackup)
            self.state["stackup_done"] = True; self.save()
        bd = self.board()
        ops = [{"kind": "upsert-net-class", "name": name, "members": members} for name, members in bd["classes"].items()]
        plan = self.call("setup", "pcb.connectivity.plan", {"path": self.pcb, "expected_sha256": self.sha(), "operations": ops})
        self.call("setup", "pcb.connectivity.apply", {"path": self.pcb, "expected_sha256": self.sha(), "operations": ops,
                                                      "expected_plan_hash": plan.get("plan_hash")})
        self.call("setup", "pcb.rules.apply", {"path": self.pcb, "expected_sha256": self.sha(), "allow_replace": True, "rules": bd["rules"],
                                               "batch_check": bd["batch_check"]})
        self.call("setup", "pcb.routing.constraints.apply", {"path": self.pcb, "expected_sha256": self.sha(), "allow_replace": True,
                                                             "rules": bd["constraints"]})

    @staticmethod
    def _stackup(cols: dict) -> None:
        nets = {r["spec"].get("net_name"): r["address"] for r in cols["nets"]}
        stack = cols["layer-stacks"][0]
        top, bottom = stack["spec"]["layers"]
        def diel(h_nm, er):
            return {"dielectric_constant_ppm": er, "height_nm": h_nm, "is_stiffener": False, "loss_tangent_ppb": 0,  # loss tangent does not round-trip (reads back 0)
                   
                    "material": "FR-4", "type": 0}
        top = {**top, "copper_thickness_nm": 35000, "dielectric": diel(210400, 4400000)}
        p1 = {"copper_thickness_nm": 15200, "dielectric": diel(1065000, 4600000), "index": 1, "layer_id": 39,
              "name": "GND Plane", "plane_net_address": nets["GND"], "role": "internal-plane"}
        p2 = {"copper_thickness_nm": 15200, "dielectric": diel(210400, 4400000), "index": 2, "layer_id": 40,
              "name": "3V3 Plane", "plane_net_address": nets["+3V3"], "role": "internal-plane"}
        bottom = {**bottom, "index": 3, "copper_thickness_nm": 35000}
        stack["spec"]["layers"] = [top, p1, p2, bottom]
        stack["ownership"] = "managed"

    def design_edit(self, step: str, edit) -> None:
        from etch_for_altium.design_merkle import build_bundle, read_collections, read_root_document
        from etch_for_altium.schema_migrations import REGISTRY_FINGERPRINT
        run = time.strftime("%Y%m%d%H%M%S")
        state, b = self.host(".build", "pull-" + run), self.host(".build")
        self.call(step, "design.pcb.pull", {"path": self.pcb, "output_directory": state})
        with tempfile.TemporaryDirectory() as tmp:
            local = Path(tmp) / "pull"
            self.download_tree(state, local)
            manifest = json.loads((local / "manifest.json").read_text())
            cols = read_collections(local / "manifest.json", local)
            edit(cols)
            desired = Path(tmp) / "desired"
            build_bundle({"document_kind": manifest["document_kind"], "document_id": manifest["document_id"],
                          "native": manifest["native"], "policy_hash": manifest["policy_hash"], "collections": cols,
                          "loss_report": read_root_document(local / "manifest.json", local, "loss"),
                          "assets": read_root_document(local / "manifest.json", local, "assets")}, desired)
            self.upload_tree(desired, b + "\\desired-" + run)
        plan = {"path": self.pcb, "migration_registry_fingerprint": REGISTRY_FINGERPRINT, "desired_bundle_path": b + "\\desired-" + run,
                "observed_bundle_path": state, "plan_path": b + "\\" + step + "-plan-" + run + ".json",
                "approval_request_path": b + "\\" + step + "-request-" + run + ".json"}
        planned = self.call(step, "design.pcb.plan", plan)
        self.call(step, "design.pcb.apply", {**plan, "expected_plan_hash": planned["plan_hash"],
                                             "journal_path": b + "\\" + step + "-journal-" + run + ".json",
                                             "receipt_path": b + "\\" + step + "-receipt-" + run + ".json"})

    def pours(self) -> None:
        pass  # GND pours on Top and Bottom are declared with the placement (design.pcb polygons)

    def silk(self) -> None:
        pass  # designator placement not generated yet (finding)

    def fab(self) -> None:
        pass

    def render(self) -> None:
        out = self.host(".build", "render")
        jobs = [(self.pcb, "2d", {}), (self.pcb, "layers", {"layers": ["Top Layer", "Bottom Layer", "Top Overlay"]}),
                (self.pcb, "3d", {"views": ["top", "bottom", "isometric"], "projection": "perspective"})]
        jobs += [(self.host(PROJECT, d), "sch-" + d.split(".")[0], {}) for d in ("Main.SchDoc", "Power.SchDoc", "Ethernet.SchDoc", "Analog.SchDoc")]
        for path, name, extra in jobs:
            if self.args.only and name not in self.args.only:
                continue
            result = self.call("render", "render.document", {"path": path, "output_directory": out + "\\" + name, "force": True, **extra})
            if self.args.renders:
                for capture in demo.captures(result):
                    target = Path(self.args.renders) / (name + "-" + capture["path"].replace("\\", "/").rsplit("/", 1)[-1])
                    target.parent.mkdir(parents=True, exist_ok=True)
                    self.bridge.download_artifact(capture["path"], capture["sha256"], target)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--instance", default="default")
    parser.add_argument("--work", required=True, help="empty host work folder (a candidate work root)")
    parser.add_argument("--pcblib-template", required=True, help="host path of a native PcbLib to copy and clear")
    parser.add_argument("--state", default="mixsig-board-build.json")
    parser.add_argument("--from", dest="start", choices=STEPS, default=STEPS[0])
    parser.add_argument("--to", dest="stop", choices=STEPS, default=STEPS[-1])
    parser.add_argument("--renders", help="local folder for the downloaded renders")
    parser.add_argument("--only", action="append", help="render only these jobs")
    parser.add_argument("--dump", help="write the pulled board collections to this local file")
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
