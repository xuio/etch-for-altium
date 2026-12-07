#!/usr/bin/env python3
"""Builds the six-layer BGA test board (examples/test-boards/bga6) on the Altium host with etch only.

Same shape as ``build_demo_board.py`` (whose plumbing it reuses), plus the steps a dense six-layer board needs:

 1. ``schlib``  etch new + apply EtchBga6.SchLib          9. ``planes``  pcb.planes.apply (+1V0 split on the power plane)
 2. ``pcblib``  etch new --template + apply the PcbLib    10. ``routes``  pcb.routing.topology.apply (fanout + routes)
 3. ``sheets``  etch sheets apply (three sheets)          11. ``tune``    pcb.routing.tuning.apply (HyperBus lengths)
 4. ``pcb``     pcb.initialize + project.documents.add    12. ``silk``    pcb.silkscreen.apply (auto)
 5. ``eco``     etch eco --apply                          13. ``finish``  reanalyze-nets + reset-error-markers
 6. ``stack``   design.pcb.apply: six-layer stack         14. ``check``   pcb.drc (+ component clearance)
 7. ``place``   design.pcb.apply: placement + pours       15. ``render``  2D/3D renders
 8. ``rules``   pcb.rules.apply

Board data (placement, stackup, rules, routes) comes from ``bga6_board.py``; the routes are found by its grid router
because etch has no fanout or routing action.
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

EX = ROOT / "examples" / "test-boards" / "bga6"
PROJECT = "EtchBga6"
STEPS = ["schlib", "pcblib", "sheets", "pcb", "eco", "stack", "place", "rules", "planes", "routes", "tune", "silk",
         "finish", "check", "render"]


class Build(demo.Build):
    def schlib(self) -> None:
        lib = self.host("EtchBga6.SchLib")
        self.cli("schlib", "new", lib)
        self.cli("schlib", "apply", lib, str(EX / "EtchBga6.desired.json"), "--json")
        self.state["schlib_sha256"] = self.sha(lib)

    def pcblib(self) -> None:
        lib = self.host("EtchBga6Footprints.PcbLib")
        self.cli("pcblib", "new", lib, "--template", self.args.pcblib_template)
        self.cli("pcblib", "apply", lib, str(EX / "EtchBga6Footprints.desired.json"), "--assets",
                 str(EX / "EtchBga6Footprints.desired.assets"), "--json")

    def sheets(self) -> None:
        import runpy
        lib = self.host("EtchBga6.SchLib")
        native = self.state["schlib_sha256"]
        with tempfile.TemporaryDirectory() as tmp:
            hashes = Path(tmp) / "library-hashes.json"
            hashes.write_text(json.dumps({lib: {"bundle_content_hash": "sha256:" + native, "native_sha256": native,
                                                "published_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}}))
            book = Path(tmp) / "EtchBga6.book.json"
            argv, sys.argv = sys.argv, ["generate_bga6_book.py", str(book), "sha256:" + native]
            try:
                runpy.run_path(str(ROOT / "scripts" / "generate_bga6_book.py"), run_name="__main__")
            finally:
                sys.argv = argv
            self.cli("sheets", "sheets", "apply", str(book), "--project", self.prj, "--target", "Bga6.SchDoc",
                     "--library", lib, "--library-hashes", str(hashes), "--template", self.args.schdoc_template, "--json")

    def board(self) -> dict:
        import bga6_board
        return bga6_board.board()

    def pcb_doc(self) -> None:
        w, h = (round(v * 1_000_000) for v in self.board()["board_mm"])
        self.call("pcb", "pcb.initialize", {"output_path": self.pcb, "vertices_nm": [[0, 0], [w, 0], [w, h], [0, h], [0, 0]]})
        self.call("pcb", "project.documents.add", {"project_path": self.prj, "expected_project_sha256": self.sha(self.prj),
                                                   "paths": [self.pcb, self.host("EtchBga6Footprints.PcbLib")]})
        self.call("pcb", "schematic.sheet_book.accept", {"target_path": self.host(PROJECT, "Bga6.SchDoc"), "project_path": self.prj,
                                                         "project": True})

    # ---------------------------------------------------------------- desired-bundle edits through design.pcb.plan/apply
    def edit_bundle(self, step: str, edit) -> None:
        from etch_for_altium.design_merkle import build_bundle, read_collections, read_root_document
        from etch_for_altium.schema_migrations import REGISTRY_FINGERPRINT
        b = self.host(".build")
        observed = self.host(".build", f"{step}-pull")
        self.call(step, "design.pcb.pull", {"path": self.pcb, "output_directory": observed})
        run = time.strftime("%Y%m%d%H%M%S")
        with tempfile.TemporaryDirectory() as tmp:
            local = Path(tmp) / "pull"
            self.download_tree(observed, local)
            manifest = json.loads((local / "manifest.json").read_text())
            cols = read_collections(local / "manifest.json", local)
            if self.args.dump:
                Path(self.args.dump).write_text(json.dumps(cols, indent=1, default=str))
            edit(cols)
            desired = Path(tmp) / "desired"
            build_bundle({"document_kind": manifest["document_kind"], "document_id": manifest["document_id"],
                          "native": manifest["native"], "policy_hash": manifest["policy_hash"], "collections": cols,
                          "loss_report": read_root_document(local / "manifest.json", local, "loss"),
                          "assets": read_root_document(local / "manifest.json", local, "assets")}, desired)
            self.upload_tree(desired, b + f"\\{step}-desired-{run}")
        plan = {"path": self.pcb, "migration_registry_fingerprint": REGISTRY_FINGERPRINT,
                "desired_bundle_path": b + f"\\{step}-desired-{run}", "observed_bundle_path": observed,
                "plan_path": b + f"\\{step}-plan.json", "approval_request_path": b + f"\\{step}-request.json"}
        planned = self.call(step, "design.pcb.plan", plan)
        self.call(step, "design.pcb.apply", {**plan, "expected_plan_hash": planned["plan_hash"],
                                             "journal_path": b + f"\\{step}-journal.json", "receipt_path": b + f"\\{step}-receipt.json"})

    def stack(self) -> None:
        import bga6_board
        self.edit_bundle("stack", bga6_board.edit_stack)

    def place(self) -> None:
        import bga6_board
        self.edit_bundle("place", bga6_board.edit_place)

    def rules(self) -> None:
        board = self.board()
        self.call("rules", "pcb.rules.apply", {"path": self.pcb, "expected_sha256": self.sha(), "allow_replace": True,
                                               "rules": board["rules"], "batch_check": board["batch_check"]})

    def planes(self) -> None:
        board = self.board()
        self.call("planes", "pcb.planes.apply", {"path": self.pcb, "expected_sha256": self.sha(), **board["planes"]})

    def routes(self) -> None:
        board = self.board()
        self.call("routes", "pcb.routing.topology.apply", {"path": self.pcb, "expected_sha256": self.sha(), "reconnect": [],
                                                           "managed_prefix": board["routing"]["managed_prefix"],
                                                           "routes": board["routing"]["routes"]})

    def tune(self) -> None:
        board = self.board()
        if board.get("tuning"):
            self.call("tune", "pcb.routing.tuning.apply", {"path": self.pcb, "expected_sha256": self.sha(), **board["tuning"]})

    def silk(self) -> None:
        self.call("silk", "pcb.silkscreen.apply", {"path": self.pcb, "expected_sha256": self.sha(), **self.board()["silk"]})

    def render(self) -> None:
        out = self.host(".build", "render")
        jobs = [("2d", {}), ("layers", {"layers": ["Top Layer", "Bottom Layer", "Top Overlay", "Bottom Overlay"]}),
                ("ortho", {"views": ["top", "bottom", "isometric"], "projection": "orthographic"})]
        for name, extra in jobs:
            result = self.call("render", "render.document", {"path": self.pcb, "output_directory": out + "\\" + name, "force": True, **extra})
            if self.args.renders:
                for capture in demo.captures(result):
                    target = Path(self.args.renders) / name / capture["path"].replace("\\", "/").rsplit("/", 1)[-1]
                    target.parent.mkdir(parents=True, exist_ok=True)
                    self.bridge.download_artifact(capture["path"], capture["sha256"], target)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--instance", default="default")
    parser.add_argument("--work", required=True)
    parser.add_argument("--pcblib-template", required=True)
    parser.add_argument("--schdoc-template", required=True)
    parser.add_argument("--state", default="bga6-board-build.json")
    parser.add_argument("--from", dest="start", choices=STEPS, default=STEPS[0])
    parser.add_argument("--to", dest="stop", choices=STEPS, default=STEPS[-1])
    parser.add_argument("--renders")
    parser.add_argument("--dump", help="write the pulled collections of a bundle step here (debug)")
    args = parser.parse_args(argv)
    demo.PROJECT = PROJECT
    build = Build(args)
    for step in STEPS[STEPS.index(args.start):STEPS.index(args.stop) + 1]:
        getattr(build, "pcb_doc" if step == "pcb" else step)()
        build.state["done"] = step
        build.save()
    print(json.dumps({"done": build.state.get("done"), "drc": build.state.get("drc")}))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
