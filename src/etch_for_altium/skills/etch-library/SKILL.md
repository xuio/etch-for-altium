---
name: etch-library
description: Create or fix Altium library parts with etch - from a datasheet to an IPC footprint (etch ipc), a schematic symbol (etch pull/apply), checked renders and a 3D model. Use when the user asks for a new footprint, symbol or component, or to fix one in a .PcbLib/.SchLib.
---

# etch library

Goal: a footprint and symbol that match the datasheet, built by Altium's own generators and checked on
Altium's renders. Work on a working copy (for example `libs/work/`); never on published libraries.

## Steps

1. **Datasheet.** Extract package dimensions (body L/W/H min-max, lead/terminal sizes, pitch, pin count,
   pin 1 location) and note the page. Ask the user if a value is ambiguous; do not guess tolerances.
2. **IPC batch file.** Write Altium's IPC wizard batch format: row 1 family and column groups, row 2
   column names, one row per footprint. The etch source repository has one example per family under
   `fixtures/ipc/family-canaries/` (not part of a pip install); otherwise export a batch template from
   Altium's IPC Compliant Footprint Wizard.
3. **Generate.** `etch ipc parts.csv [--per-footprint] [--no-3d]` -> `./etch-ipc/<stem>/*.PcbLib`.
4. **Check.** `etch render L.PcbLib --only NAME --strict` and `etch model inspect L.PcbLib NAME`.
   Compare pad count, pitch, pad size, pin 1 and courtyard with the datasheet; state each comparison
   with numbers. Fix by editing the CSV and regenerating, not by hand-moving pads.
5. **Symbol.** `etch pull L.SchLib` -> `L.observed.json`. Copy a similar symbol, rename it, set pins
   (number, name, electrical type), body and parameters, save as `desired.json`, then
   `etch apply L.SchLib desired.json --dry-run`; show the diff; apply; `etch render L.SchLib --only NAME`.
   The bundle is short: defaults are left out, lengths carry units (`"0.8mm"` in footprints, `"200mil"` in
   symbols), layers use Altium's names (`"Top Layer"`), a pad has one `shape`
   when its layers match. Change one field per idea; docs/LIBRARY-IR.md lists every field.
6. **3D model.** Prefer the manufacturer STEP: add it to the bundle's assets and apply (models `etch pull`
   downloaded are found by themselves; `--assets DIR` for another folder); then align it with the
   etch-model-alignment skill.
7. **Report** what was created, the checks with numbers, and anything unverified.

## Rules

- Every number you put into a CSV or symbol must trace to the datasheet; cite page/table.
- Pin numbers and names must match the footprint pads exactly (pin-to-pad is an electrical risk row in
  `--dry-run`; read it).
- Show renders and the dry-run diff to the user before the final apply.
- Use `--require-risk-approval` when the user wants to approve electrical changes explicitly.
- Prefer the CLI when you have a shell. Over MCP: `etch_pull`, `etch_apply` (`dry_run` first) and
  `etch_render` are direct tools; `ipc` and `model inspect` run through `etch_exec` / `etch_exec_read`.
