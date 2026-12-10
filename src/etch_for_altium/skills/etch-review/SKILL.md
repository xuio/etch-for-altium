---
name: etch-review
description: Review an Altium design read-only with etch - compile/ERC/DRC findings, nets, parts, power and ground islands, copper, schematic-to-PCB differences and changes between git revisions, with Altium renders as evidence. Use for design reviews, EMC or bring-up debugging, and "what changed" questions.
---

# etch review

Read-only. Never apply, ECO or save during a review unless the user asks for a fix.

## Order of work

1. **Health and freshness:** `etch doctor`, `etch status` (re-pull anything `stale`).
2. **Compile:** `etch check P.PrjPcb --drc` - list errors and violations first; they frame everything else.
3. **Export once, then read offline:**
   `etch export P.PrjPcb --out design.json` (or `etch snapshot P.PrjPcb` and `ETCH_SNAPSHOT=<handle>` for
   several agents), then `etch view parts|netlist|placement|stackup design.json`,
   `etch view part U1 design.json`, `etch view net NAME design.json`, `etch view near U1 design.json --within 5mm`.
4. **Structure:** `etch islands design.json` (galvanic islands and the parts bridging them),
   `etch trace` (parts and nets within N hops of a net or part), `etch pcb geometry` once, then
   `etch pcb clearance` / `etch pcb distance` / `etch pcb gaps` / `etch pcb copper-at` for copper questions.
5. **Schematic vs PCB:** `etch eco P.PrjPcb` lists differences without applying.
6. **What changed:** `etch diff P.PrjPcb --from <rev> --to <rev>` - semantic diff of parts, nets, rules.
7. **Evidence pictures:** `etch render B.PcbDoc --part U1,C5 --net NET` or `--region x1,y1,x2,y2`; render
   only what supports a finding.
8. **Point the user at it:** `etch show B.PcbDoc --designator C1` frames the object in Altium.

## Findings

Each finding: severity, what, where (designators, nets, sheet, coordinates in mm), evidence (command and
the numbers or the render path), and a suggested fix. Separate facts measured by Altium from your
judgement. Say what you did not check.

## Habits

- Prefer JSON views over renders; read summaries, not whole exports.
- Use `etch actions <substring> --read-only` and `etch describe <action>` to find a read-only action
  before calling `etch call`.
- Prefer the CLI when you have a shell. Over MCP use `etch_check`, `etch_find`, `etch_render`, and
  `etch_search` (`read_only: true`) -> `etch_describe` -> `etch_exec_read` for export, view, islands, trace,
  spatial queries and diff; never `etch_exec` during a review.
- PcbDoc `--region` is in mm from the board origin, the frame of `etch view` and `etch export` placement
  (their output says "coordinates: board origin"). `etch find` reports absolute `bounds_mm`: reuse those
  with `--region ... --region-absolute`.
