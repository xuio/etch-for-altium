#!/usr/bin/env python3
"""Second board, multi-board project, wiring harness, panel and Draftsman drawings for the audio test board.

Runs after build.py (the audio board must exist in --work) and after scripts/build_demo_board.py built the
demo supply board in --supply-work. Each stage is one or more etch actions; a stage failure is recorded in the
--state file and the next stage still runs (`--only` limits the stages).

 1. ``harness``     harness.document.create (free-document wiring diagram: Altium connects harness wires only
                    in a .PrjHar or Free Documents, not in a .PrjPcb) + harness.wiring.apply:
                    supply header X2 (3V3, GND) to the audio board's input header X1. Runs before the multi-board
                    create: after a PrjMbd create, Altium reports the new wiring diagram twice (duplicate key).
 2. ``multiboard``  multiboard.project.create (PrjMbd + MbsDoc + MbaDoc, both boards), assembly inspect/validate
 3. ``panel``       pcb.panel.plan + pcb.panel.apply: 2 x 2 routed panel with rails, fiducials, tooling holes
 4. ``drawings``    design.draftsman.drawing.plan/apply/export: assembly and fabrication drawings as PDF
"""
from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(ROOT / "src"))
STAGES = ["harness", "multiboard", "panel", "drawings"]

ASSEMBLY = {"schema": "org.etch.draftsman-drawing", "version": "1.0.0", "pages": [{"items": [
    {"kind": "assembly-view", "side": "top", "at_mm": [20, 110]},
    {"kind": "bom", "side": "all", "at_mm": [100, 25]},
    {"kind": "note", "width_mm": 110, "at_mm": [160, 180],
     "lines": ["Assemble per IPC-A-610, class 2.", "Lead-free solder; RoHS compliant.",
               "Channels A to D are identical (room CH1 to CH4)."]}]}]}
FABRICATION = {"schema": "org.etch.draftsman-drawing", "version": "1.0.0", "pages": [{"items": [
    {"kind": "fabrication-view", "side": "top", "at_mm": [20, 110]},
    {"kind": "drill-view", "at_mm": [80, 110]},
    {"kind": "drill-table", "at_mm": [150, 150]},
    {"kind": "layer-stack-legend", "at_mm": [20, 25]},
    {"kind": "note", "width_mm": 70, "at_mm": [215, 90],
     "lines": ["FR-4, 1.6 mm, 2 layers, 1 oz copper.", "ENIG finish, green solder mask, white legend.",
               "Dimensions in mm."]}]}]}


