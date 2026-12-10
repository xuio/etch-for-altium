#!/usr/bin/env python3
"""SchLib bundle for the four-channel audio test board (EtchAudio.desired.json).

The passives, the LED and the 3.3 V header come unchanged from the demo library; the board adds a single op amp
(SOT-23-5, TLV9061 pinout) and two 2-pin signal connectors (input on the left of a sheet, output on the right).
Every symbol links a footprint of the demo footprint library (EtchDemoFootprints), so the board reuses that PcbLib.

Usage: python3 examples/test-boards/audio4/generate_library.py
"""
import json
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(ROOT / "scripts"))

from etch_for_altium.symbol_lint import format_findings, lint_bundle  # noqa: E402
from etch_for_altium.symbol_style import Group, Part, Pin, boxed, to_bundle_resource  # noqa: E402
from generate_demo_footprints import LINKS as DEMO_LINKS  # noqa: E402
import generate_demo_library  # noqa: E402

REUSED = ("RES", "CAP", "LED", "HDR_1X2")
LINKS = {**{name: DEMO_LINKS[name] for name in REUSED},
         "OPAMP_SOT23-5": ("SOT95P280X145-5N", "(1:1),(2:2),(3:3),(4:4),(5:5)"),
         "AUDIO_IN": ("HDR254P1X02V", "(1:1),(2:2)"),
         "AUDIO_OUT": ("HDR254P1X02V", "(1:1),(2:2)")}


def symbols():
    reused = [s for s in generate_demo_library.symbols() if s["name"] in REUSED]
    return reused + [
        boxed("OPAMP_SOT23-5", "U", [Part("OPAMP", [
            Group("supply", [Pin("5", "V+", "supply")]),
            Group("input", [Pin("3", "IN+", "input"), Pin("4", "IN-", "input")]),
            Group("ground", [Pin("2", "V-", "ground", electrical="power")]),
            Group("output", [Pin("1", "OUT", "output")])])],
            description="Single rail-to-rail op amp, SOT-23-5 (TLV9061 pinout)"),
        # Signal input at the left of a sheet: pins face the circuit on the right.
        boxed("AUDIO_IN", "X", [Part("INPUT", [
            Group("signal", [Pin("1", "SIG", "passive")]),
            Group("ground", [Pin("2", "GND", "ground", electrical="passive")])])],
            description="Line input, 2-pin header 2.54 mm (signal, ground)", kind="connector", edge="right",
            connector_class="pin-header"),
        # Signal output at the right of a sheet: pins face the circuit on the left.
        boxed("AUDIO_OUT", "X", [Part("OUTPUT", [
            Group("signal", [Pin("1", "SIG", "passive")]),
            Group("ground", [Pin("2", "GND", "ground", electrical="passive")])])],
            description="Line output, 2-pin header 2.54 mm (signal, ground)", kind="connector", edge="left",
            connector_class="pin-header"),
    ]


def bundle() -> dict:
    resources = [to_bundle_resource(item) for item in symbols()]
    for resource in resources:
        footprint, pin_map = LINKS[resource["name"]]
        resource["spec"]["implementations"] = [{"model_name": footprint, "map_as_string": pin_map}]
    return {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "SchLib",
            "library_name": "EtchAudio", "resources": resources}


def main() -> int:
    result = bundle()
    report = lint_bundle(result)
    if report["errors"]:
        print("\n".join(format_findings(report)), file=sys.stderr)
        return 1
    (HERE / "EtchAudio.desired.json").write_text(json.dumps(result, indent=1, sort_keys=True) + "\n", encoding="utf-8")
    print(len(result["resources"]), "symbols")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
