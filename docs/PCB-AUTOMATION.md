# PCB automation roadmap and safety contract

The PCB subsystem uses the same desired-state pattern as libraries and
schematics: inspect, plan, apply through a promoted native family, reopen,
read back, compile/DRC and publish only after every gate passes.

## Public workflow families

- `pcb.validate_ir` validates the complete versioned PcbDoc resource graph.
- `pcb.inspect_document` exports promoted native families and reports every
  unavailable family explicitly; `pcb.advanced.inspect` is the production
  broad typed reader for pads, vias, FromTos, nets and components.
- `project.compile_diagnostics` emits JSON and Markdown diagnostics without
  hiding a failed policy. `project.compile` remains fail-fast for releases.
- `pcb.eco.plan`, `pcb.eco.preview`/`pcb.eco.describe` and
  `pcb.eco_from_schematic` use Altium's native comparator and ECO manager with
  reviewed selections, rollback and save/reopen/compile readback. The older
  host-only `pcb.plan_eco` remains a non-authoritative planning helper.
- `pcb.plan_placement` creates deterministic sheet/functional rooms and
  outside-board staging positions while preserving existing placement.
- `pcb.plan_overlay` controls designator/comment and assembly-layer policy.
- `pcb.inspect_geometry` normalizes ASCII DXF lines, lightweight polylines and
  arcs with explicit units, origin, rotation, mirroring and layer purpose.
- `pcb.validate_stackup` checks materials, total thickness, impedance profiles,
  drill pairs and via structures before native mutation.
- `pcb.plan_construction` covers classes, rooms, rules, rule regions, polygons,
  planes, differential pairs, xSignals, via structures, fanout and routing
  policy as reviewable operations.
- `pcb.xsignals.plan/apply` list, create (from pins or between two components),
  rename and delete native xSignals and set xSignal class members, on classic and
  Constraint Manager boards alike.
- `pcb.validate_document`, `pcb.plan_drc_renders`,
  `pcb.validate_mechanical` and `pcb.validate_fabrication` provide deterministic
  prechecks. Native DRC, PcbDoc editor pixels, Altium 3D collision results and
  fresh OutJob outputs remain the acceptance authority.
- `render.pcbdoc` captures the actual PcbDoc editor. Altium acceptance covers 2D
  plus batch Top/Bottom copper and overlay single-layer captures. Each layer
  records the native current-layer/visibility postcondition and restores all
  supported visibility flags even when capture fails. Orthographic 3D remains
  fail-closed: Altium did not expose the projection item in this PcbDoc workspace,
  and no unverified perspective capture is accepted as orthographic evidence.

## Native inspection boundary

The validated runtime safely supports the promoted typed stackup, rule, net, class and
advanced board primitive reader. Earlier isolated filtered pad/via experiments
that stalled are retained only as historical evidence and are not used by the
public action. Every broad-reader canary remains bounded by worker activity,
timeout diagnostics and a disposable document; unavailable data is never
reported as an empty collection.

## Geometry import gate

DXF input never directly becomes a board outline. The pipeline normalizes and
hashes the source, validates closed non-self-intersecting contours, stages an
Altium-native import, classifies native primitives, sets the board shape,
saves, closes, reopens, reads it back and renders relevant PcbDoc layers.
Source units and transforms are mandatory and recorded in the receipt.

## Preservation defaults

Existing component position, side, rotation, lock state, routed copper,
polygon vertices/priorities and manually placed designator/comment coordinates
are preserved unless a reviewed plan explicitly owns those properties.
Deletion is allowlisted and defaults to `prevent_destroy`.
## Reusable room replication

`pcb.room.plan_replication` maps logical block components to native components,
transforms placement and owned geometry, and fails on stale state, missing or
forbidden nets, locks, or manual ownership conflicts. `pcb.room.apply` publishes
the reviewed plan through typed Altium APIs, uses the ECO's sheet component class
per instance (moving its ECO room onto the parts) or else creates a `BLK_<instance>` class, tags managed geometry with deterministic native ownership indices and
performs a save/close/reopen verification. Details and the native support matrix
are in `REUSABLE-BLOCKS.md`.
