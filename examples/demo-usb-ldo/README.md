# Demo library: USB-C 3.3 V supply and I2C sensor parts

`EtchDemo.desired.json` is a small public SchLib bundle for a demo design: a USB-C powered 3.3 V LDO with a
power LED and an output header, plus an I2C temperature sensor sheet. It holds RES, CAP, LED, TP,
LDO_3V3_SOT23-5 (AP2112K-3.3 pinout), USB_C_POWER, HDR_1X2, HDR_1X6 and TEMP_SENSOR_I2C (LM75 pinout).

The symbols follow Altium's own conventions: 100 mil grid, pin hot ends on the grid, boxed bodies with the
default light-yellow fill (`#FFFFB0`) and dark-red outline (`#800000`, smallest width), passive glyphs in blue
(`#0000FF`, small width), black pins, 200 mil pins on boxed parts, supply on top and ground at the bottom, and
no pin numbers on two-pin passives.

Build and check it in Altium:

```sh
python3 scripts/generate_demo_library.py            # rewrites EtchDemo.desired.json
etch new EtchDemo.SchLib
etch apply EtchDemo.SchLib examples/demo-usb-ldo/EtchDemo.desired.json
etch render EtchDemo.SchLib --only RES --only LDO_3V3_SOT23-5   # any symbol names
```

The schematic sheets and the board that use this library are not here yet.

## Schematic book

`EtchDemo.book.json` is a two-sheet book (Power.SchDoc with the USB-C input, LDO, LED and headers; Sensor.SchDoc with
the I2C temperature sensor) that uses the symbols above. Regenerate it with
`python3 scripts/generate_demo_book.py examples/demo-usb-ldo/EtchDemo.book.json <schlib content hash>` and draw it with
`etch sheets apply EtchDemo.book.json --project <new empty project dir>\EtchDemoUsbLdo.PrjPcb --target Power.SchDoc
--library <EtchDemo.SchLib> --library-hashes <hashes.json> --template <a scaffolded Power.SchDoc> --json`.
Status: the netlist matches and both sheets pass `etch lint` (A4, filled title blocks, left-to-right flow, supply
ports up, ground ports down, decouplers at their pins). Wire ends at pins are computed from this library, so the
book follows the symbol geometry. The board is not drawn yet (no footprints).