class System:
    def __init__(self, args):
        from etch_for_altium import etch_daily
        self.args = args
        ns = argparse.Namespace(url=None, url_explicit=False, token_file=None, config=None, timeout=None,
                                instance=args.instance, command="build-system", snapshot=None)
        self.bridge = etch_daily.configured_bridge(ns)
        self.stager = etch_daily.Stager(self.bridge, etch_daily.load_settings())
        self.state_path = Path(args.state)
        self.state = json.loads(self.state_path.read_text()) if self.state_path.exists() else {}
        w, s = args.work.rstrip("\\"), args.supply_work.rstrip("\\")
        self.audio_dir, self.supply_dir = w + "\\EtchAudio4", s + "\\EtchDemoUsbLdo"
        self.audio_prj, self.audio_pcb = self.audio_dir + "\\EtchAudio4.PrjPcb", self.audio_dir + "\\EtchAudio4.PcbDoc"
        self.supply_prj, self.supply_pcb = self.supply_dir + "\\EtchDemoUsbLdo.PrjPcb", self.supply_dir + "\\EtchDemoUsbLdo.PcbDoc"
        self.system_dir = w + "\\" + args.system_folder

    def sha(self, path):
        return self.stager.remote_sha256(path)

    def call(self, stage, action, params):
        from etch_for_altium.managed_bridge import ManagedBridgeError
        try:
            result = self.bridge.call(action, params)
        except ManagedBridgeError as error:
            result = {"error": error.payload or str(error)}
        row = {"stage": stage, "action": action, "status": result.get("status"),
               "error": json.dumps(result.get("error"))[:1500] if result.get("error") else None}
        self.state.setdefault("log", []).append(row)
        self.state.setdefault("results", {})[f"{stage}:{action}"] = result
        print(json.dumps(row))
        if result.get("error"):
            raise RuntimeError(action)
        return result

    # ------------------------------------------------------------------ stages
    def multiboard(self):
        prj = self.system_dir + "\\Audio4System.PrjMbd"
        # The child projects must not be open: creating the multi-board project reloads them.
        for child in (self.audio_prj, self.supply_prj):
            self.call("multiboard", "workspace.close_project", {"project_path": child})
        try:
            self.call("multiboard", "multiboard.project.create", {
                "project_path": prj, "child_projects": [self.audio_prj, self.supply_prj],
                "system_path": self.system_dir + "\\Audio4System.MbsDoc", "import_children": True,
                "assembly_path": self.system_dir + "\\Audio4System.MbaDoc",
                "assembly_pcb_paths": [self.audio_pcb, self.supply_pcb]})
        finally:
            # The children stay closed after the create, whether it succeeded or was refused (e.g. multi-board writes
            # off); the later stages (harness document, Draftsman export) need both board projects open again.
            for child in (self.audio_prj, self.supply_prj):
                self.call("multiboard", "workspace.open_project", {"project_path": child})
        self.call("multiboard", "multiboard.inspect", {"path": prj})
        self.call("multiboard", "multiboard.assembly.inspect", {"path": self.system_dir + "\\Audio4System.MbaDoc"})
        self.call("multiboard", "multiboard.assembly.validate", {"path": self.system_dir + "\\Audio4System.MbaDoc"})

    def harness(self):
        wir = self.audio_dir + "\\SupplyCable.WirDoc"
        if not self.sha(wir):
            # A rerun keeps the wiring diagram an earlier run created; harness.wiring.apply rewrites it. No project_path:
            # a WirDoc in the .PrjPcb gets no wire connectivity (422 HARNESS_WIRING_PROJECT_UNSUPPORTED).
            self.call("harness", "harness.document.create", {"path": wir, "kind": "wiring-diagram"})
        m = 10000  # internal units per mil
        self.call("harness", "harness.wiring.apply", {"path": wir, "expected_sha256": self.sha(wir), "connectors": [
            {"id": "P1", "designator": "P1", "at_internal": [2000 * m, 5000 * m], "side": "right",
             "comment": "Supply board X2 (3.3 V out)", "pins": [{"designator": "1", "name": "3V3"}, {"designator": "2", "name": "GND"}]},
            {"id": "P2", "designator": "P2", "at_internal": [6000 * m, 5000 * m], "side": "left",
             "comment": "Audio board X1 (3.3 V in)", "pins": [{"designator": "1", "name": "3V3"}, {"designator": "2", "name": "GND"}]}],
            "wires": [{"id": "W1", "from": "P1.1", "to": "P2.1", "color_name": "Red", "designator": "W1"},
                      {"id": "W2", "from": "P1.2", "to": "P2.2", "color_name": "Black", "designator": "W2"}]})
        self.call("harness", "harness.document.inspect", {"path": wir})

    def panel(self):
        params = {"path": self.audio_dir + "\\EtchAudio4Panel.PcbDoc", "project_path": self.audio_prj, "panel": {
            "source_path": self.audio_pcb, "columns": 2, "rows": 2, "rails": {"width_nm": 5000000, "sides": ["bottom", "top"]},
            "fiducials": {"count": 3}, "tooling_holes": {"count": 4}, "gap_nm": 2000000, "rail_gap_nm": 2000000}}
        if not self.sha(params["path"]):
            # pcb.panel.apply binds to an existing panel document: start it as an empty board (the layout replaces the outline).
            self.call("panel", "pcb.initialize", {"output_path": params["path"],
                                                  "vertices_nm": [[0, 0], [10000000, 0], [10000000, 10000000], [0, 10000000], [0, 0]]})
        plan = self.call("panel", "pcb.panel.plan", params)
        self.call("panel", "pcb.panel.apply", {**params, "expected_sha256": plan["sha256"],
                                               "expected_project_sha256": plan["project_sha256"]})

    def drawings(self):
        build = self.audio_dir + "\\.build"
        for name, spec in (("EtchAudio4Assembly", ASSEMBLY), ("EtchAudio4Fabrication", FABRICATION)):
            path = f"{self.audio_dir}\\{name}.PcbDwf"
            base = {"path": path, "desired": spec, "project_path": self.audio_prj, "pcb_path": self.audio_pcb}
            plan = self.call("drawings", "design.draftsman.drawing.plan", base)
            run = time.strftime("%Y%m%d%H%M%S")
            self.call("drawings", "design.draftsman.drawing.apply", {**base, "expected_plan_hash": plan.get("plan_hash") or plan["content_hash"],
                                                                     "journal_path": f"{build}\\{name}-{run}-journal.json",
                                                                     "receipt_path": f"{build}\\{name}-{run}-receipt.json"})
            self.call("drawings", "design.draftsman.drawing.export", {"path": path, "pdf_path": f"{build}\\{name}.pdf"})


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--instance", default="default")
    parser.add_argument("--work", required=True, help="host folder that build.py built the audio board in")
    parser.add_argument("--supply-work", required=True, help="host folder that build_demo_board.py built the supply board in")
    parser.add_argument("--state", default="audio4-system.json")
    parser.add_argument("--system-folder", default="Audio4System", help="folder (under --work) for the multi-board project")
    parser.add_argument("--only", action="append", choices=STAGES)
    args = parser.parse_args(argv)
    system = System(args)
    failed = []
    for stage in args.only or STAGES:
        try:
            getattr(system, stage)()
        except Exception as error:  # noqa: BLE001 - record and continue with the next stage
            failed.append(f"{stage}: {error}")
        system.state_path.write_text(json.dumps(system.state, indent=1))
    print(json.dumps({"failed": failed}))
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
