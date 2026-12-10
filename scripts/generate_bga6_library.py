#!/usr/bin/env python3
"""Libraries of the six-layer BGA test board (examples/test-boards/bga6).

Symbols are drawn by construction (``etch_for_altium.symbol_style``) and linted before they are written:

- XC7S15_FTGB196: Spartan-7 FPGA, 196-ball 1.0 mm BGA, four parts (bank 34, bank 14, configuration, power).
  The ball list comes from the vendor package file (``xc7s15ftgb196pkg.txt``, downloaded from the vendor's
  package-file page; pass it with ``--package-file``).
- HYPERRAM_X8_BGA24: 64 Mbit HyperBus DRAM, 24-ball 1.0 mm BGA (5 x 5 array, A1 depopulated).
- OSC_3225: 3.2 x 2.5 mm four-pad clock oscillator (OE, GND, OUT, VDD).
- RES, CAP, LED and HDR_1X6 reuse the public demo library symbols.

Footprints: the two BGAs come from Altium's IPC footprint generator (``ipc/bga6-bga.csv`` with ``etch ipc``,
then merged here from the pulled PcbLib bundle given with ``--ipc-bundle``); the 0603 passives, the LED and the
1x6 header are the demo footprints; the oscillator is drawn here with a multi-solid body.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(ROOT / "scripts"))

from etch_for_altium.symbol_lint import format_findings, lint_bundle  # noqa: E402
from etch_for_altium.symbol_style import Group, Part, Pin, boxed, to_bundle_resource  # noqa: E402

OUT = ROOT / "examples" / "test-boards" / "bga6"
DEMO = ROOT / "examples" / "demo-usb-ldo"
FPGA, HRAM, OSC = "XC7S15_FTGB196", "HYPERRAM_X8_BGA24", "OSC_3225"
BGA196, BGA24, OSCFP = "BGA196C100P14X14_1500X1500X155N", "BGA24C100P5X5_600X800X100N", "OSC_3225_4P"
ROWS = "ABCDEFGHJKLMNP"


def package_balls(path: Path) -> dict[str, str]:
    """Ball -> pin name from the vendor package file (lines `<ball> <name> <group> <bank> ...`)."""
    balls = {}
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        cols = line.split()
        if len(cols) >= 2 and re.fullmatch(r"[A-P][0-9]{1,2}", cols[0]):
            balls[cols[0]] = cols[1]
    if len(balls) != 196:
        raise SystemExit(f"{path}: {len(balls)} balls, expected 196")
    return balls


def ball_key(ball: str):
    return (ROWS.index(ball[0]), int(ball[1:]))


def fpga_symbol(balls: dict[str, str]) -> dict:
    by = lambda pred: sorted((b for b, n in balls.items() if pred(n)), key=ball_key)  # noqa: E731
    io = lambda bank: [Pin(b, balls[b], "bidirectional") for b in by(lambda n: n.startswith("IO_") and n.endswith("_" + bank))]  # noqa: E731

    def half(pins):  # a bank on one edge: the long vendor pin names do not fit two columns in the width cap
        return [Group("io", pins, side="left")]

    def pins(*names, role="input"):
        return [Pin(b, balls[b], role) for b in by(lambda n: n in names)]

    config = Part("CONFIG", [
        Group("jtag", pins("TCK_0", "TMS_0", "TDI_0") + pins("TDO_0", role="output"), side="left"),
        Group("mode", pins("M0_0", "M1_0", "M2_0", "CFGBVS_0"), side="left"),
        Group("control", pins("PROGRAM_B_0", "CCLK_0") + [Pin(b, balls[b], "bidirectional") for b in by(lambda n: n in ("INIT_B_0", "DONE_0"))],
              side="right"),
        Group("sense", pins("DXP_0", "DXN_0", role="passive"), side="right"),
        Group("unused", [Pin(b, "NC", "unused") for b in by(lambda n: n == "NC")], side="right")])
    supply = [Pin(b, balls[b], "supply") for b in by(lambda n: n.startswith("VCC"))]
    supply.sort(key=lambda p: (["VCCINT", "VCCBRAM", "VCCAUX", "VCCO_0", "VCCO_14", "VCCO_34"].index(p.name), ball_key(p.designator)))
    grounds = [Pin(b, "GND", "ground") for b in by(lambda n: n == "GND")]
    rails = ["VCCINT", "VCCBRAM", "VCCAUX", "VCCO_0", "VCCO_14", "VCCO_34"]
    power = Part("POWER", [Group(n.lower(), [p for p in supply if p.name == n]) for n in rails]
                 + [Group("ground", grounds[:15])], kind="power")
    ground = Part("GROUND", [Group("ground", grounds[15:])], kind="power")
    return boxed(FPGA, "U", [Part("BANK34", half(io("34"))), Part("BANK14", half(io("14"))), config, power, ground],
                 description="Spartan-7 FPGA XC7S15, 196-ball FTGB BGA, 1.0 mm pitch")


def hyperram_symbol() -> dict:
    dq = [Pin(f"{r}", f"DQ{i}", "bidirectional") for i, r in enumerate(("D3", "D2", "C4", "D4", "D5", "E3", "E2", "E1"))]
    return boxed(HRAM, "U", [Part("HYPERRAM", [
        Group("vcc", [Pin("B4", "VCC", "supply")]),
        Group("vccq", [Pin("D1", "VCCQ", "supply"), Pin("E4", "VCCQ", "supply")]),
        Group("control", [Pin("A3", "CS", "input", active_low=True), Pin("A4", "RESET", "input", active_low=True),
                          Pin("B2", "CK", "input")]),
        Group("vss", [Pin("B3", "VSS", "ground")]),
        Group("vssq", [Pin("C1", "VSSQ", "ground"), Pin("E5", "VSSQ", "ground")]),
        Group("data", dq + [Pin("C3", "RWDS", "bidirectional")], side="right"),
        Group("unused", [Pin(b, "RFU", "unused") for b in ("A2", "A5", "B1", "B5", "C2", "C5")], side="right")])],
        description="HyperRAM 64 Mbit (8M x 8) HyperBus DRAM, 3.0 V, 24-ball 6 x 8 mm BGA, 1.0 mm pitch")


def osc_symbol() -> dict:
    return boxed(OSC, "Y", [Part("OSC", [
        Group("supply", [Pin("4", "VDD", "supply")]),
        Group("control", [Pin("1", "OE", "input")]),
        Group("ground", [Pin("2", "GND", "ground")]),
        Group("output", [Pin("3", "OUT", "output")], side="right")])],
        description="Clock oscillator 3.2 x 2.5 mm, CMOS output, output enable")


def header(name: str, description: str, pins: list[tuple[str, str]]) -> dict:
    """1x6 pin header at the left of a sheet, pins facing the circuit on the right (physical order 1..6)."""
    return boxed(name, "X", [Part("HEADER", [Group("pins", [Pin(str(i + 1), n, role) for i, (n, role) in enumerate(pins)])])],
                 description=description, kind="connector", edge="right", connector_class="pin-header")


def symbols(package_file: Path) -> list[dict]:
    demo = json.loads((DEMO / "EtchDemo.desired.json").read_text())
    reused = [r for r in demo["resources"] if r["name"] in ("RES", "CAP", "LED")]
    built = [to_bundle_resource(s) for s in (
        fpga_symbol(package_balls(package_file)), hyperram_symbol(), osc_symbol(),
        header("HDR_1X6_JTAG", "Pin header 1x6, 2.54 mm: JTAG (VREF, TMS, TCK, TDO, TDI, GND)",
               [("VREF", "supply"), ("TMS", "passive"), ("TCK", "passive"), ("TDO", "passive"), ("TDI", "passive"), ("GND", "ground")]),
        header("HDR_1X6_PWR", "Pin header 1x6, 2.54 mm: supply input (3V3, 1V8, 1V0, GND, GND, GND)",
               [("3V3", "supply"), ("1V8", "supply"), ("1V0", "supply"), ("GND", "ground"), ("GND", "ground"), ("GND", "ground")]))]
    links = {FPGA: BGA196, HRAM: BGA24, OSC: OSCFP, "HDR_1X6_JTAG": "HDR254P1X06V", "HDR_1X6_PWR": "HDR254P1X06V"}
    for r in built:
        pins = sorted({p["designator"] for p in r["spec"]["primitives"] if p["kind"] == "pin"}, key=lambda d: (len(d), d))
        r["spec"]["implementations"] = [{"model_name": links[r["name"]], "map_as_string": ",".join(f"({d}:{d})" for d in pins)}]
    # The header keeps its demo footprint; RES/CAP/LED use the IPC wizard footprints (LED: pad 1 = cathode).
    for r in reused:
        if r["name"] == "LED":
            r["spec"]["implementations"] = [{"model_name": "LEDC1608X80N", "map_as_string": "(1:2),(2:1)"}]
    return built + reused


# ------------------------------------------------------------------ footprints
def oscillator():
    from generate_demo_footprints import BLACK, GREY, TIN, Footprint
    fp = Footprint(OSCFP, "Clock oscillator, 3.2 x 2.5 mm ceramic SMD package, four pads (1 OE, 2 GND, 3 OUT, 4 VDD)")
    for des, x, y in (("1", -1.1, -0.8), ("2", 1.1, -0.8), ("3", 1.1, 0.8), ("4", -1.1, 0.8)):
        fp.smd(des, x, y, 1.4, 1.15)
        fp.body(x - 0.45 if x < 0 else x - 0.35, y - 0.4, x + 0.35 if x < 0 else x + 0.45, y + 0.4, 0, 0.12, TIN, outline=False)
    fp.body(-1.6, -1.25, 1.6, 1.25, 0.02, 0.75, (225, 215, 190))      # ceramic base
    fp.body(-1.5, -1.15, 1.5, 1.15, 0.75, 1.0, GREY)                  # seam-welded lid
    fp.body(-1.25, -0.95, -0.95, -0.65, 1.0, 1.01, BLACK, outline=False)  # pin-1 mark on the lid
    fp.line(-0.25, 1.65, 0.25, 1.65); fp.line(-0.25, -1.65, 0.25, -1.65)
    fp.dot(-2.15, -1.55, 0.2)
    return fp


def footprints(ipc_bundle: Path | None) -> tuple[list[dict], list[dict], dict[str, str]]:
    """Resources, assets and STEP texts (sha -> text) of the PcbLib bundle."""
    from etch_for_altium.library_state import semantic_step_hash  # noqa: F401
    import ipc_footprints
    demo = json.loads((DEMO / "EtchDemoFootprints.desired.json").read_text())
    keep = {"HDR254P1X06V"}
    resources = [r for r in demo["resources"] if r["name"] in keep]
    texts = {}
    for r in resources:
        for p in r["spec"]["primitives"]:
            if p["kind"] == "component-body" and p.get("model_sha256"):
                sha = p["model_sha256"]
                texts[sha] = (DEMO / "EtchDemoFootprints.desired.assets" / f"{sha}.step").read_text(encoding="utf-8")
    ipc_resources, ipc_texts = ipc_footprints.load({"RESC1608X55N", "CAPC1608X90N", "LEDC1608X80N", OSCFP})
    resources += ipc_resources
    texts.update(ipc_texts)
    if ipc_bundle:
        bundle = json.loads(ipc_bundle.read_text())
        for r in bundle["resources"]:
            if r["name"] in (BGA196, BGA24):
                # The footprints carry no .Designator string (the placed designator is the board's reference text).
                # The batch generator ignored the DepopulateBalls column (A1 of the 24-ball package): drop that land.
                r["spec"]["primitives"] = [p for p in r["spec"]["primitives"]
                                           if not (p["kind"] == "text" and ".designator" in str(p.get("text", "")).lower())
                                           and not (r["name"] == BGA24 and p["kind"] == "pad" and p.get("designator") == "A1")]
                resources.append(r)
                for p in r["spec"]["primitives"]:
                    if p["kind"] == "component-body" and p.get("model_sha256"):
                        src = ipc_bundle.parent / (ipc_bundle.stem + ".assets") / f"{p['model_sha256']}.step"
                        if src.exists():
                            texts[p["model_sha256"]] = src.read_text(encoding="utf-8")
    assets = [{"kind": "step", "path": f"{sha}.step", "sha256": sha} for sha in sorted(texts)]
    return resources, assets, texts


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--package-file", type=Path,
                    help="vendor package file (FPGA ball list); without it the committed symbols are kept")
    ap.add_argument("--ipc-bundle", type=Path, default=OUT / "ipc" / "bga6-bga.observed.json",
                    help="pulled PcbLib bundle of the IPC-generated BGA footprints")
    ap.add_argument("--out", type=Path, default=OUT)
    a = ap.parse_args(argv)
    a.out.mkdir(parents=True, exist_ok=True)
    if a.package_file:
        resources = symbols(a.package_file)
    else:
        resources = json.loads((a.out / "EtchBga6.desired.json").read_text())["resources"]
        for r in resources:
            if r["name"] == "LED":
                r["spec"]["implementations"] = [{"model_name": "LEDC1608X80N", "map_as_string": "(1:2),(2:1)"}]
    sch = {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "SchLib", "library_name": "EtchBga6",
           "resources": resources}
    report = lint_bundle(sch)
    if report["errors"]:
        print("\n".join(format_findings(report)), file=sys.stderr)
        return 1
    (a.out / "EtchBga6.desired.json").write_text(json.dumps(sch, indent=1, sort_keys=True), encoding="utf-8")
    resources, assets, texts = footprints(a.ipc_bundle)
    adir = a.out / "EtchBga6Footprints.desired.assets"
    adir.mkdir(exist_ok=True)
    for sha, text in texts.items():
        (adir / f"{sha}.step").write_text(text, encoding="utf-8", newline="\n")
    for stale in adir.glob("*.step"):
        if stale.stem not in texts:
            stale.unlink()
    pcb = {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "PcbLib", "library_name": "EtchBga6Footprints",
           "layer_profile": {"schema": "org.etch.library-layer-profile", "version": "1.0.0", "id": "native-layer-identities",
                             "roles": {}, "ambiguities": []}, "assets": assets, "resources": resources}
    (a.out / "EtchBga6Footprints.desired.json").write_text(json.dumps(pcb, indent=1, sort_keys=True), encoding="utf-8")
    print(len(sch["resources"]), "symbols;", len(resources), "footprints;", "warnings", report.get("warnings"))
    for line in format_findings(report)[:20]:
        print(line)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
