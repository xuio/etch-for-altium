#!/usr/bin/env python3
"""Builds the four-channel audio test board end to end on the Altium host with etch only.

Same plumbing and resumable state as scripts/build_demo_board.py; the board-specific steps are:

 1. ``schlib``    etch new + etch apply EtchAudio.SchLib (EtchAudio.desired.json)
 2. ``pcblib``    etch new --template + etch apply EtchDemoFootprints.PcbLib (the demo footprint library, unchanged)
 3. ``sheets``    etch sheets apply EtchAudio4.book.json (Top + Channel, netlist check)
 4. ``channels``  schematic.channels.inspect/plan/apply: Repeat(CH,1,4), designators $Component_$RoomName, rooms on
 5. ``pcb``       pcb.initialize (board outline) + project.documents.add + schematic.sheet_book.accept
 6. ``eco``       etch open + etch eco --apply (40+ components, per-channel classes and rooms)
 7. ``place`` .. ``render``: as the demo board, from EtchAudio4.board.json (generate_board.py)

Usage: python3 examples/test-boards/audio4/build.py --instance <id> --work <host folder> --pcblib-template <PcbLib>
       --schdoc-template <SchDoc> [--from step] [--to step] [--renders <local dir>]
"""
from __future__ import annotations

import json
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(ROOT / "scripts"))
sys.path.insert(0, str(HERE))
import build_demo_board as demo  # noqa: E402

PROJECT = "EtchAudio4"
demo.PROJECT = PROJECT
CHANNELS = 4
STEPS = ["schlib", "pcblib", "sheets", "channels", "pcb", "eco", "place", "rules", "routes", "stitch", "silk", "finish",
         "check", "render"]
demo.STEPS = STEPS


def board() -> dict:
    return json.loads((HERE / f"{PROJECT}.board.json").read_text())


