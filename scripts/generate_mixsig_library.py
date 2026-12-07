#!/usr/bin/env python3
"""Mixed-signal 4-layer test board (examples/test-boards/mixsig-4l): SchLib and PcbLib desired bundles.

Parts: STM32F103C8T6 (LQFP-48), ENC28J60 (SSOP-28, Ethernet MAC + 10BASE-T PHY), HR911105A RJ45 jack with
magnetics, USB-C receptacle (USB 2.0 data), TLV62569 buck (SOT-23-5), MCP6001 op amp (SOT-23-5), 3225 crystals,
2520 inductor, 0603 passives, 2.54 mm headers.

Symbols are built by ``etch_for_altium.symbol_style`` from pin roles and groups and linted before writing.
Footprints follow IPC-7351B density N with the helpers of ``generate_demo_footprints.py`` (same land equations,
silk and courtyard rules); the 0603 passives, the 0603 LED and SOT-23-5 reuse the demo footprints and their models.
New packages carry multi-solid 3D bodies built from the maker's outline dimensions.
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(ROOT / "scripts"))
import generate_demo_footprints as d  # noqa: E402
from generate_demo_footprints import (BLACK, GOLD, GREY, TIN, BEIGE, Footprint, ipc_two_terminal_or_gull,  # noqa: E402
                                      usb_c)
from etch_for_altium.symbol_lint import format_findings, lint_bundle  # noqa: E402
from etch_for_altium.symbol_style import Group, Part, Pin, boxed, glyph, to_bundle_resource  # noqa: E402

OUT = ROOT / "examples" / "test-boards" / "mixsig-4l"
FINE_N = (0.35, 0.35, 0.01)   # IPC-7351B gull-wing goals, pitch <= 0.625 mm, density N



def quad(name, desc, n_side, pitch, L, T, W, body, H, standoff=0.05):
    """Square gull-wing quad package (LQFP): pin 1 at the top of the left side, numbered counter-clockwise."""
    length, width, c = ipc_two_terminal_or_gull(L, T, W, FINE_N)
    fp = Footprint(name, desc)
    span, lead_t, lead_w = (L[0] + L[1]) / 2, (T[0] + T[1]) / 2, (W[0] + W[1]) / 2
    shoulder = standoff + (H - standoff) * 0.45
    half = (n_side - 1) / 2 * pitch
    pin = 1
    for side in ("left", "bottom", "right", "top"):
        for i in range(n_side):
            t = half - i * pitch
            if side == "left":
                x, y, sx, sy, ax = -c, t, length, width, (-1, 0)
            elif side == "bottom":
                x, y, sx, sy, ax = -t, -c, width, length, (0, -1)
            elif side == "right":
                x, y, sx, sy, ax = c, -t, length, width, (1, 0)
            else:
                x, y, sx, sy, ax = t, c, width, length, (0, 1)
            fp.smd(str(pin), x, y, sx, sy)
            # lead: foot from the toe to the heel, then up to the body edge at the shoulder height
            toe, heel, edge = span / 2, span / 2 - lead_t, body / 2
            if ax[0]:
                s = ax[0]
                lo, hi = sorted((s * toe, s * heel)); fp.body(lo, y - lead_w / 2, hi, y + lead_w / 2, 0, d.LEAD_T, TIN, outline=False)
                lo, hi = sorted((s * heel, s * (heel - d.LEAD_T))); fp.body(lo, y - lead_w / 2, hi, y + lead_w / 2, d.LEAD_T, shoulder, TIN, outline=False)
                lo, hi = sorted((s * heel, s * edge)); fp.body(lo, y - lead_w / 2, hi, y + lead_w / 2, shoulder - d.LEAD_T, shoulder, TIN, outline=False)
            else:
                s = ax[1]
                lo, hi = sorted((s * toe, s * heel)); fp.body(x - lead_w / 2, lo, x + lead_w / 2, hi, 0, d.LEAD_T, TIN, outline=False)
                lo, hi = sorted((s * heel, s * (heel - d.LEAD_T))); fp.body(x - lead_w / 2, lo, x + lead_w / 2, hi, d.LEAD_T, shoulder, TIN, outline=False)
                lo, hi = sorted((s * heel, s * edge)); fp.body(x - lead_w / 2, lo, x + lead_w / 2, hi, shoulder - d.LEAD_T, shoulder, TIN, outline=False)
            pin += 1
    b = body / 2
    fp.body(-b, -b, b, b, standoff, H, BLACK)
    fp.body(-b + 0.6, b - 1.0, -b + 1.0, b - 0.6, H, H + 0.02, GREY, outline=False)   # pin-1 dimple
    # silk: corner marks outside the body, clear of the lands; pin-1 dot left of pad 1
    inner = c - length / 2 - d.SILK_GAP - d.SILK_W / 2           # last silk centre before the land row
    k = min(b + d.SILK_W / 2, inner)
    m = half + width / 2 + d.SILK_GAP + d.SILK_W / 2           # first silk centre beyond the outer lands
    if k > m + 0.1:
        for sx_, sy_ in ((-1, 1), (1, 1), (1, -1), (-1, -1)):
            fp.line(sx_ * k, sy_ * k, sx_ * m, sy_ * k); fp.line(sx_ * k, sy_ * k, sx_ * k, sy_ * m)
    fp.dot(-c - length / 2 - d.SILK_GAP - 0.3, half + 0.6, 0.25)
    return fp


def crystal_3225():
    fp = Footprint("XTAL3225-4", "Crystal 3.2 x 2.5 mm, 4-pad ceramic SMD (pads 1/3 crystal, 2/4 case ground)")
    for des, x, y in (("1", -1.1, -0.85), ("2", 1.1, -0.85), ("3", 1.1, 0.85), ("4", -1.1, 0.85)):
        fp.smd(des, x, y, 1.4, 1.2)
    fp.body(-1.6, -1.25, 1.6, 1.25, 0, 0.25, BEIGE)
    fp.body(-1.45, -1.1, 1.45, 1.1, 0.25, 0.8, GREY, outline=False)
    for y in (-1.7, 1.7):
        fp.line(-1.0, y, 1.0, y)
    fp.dot(-2.3, -0.85, 0.25)
    return fp


def header(n):
    fp = Footprint(f"HDR254P1X{n:02d}V", f"Pin header 1x{n}, 2.54 mm pitch, vertical, through-hole")
    y0 = (n - 1) / 2 * 2.54
    for i in range(n):
        fp.tht(str(i + 1), 0, y0 - i * 2.54, (1.7, 1.7), 1.0, "rectangular" if i == 0 else "round")
        fp.body(-0.32, y0 - i * 2.54 - 0.32, 0.32, y0 - i * 2.54 + 0.32, -3.0, 8.5, GOLD, outline=False)
    fp.body(-1.27, -n * 1.27, 1.27, n * 1.27, 0, 2.5, BLACK)
    e = 1.27 + d.SILK_W / 2 + 0.05
    fp.line(-e, n * 1.27 + 0.05, e, n * 1.27 + 0.05); fp.line(-e, -n * 1.27 - 0.05, e, -n * 1.27 - 0.05)
    fp.line(-e, n * 1.27 + 0.05, -e, -n * 1.27 - 0.05); fp.line(e, n * 1.27 + 0.05, e, -n * 1.27 - 0.05)
    fp.dot(-e - 0.35, y0, 0.25)
    return fp


def rj45():
    """HanRun HR911105A, RJ45 jack with integrated 10/100 magnetics and two LEDs, through-hole, right angle.
    Pads from the maker's land pattern (component side). Origin: centre of the pin field; the mouth faces -Y.
    The front of the shell (-Y) overhangs the board edge line at y = -10.3 by 2.5 mm."""
    fp = Footprint("RJ45_HR911105A", "RJ45 jack with magnetics and LEDs, through-hole right angle (HanRun HR911105A land pattern)")
    rows = [("1", -4.45, 4.355), ("2", -3.18, 6.895), ("3", -1.91, 4.355), ("4", -0.64, 6.895), ("5", 0.63, 4.355),
            ("6", 1.9, 6.895), ("7", 3.17, 4.355), ("8", 4.44, 6.895)]
    for des, x, y in rows:
        fp.tht(des, x, y, (1.6, 1.6), 1.0, "rectangular" if des == "1" else "round")
        fp.body(x - 0.25, y - 0.25, x + 0.25, y + 0.25, -3.0, 0.5, GOLD, outline=False)
    for des, x in (("9", -6.625), ("10", -4.085), ("11", 4.085), ("12", 6.625)):
        fp.tht(des, x, -6.895, (1.8, 1.8), 1.1)
        fp.body(x - 0.25, -6.895 - 0.25, x + 0.25, -6.895 + 0.25, -3.0, 0.5, GOLD, outline=False)
    for des, x in (("SH1", -7.745), ("SH2", 7.745)):
        fp.tht(des, x, 1.055, (2.5, 2.5), 1.8)
        fp.body(x - 0.6, 1.055 - 0.6, x + 0.6, 1.055 + 0.6, -3.0, 1.0, GREY, outline=False)
    for x in (-5.715, 5.715):
        fp.npth(x, -1.995, 3.3)
        fp.step.post_z(x, -1.995, 3.1, -2.0, 0.5, BLACK)
    W, Y0, Y1, H = 8.02, -12.8, 8.5, 13.5
    fp.body(-W, Y0, W, Y1, 0, H, GREY)                                           # shield shell
    fp.body(-5.9, Y0 - 0.01, 5.9, Y0 + 0.5, 1.5, 11.0, BLACK, outline=False)     # mouth
    fp.body(-7.6, Y0 - 0.02, -5.4, Y0 + 0.3, 11.2, 12.8, (230, 200, 40), outline=False)   # yellow LED window
    fp.body(5.4, Y0 - 0.02, 7.6, Y0 + 0.3, 11.2, 12.8, (60, 200, 80), outline=False)      # green LED window
    # silk: the shell sides and rear edge on the board, clear of the shield pads
    x = W + d.SILK_W / 2 + 0.05
    fp.line(-x, -10.3, -x, 1.055 - 1.25 - 0.3); fp.line(x, -10.3, x, 1.055 - 1.25 - 0.3)
    fp.line(-x, 1.055 + 1.25 + 0.3, -x, Y1 + 0.13); fp.line(x, 1.055 + 1.25 + 0.3, x, Y1 + 0.13)
    fp.line(-x, Y1 + 0.13, x, Y1 + 0.13)
    return fp


def usb_c_data():
    """The demo USB-C land pattern with the USB 2.0 data lands joined by name: A6/B6 = 6 (D+), A7/B7 = 7 (D-)."""
    fp = usb_c()
    fp.name = "USB_C_RECEPT_TOP_16P_USB2"
    fp.description = "USB Type-C receptacle, 16-pin USB 2.0, top mount (HRO TYPE-C-31-M-12 land pattern), USB 2.0 data"
    for p in fp.prims:
        if p.get("kind") == "pad" and p["designator"] in ("A6", "B6", "A7", "B7"):
            p["designator"] = p["designator"][1]
    return fp


def footprints():
    fps = [d.passive_0603("RESC1608X55N", "Chip resistor 0603 (1608 metric), IPC-7351B nominal density, hand-drawn land",
                          0.55, "chip-resistor-0603.step"),
           d.passive_0603("CAPC1608X90N", "Ceramic capacitor 0603 (1608 metric), IPC-7351B nominal density, hand-drawn land",
                          0.90, "chip-capacitor-0603.step")]
    for fp in fps:
        fp.model_file = d.OUT / "models" / fp.model_file.name
    led = d.chip("LEDC1608X80N", "Chip LED 0603 (1608 metric), IPC-7351B density N; pad K = cathode",
                 (1.5, 1.7), (0.7, 0.9), (0.20, 0.50), 0.80, d.WHITE_DIFF, TIN, pads=("K", "A"), polarity=True, top_rgb=d.GREEN)
    led.model_file = d.OUT / "models" / "ipc-chip-led-0603.step"
    fps.append(led)
    sot, _ = d.gull("SOT95P280X145-5N", "SOT-23-5 (SOT-25), 0.95 mm pitch, IPC-7351B density N", 5, 0.95,
                    (2.6, 3.0), (0.30, 0.60), (0.30, 0.50), (1.6, 2.9), 1.45, (["1", "2", "3"], ["5", None, "4"]))
    sot.model_file = d.OUT / "models" / "ipc-sot23-5.step"
    fps.append(sot)
    ind = d.chip("INDC2520X120N", "Chip power inductor 2520 (1008), IPC-7351B density N", (2.3, 2.7), (1.8, 2.2), (0.3, 0.7),
                 1.2, BLACK, TIN)
    fps.append(ind)
    ssop, _ = d.gull("SSOP65P780X200-28N", "SSOP-28, 0.65 mm pitch, 5.3 mm body, IPC-7351B density N", 28, 0.65,
                     (7.4, 8.2), (0.55, 0.95), (0.22, 0.38), (5.3, 10.2), 2.0,
                     ([str(i) for i in range(1, 15)], [str(i) for i in range(28, 14, -1)]))
    fps.append(ssop)
    fps.append(quad("QFP50P900X900X160-48N", "LQFP-48, 7 x 7 mm body, 0.5 mm pitch, IPC-7351B density N", 12, 0.5,
                    (8.8, 9.2), (0.45, 0.75), (0.17, 0.27), 7.0, 1.6))
    fps += [crystal_3225(), header(2), header(5), rj45(), usb_c_data()]
    return fps


def P(des, name, role, **kw):
    return Pin(des, name, role, **kw)


def symbols():
    sup = lambda des, name: P(des, name, "supply")  # noqa: E731
    gnd = lambda des, name: P(des, name, "ground")  # noqa: E731
    io = lambda des, name: P(des, name, "bidirectional")  # noqa: E731
    return [
        glyph("resistor", "RES", "R", description="Chip resistor"),
        glyph("capacitor", "CAP", "C", description="Ceramic capacitor"),
        glyph("led", "LED", "LED", description="Light-emitting diode"),
        boxed("FERRITE", "FB", [Part("FB", [Group("a", [P("1", "1", "passive")], side="left"),
                                           Group("b", [P("2", "2", "passive")], side="right")])],
              description="Ferrite bead, 0603"),
        boxed("INDUCTOR", "L", [Part("L", [Group("a", [P("1", "1", "passive")], side="left"),
                                          Group("b", [P("2", "2", "passive")], side="right")])],
              description="Power inductor, 2520"),
        boxed("CRYSTAL_4PAD", "Y", [Part("XTAL", [Group("xtal", [P("1", "X1", "passive"), P("3", "X2", "passive")], side="left"),
                                                  Group("case", [P("2", "CASE", "ground", electrical="passive"),
                                                                 P("4", "CASE", "ground", electrical="passive")])])],
              description="Crystal, 3225 4-pad"),
        boxed("STM32F103C8T6", "U", [Part("MCU", [
            Group("vbat", [sup("1", "VBAT")]),
            Group("vdd", [sup("24", "VDD"), sup("36", "VDD"), sup("48", "VDD")]),
            Group("vdda", [sup("9", "VDDA")]),
            Group("vssa", [gnd("8", "VSSA")]),
            Group("ground", [gnd("23", "VSS"), gnd("35", "VSS"), gnd("47", "VSS")]),
            Group("reset", [P("7", "NRST", "input", electrical="bidirectional")]),
            Group("boot", [P("44", "BOOT0", "input", electrical="passive")]),
            Group("clock", [P("5", "PD0-OSC_IN", "input", electrical="passive"), P("6", "PD1-OSC_OUT", "output", electrical="passive")]),
            Group("pc", [io("2", "PC13"), io("3", "PC14"), io("4", "PC15")]),
            Group("pa", [io(str(n), f"PA{i}") for i, n in enumerate((10, 11, 12, 13, 14, 15, 16, 17))], side="right"),
            Group("pa_hi", [io("29", "PA8"), io("30", "PA9"), io("31", "PA10"), io("32", "PA11"), io("33", "PA12"),
                            io("34", "PA13"), io("37", "PA14"), io("38", "PA15")], side="right"),
            Group("pb", [io("18", "PB0"), io("19", "PB1"), io("20", "PB2"), io("39", "PB3"), io("40", "PB4"), io("41", "PB5"),
                         io("42", "PB6"), io("43", "PB7"), io("45", "PB8"), io("46", "PB9"), io("21", "PB10"), io("22", "PB11"),
                         io("25", "PB12"), io("26", "PB13"), io("27", "PB14"), io("28", "PB15")], side="right")])],
            description="32-bit Arm Cortex-M3 MCU, 64 KB flash, USB FS, LQFP-48"),
        boxed("ENC28J60", "U", [Part("ETH", [
            *[Group("s" + n, [sup(k, n)]) for k, n in (("28", "VDD"), ("15", "VDDTX"), ("19", "VDDRX"), ("20", "VDDPLL"), ("25", "VDDOSC"))],
            *[Group("g" + n, [gnd(k, n)]) for k, n in (("2", "VSS"), ("11", "VSSRX"), ("18", "VSSTX"), ("21", "VSSPLL"), ("22", "VSSOSC"))],
            Group("spi", [P("9", "CS", "input", active_low=True), P("8", "SCK", "input"), P("7", "SI", "input"),
                          P("6", "SO", "output"), P("4", "INT", "output", active_low=True), P("10", "RESET", "input", active_low=True)]),
            Group("osc", [P("23", "OSC1", "input", electrical="passive"), P("24", "OSC2", "output", electrical="passive")]),
            Group("tx", [P("17", "TPOUT+", "output"), P("16", "TPOUT-", "output")], side="right"),
            Group("rx", [P("13", "TPIN+", "input", electrical="passive"), P("12", "TPIN-", "input", electrical="passive")], side="right"),
            Group("misc", [P("14", "RBIAS", "passive"), P("1", "VCAP", "passive"), P("3", "CLKOUT", "output")], side="right"),
            Group("led", [P("27", "LEDA", "output"), P("26", "LEDB", "output")], side="right"),
            Group("nc", [P("5", "NC", "unused")], side="right")])],
            description="Stand-alone 10BASE-T Ethernet controller with SPI (MAC + PHY), SSOP-28"),
        boxed("TLV62569", "U", [Part("BUCK", [
            Group("input", [sup("4", "VIN")]),
            Group("control", [P("1", "EN", "input")]),
            Group("ground", [gnd("2", "GND")]),
            Group("output", [P("3", "SW", "output", electrical="power"), P("5", "FB", "input", electrical="passive")], side="right")])],
            description="2 A synchronous step-down converter, SOT-23-5 (TLV62569DBV pinout)"),
        boxed("MCP6001", "U", [Part("AMP", [
            Group("supply", [sup("5", "VDD")]),
            Group("inputs", [P("3", "VIN+", "input", electrical="passive"), P("4", "VIN-", "input")]),
            Group("ground", [gnd("2", "VSS")]),
            Group("output", [P("1", "VOUT", "output")], side="right")])],
            description="1 MHz rail-to-rail op amp, SOT-23-5 (MCP6001 pinout)"),
        boxed("USB_C_USB2", "X", [Part("USB-C", [
            Group("vbus", [P("1", "VBUS", "supply")]),
            Group("data", [P("6", "D+", "bidirectional"), P("7", "D-", "bidirectional")]),
            Group("cc", [P("2", "CC1", "passive"), P("3", "CC2", "passive")]),
            Group("ground", [P("4", "GND", "ground")]),
            Group("shield", [P("5", "SHIELD", "ground", electrical="passive")])])],
            description="USB Type-C receptacle, USB 2.0 (VBUS, D+, D-, CC1, CC2, GND, shield)", kind="connector", edge="right",
            connector_class="usb"),
        boxed("RJ45_MAG_LED", "X", [Part("RJ45", [
            Group("tx", [P("1", "TD+", "passive"), P("2", "TD-", "passive"), P("4", "TCT", "passive")]),
            Group("rx", [P("3", "RD+", "passive"), P("6", "RD-", "passive"), P("5", "RCT", "passive")]),
            Group("led", [P("10", "LEDY_A", "passive"), P("9", "LEDY_K", "passive"), P("11", "LEDG_A", "passive"),
                          P("12", "LEDG_K", "passive")]),
            Group("nc", [P("7", "NC", "unused")]),
            Group("ground", [P("8", "SHIELD", "ground", electrical="passive"), P("SH1", "SHIELD", "ground", electrical="passive"),
                             P("SH2", "SHIELD", "ground", electrical="passive")])])],
            description="RJ45 jack with 10/100 magnetics and two LEDs (HR911105A pinout)", kind="connector", edge="left",
            connector_class="rj45"),
        boxed("HDR_1X2", "X", [Part("HEADER", [Group("pins", [P("1", "AIN", "passive"), P("2", "GND", "ground")])])],
              description="Pin header 1x2, 2.54 mm: analog input", kind="connector", edge="right", connector_class="pin-header"),
        boxed("HDR_1X5_SWD", "X", [Part("HEADER", [Group("pins", [P("1", "VTREF", "supply"), P("2", "SWDIO", "passive"),
                                                               P("3", "SWCLK", "passive"), P("4", "NRST", "passive"),
                                                               P("5", "GND", "ground")])])],
              description="Pin header 1x5, 2.54 mm: SWD debug", kind="connector", edge="left", connector_class="pin-header"),
    ]


LINKS = {
    "RES": ("RESC1608X55N", "(1:1),(2:2)"), "CAP": ("CAPC1608X90N", "(1:1),(2:2)"), "LED": ("LEDC1608X80N", "(1:A),(2:K)"),
    "FERRITE": ("RESC1608X55N", "(1:1),(2:2)"), "INDUCTOR": ("INDC2520X120N", "(1:1),(2:2)"),
    "CRYSTAL_4PAD": ("XTAL3225-4", "(1:1),(2:2),(3:3),(4:4)"),
    "STM32F103C8T6": ("QFP50P900X900X160-48N", ",".join(f"({i}:{i})" for i in range(1, 49))),
    "ENC28J60": ("SSOP65P780X200-28N", ",".join(f"({i}:{i})" for i in range(1, 29))),
    "TLV62569": ("SOT95P280X145-5N", "(1:1),(2:2),(3:3),(4:4),(5:5)"),
    "MCP6001": ("SOT95P280X145-5N", "(1:1),(2:2),(3:3),(4:4),(5:5)"),
    "USB_C_USB2": ("USB_C_RECEPT_TOP_16P_USB2", "(1:1),(2:2),(3:3),(4:4),(5:5),(6:6),(7:7)"),
    "RJ45_MAG_LED": ("RJ45_HR911105A", ",".join(f"({i}:{i})" for i in list(range(1, 13)) + ["SH1", "SH2"])),
    "HDR_1X2": ("HDR254P1X02V", "(1:1),(2:2)"), "HDR_1X5_SWD": ("HDR254P1X05V", "(1:1),(2:2),(3:3),(4:4),(5:5)"),
}


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)
    resources = [to_bundle_resource(item) for item in symbols()]
    for resource in resources:
        footprint, pin_map = LINKS[resource["name"]]
        resource["spec"]["implementations"] = [{"model_name": footprint, "map_as_string": pin_map}]
    bundle = {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "SchLib", "library_name": "MixSig",
              "resources": resources}
    report = lint_bundle(bundle)
    if report["errors"]:
        print("\n".join(format_findings(report)), file=sys.stderr)
        return 1
    (OUT / "MixSig.desired.json").write_text(json.dumps(bundle, indent=1, sort_keys=True), encoding="utf-8")
    fres, assets = [], []
    asset_dir = OUT / "MixSigFootprints.desired.assets"
    asset_dir.mkdir(exist_ok=True)
    for fp in footprints():
        resource, text = fp.finish(courtyard=not fp.own_courtyard)
        sha = resource["spec"]["primitives"][-1]["model_sha256"]
        (asset_dir / f"{sha}.step").write_text(text, encoding="utf-8", newline="\n")
        if sha not in {a["sha256"] for a in assets}:
            assets.append({"kind": "step", "path": f"{sha}.step", "sha256": sha})
        fres.append(resource)
    for stale in asset_dir.glob("*.step"):
        if stale.name not in {a["path"] for a in assets}:
            stale.unlink()
    fbundle = {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "PcbLib", "library_name": "MixSigFootprints",
               "layer_profile": {"schema": "org.etch.library-layer-profile", "version": "1.0.0", "id": "native-layer-identities",
                                 "roles": {}, "ambiguities": []}, "assets": sorted(assets, key=lambda a: a["path"]), "resources": fres}
    (OUT / "MixSigFootprints.desired.json").write_text(json.dumps(fbundle, indent=1, sort_keys=True), encoding="utf-8")
    print(len(resources), "symbols,", len(fres), "footprints; lint warnings:", report.get("warnings"))
    for line in format_findings(report)[:20]:
        print(line)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
