# Six-layer BGA test board

A test board built only through etch actions: a 196-ball FPGA and a 24-ball HyperBus DRAM on six layers.

## Blocks

| Block | Parts | Notes |
|---|---|---|
| FPGA | U1 XC7S15-1FTGB196C (196-ball BGA, 1.0 mm pitch, 15 x 15 mm) | four-part symbol + a ground part; bank 34 drives the memory, bank 14 takes the clock |
| Memory | U2 IS66WVH8M8DBLL-100B1LI (HyperRAM 64 Mbit, 3.0 V, 24-ball BGA, 1.0 mm pitch) | HyperBus: CK, CS#, RESET#, RWDS, DQ0-7; 10k pull-ups on CS# and RESET# |
| Clock | Y1 50 MHz 3.3 V oscillator, 3.2 x 2.5 mm | into an SRCC pin of bank 14 |
| Configuration | X2 JTAG header, R1-R6 | M[2:0] = 101 (JTAG only), CFGBVS high, PROGRAM_B / INIT_B / DONE pull-ups |
| Supplies | X1 supply header (3V3, 1V8, 1V0, GND x3), C1-C17, LED1 + R9 | +1V0 core, +1V8 auxiliary, +3V3 I/O banks and memory |

## Stackup and rules

1.6 mm, six layers: L1 Top (signals, components) / L2 GND plane / L3 Mid-Layer 1 (signals) / L4 power plane (+3V3,
+1V0 split under the FPGA core) / L5 GND plane / L6 Bottom. Rules: 0.1 mm clearance and width (BGA escape), 0.2 mm
minimum on the rails, holes 0.2-1.2 mm, 0.1 mm via annular ring, 0.25 mm hole-to-hole, matched lengths on the
HyperBus data group (CK, RWDS, DQ0-7), component clearance in the batch DRC.

## Files

| File | Written by |
|---|---|
| `EtchBga6.desired.json` | `scripts/generate_bga6_library.py` (symbols; the FPGA ball list comes from the vendor's package file, passed with `--package-file`) |
| `EtchBga6Footprints.desired.json` + `.assets/` | same script: the two BGAs from Altium's IPC footprint generator (`ipc/bga6-bga.csv`, `etch ipc`, `etch pull`), the 0603 parts and the 1x6 header from the demo library, the oscillator drawn with a multi-solid body |
| `scripts/generate_bga6_book.py` | the schematic: one A1 sheet in three regions (memory and clock, configuration, supplies), with an offline net check |
| `scripts/bga6_board.py` | placement, stackup, rules and planes |
| `scripts/build_bga6_board.py` | the whole build on the Altium host, step by step (`--from` / `--to`) |

## Status

Built on Altium 26.12 through etch: both libraries converge, the sheet applies with the compiled netlist matching
the book and no compile diagnostics, the PcbDoc has the six-layer stack, the placement, the rules, the three
internal planes and auto-placed designators. Not done yet: BGA fanout and routing (etch has no fanout or routing
action), the +1V0 split plane (it does not survive Altium's save/reopen before +1V0 vias exist), length tuning,
fabrication outputs. The batch DRC therefore reports the unrouted connections.