class Build(demo.Build):
    def schlib(self) -> None:
        lib = self.host("EtchAudio.SchLib")
        self.cli("schlib", "new", lib)
        self.cli("schlib", "apply", lib, str(HERE / "EtchAudio.desired.json"), "--json")
        self.state["schlib_sha256"] = self.sha(lib)

    def sheets(self) -> None:
        import generate_book
        lib = self.host("EtchAudio.SchLib")
        native = self.state["schlib_sha256"]
        with tempfile.TemporaryDirectory() as tmp:
            hashes = Path(tmp) / "library-hashes.json"
            hashes.write_text(json.dumps({lib: {"bundle_content_hash": "sha256:" + native, "native_sha256": native,
                                                "published_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}}))
            book = Path(tmp) / f"{PROJECT}.book.json"
            book.write_text(json.dumps(generate_book.book("sha256:" + native), indent=1))
            self.cli("sheets", "sheets", "apply", str(book), "--project", self.prj, "--target", "Top.SchDoc",
                     "--library", lib, "--library-hashes", str(hashes), "--template", self.args.schdoc_template, "--json")

    def channels(self) -> None:
        observed = self.call("channels", "schematic.channels.inspect", {"project_path": self.prj})
        self.state["channels_inspect"] = observed
        symbol = next(s for sheet in observed["sheets"] for s in sheet["sheet_symbols"] if s["file_name"] == "Channel.SchDoc")
        desired = {"channels": [{"document": "Top.SchDoc", "stable_id": symbol["stable_id"], "name": "CH", "first": 1,
                                 "last": CHANNELS}],
                   "naming": {"room_naming_style": "FlatNumericWithNames", "designator_format": "$Component$ChannelAlpha",
                              "room_level_separator": "_"},
                   "rooms": {"Channel.SchDoc": True}}
        plan = self.call("channels", "schematic.channels.plan", {"project_path": self.prj, "desired": desired})
        self.state["channels_plan"] = plan
        if not plan.get("empty", (plan.get("summary") or {}).get("empty", False)):
            self.call("channels", "schematic.channels.apply", {"project_path": self.prj, "desired": desired,
                                                               "expected_plan_hash": plan["plan_hash"]})

    def pcb_doc(self) -> None:
        w, h = (round(v * 1_000_000) for v in board()["board_mm"])
        self.call("pcb", "pcb.initialize", {"output_path": self.pcb, "vertices_nm": [[0, 0], [w, 0], [w, h], [0, h], [0, 0]]})
        self.call("pcb", "project.documents.add", {"project_path": self.prj, "expected_project_sha256": self.sha(self.prj),
                                                   "paths": [self.pcb, self.host("EtchDemoFootprints.PcbLib")]})
        self.call("pcb", "schematic.sheet_book.accept", {"target_path": self.host(PROJECT, "Top.SchDoc"), "project_path": self.prj,
                                                         "project": True})

    def place(self) -> None:
        import generate_board as g
        demo.generate_demo_board = g  # the demo step reads PLACE, nm() and board()["pours"] from this module
        sys.modules["generate_demo_board"] = g
        from etch_for_altium import design_merkle
        original = design_merkle.read_collections
        rooms = board()["rooms"]

        def with_rooms(*args, **kwargs):
            """The ECO creates one room per channel at a default spot; move each onto its channel row."""
            cols = original(*args, **kwargs)
            for row in cols.get("rooms", []):
                spec, rect = row["spec"], rooms.get(row["spec"].get("name"))
                self.state.setdefault("rooms_pulled", []).append(json.loads(json.dumps(spec)))
                if rect is None:
                    continue
                x1, y1, x2, y2 = rect
                corners = [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]
                rect_now = spec.get("rectangle_nm")
                if isinstance(rect_now, dict):
                    spec["rectangle_nm"] = dict(zip(sorted(rect_now), [x1, x2, y1, y2])) if set(rect_now) == {"x1", "x2", "y1", "y2"} else rect_now
                elif isinstance(rect_now, list) and len(rect_now) == 4 and not isinstance(rect_now[0], list):
                    spec["rectangle_nm"] = [x1, y1, x2, y2]
                elif isinstance(rect_now, list):
                    spec["rectangle_nm"] = [[x1, y1], [x2, y2]]
                bnow = spec.get("boundary_nm")
                if isinstance(bnow, list) and bnow and isinstance(bnow[0], dict):
                    spec["boundary_nm"] = [{**bnow[0], "vertex_nm": c} for c in corners]
                elif isinstance(bnow, list):
                    spec["boundary_nm"] = corners
                row["ownership"] = "managed"
            return cols

        design_merkle.read_collections = with_rooms
        try:
            super().place()
        finally:
            design_merkle.read_collections = original

    def rules(self) -> None:
        self.call("rules", "pcb.rules.apply", {"path": self.pcb, "expected_sha256": self.sha(), "allow_replace": True,
                                               "rules": board()["rules"], "batch_check": board()["batch_check"]})

    def routes(self) -> None:
        b = board()
        self.call("routes", "pcb.routing.topology.apply", {"path": self.pcb, "expected_sha256": self.sha(), "reconnect": [],
                                                           "managed_prefix": b["routing"]["managed_prefix"],
                                                           "routes": b["routing"]["routes"]})
        self.call("routes", "pcb.maintenance.run", {"path": self.pcb, "expected_sha256": self.sha(), "operation": "repour-all"})

    def stitch(self) -> None:
        self.call("stitch", "pcb.stitching.apply", {"path": self.pcb, "expected_sha256": self.sha(), "stitching": board()["stitching"]})

    def silk(self) -> None:
        self.call("silk", "pcb.silkscreen.apply", {"path": self.pcb, "expected_sha256": self.sha(), "placements": board()["designators"]})


def main(argv: list[str] | None = None) -> int:
    demo.Build = Build
    return demo.main(argv)


if __name__ == "__main__":
    raise SystemExit(main())
