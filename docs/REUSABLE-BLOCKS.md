# Reusable schematic blocks and PCB rooms

The platform treats a reusable circuit as two related, independently versioned
contracts:

- a schematic block defines electrical hierarchy, stable logical component IDs,
  ports, local/global nets and parameters;
- a PCB room template defines placement and only the explicitly captured layout
  primitives for those logical components.

The schematic remains the electrical source of truth. A room template cannot
invent connectivity, silently reuse a local net, or select a target component
only by its current designator.

## Lifecycle

1. Inspect the source SchDoc/PcbDoc through Altium.
2. Capture a reviewed block and room template from normalized IR.
3. Validate both versioned contracts.
4. Materialize repeated-channel or explicit schematic instances.
5. Plan room replication against the freshly inspected target PCB state.
6. Review conflicts and the hash-bound operation plan.
7. Apply through the plugin, save, close, reopen and verify.
8. Compile, run connectivity/DRC gates and render the affected native layers.

Offline actions are:

- `schematic.block.validate`, `schematic.block.capture`,
  `schematic.block.materialize`, `schematic.block.plan_update`;
- `pcb.room.validate_template`, `pcb.room.capture_template`,
  `pcb.room.plan_replication`, `pcb.room.materialize_ir`,
  `pcb.room.verify_replication`.

Actions marked `offline` never bootstrap Altium or the legacy worker. They can
therefore validate, capture and plan on the host or in an isolated build runner;
the deployed Altium validation fixture completes in well under one second.

Native Altium actions are:

- `schematic.block.inspect`, `schematic.block.plan` (read-only diff: create/update/unchanged/conflict) and
  `schematic.block.apply` (an all-equal apply returns `unchanged` and saves nothing);
- `schematic.block.from_sheet` (sheet symbol from a child sheet's ports) and
  `schematic.block.sheet_from_symbol.plan/apply` (child sheet with one port per entry, added to the project;
  an existing child with the same ports is `unchanged`, different ports are a `conflict`, never overwritten);
- `pcb.room.inspect`, `pcb.room.apply` and `pcb.room.verify`.

All native actions also work inside `bulk.execute`. Large inspection results in
a bulk request require an `artifact_path`, so the batch response remains bounded.

## Identity and ownership

`block_id`, `instance_id`, logical component IDs and logical geometry IDs are
stable. Annotation-derived designators are read-back evidence, not the primary
identity. Each native target instance uses the component class Altium's ECO
made for its child sheet (exactly the instance's parts); an ECO room of that
class is moved onto the placed parts. An instance without such a class gets a
`BLK_<instance_id>` component class. Managed PCB geometry gets a deterministic reserved `UnionIndex` derived
from its full IR address. The planner detects ownership-index collisions before
Altium is mutated.

Ownership modes are:

- `managed`: update to the template;
- `overridden`: preserve and require review when the template changes;
- `detached`: observe only and never update.

Locked components and manual/observed geometry are preserved by default. Native
apply exposes `allow_locked_components` only as an explicit takeover switch; it
defaults to false and is recorded in the request. Existing managed geometry may
only be replaced with `allow_replace_owned=true`.

## Hierarchy and block updates

`repeated-channel` and `explicit-instance` materialize ordinary hierarchical
sheet symbols. `reusable-sheet` creates Altium's native `eReuseSheetSymbol`.
Parameters and sheet entries are children of the native symbol. Apply is
hash-bound, backup-first and verifies symbol kind, name, file, geometry,
parameters and every entry after save/close/reopen.

Block update planning preserves placement, rotation and port bindings. Managed
instances update automatically, detached instances remain untouched, and
overridden instances produce a review conflict.

## Placement and net transforms

Room replication supports 0/90/180/270-degree rotation, top/bottom mirroring,
and paired layer changes for copper, overlay, paste, solder and assembly layers.
Component rotations, sides, designator/comment visibility, positions, rotations,
layers, mirroring, heights and stroke widths are transformed with the geometry.

Every routed primitive refers to a logical net whose scope is one of:

- `local`: the target must provide a per-instance mapping;
- `port`: the target must bind the block port to a board net;
- `global`: the template supplies the explicit native net name;
- `forbidden`: replication is blocked.

Missing nets, missing components, locked targets, manual geometry and stale PCB
hashes are conflicts. Native apply refuses an unknown Altium net or layer.

### Multi-channel replication (copy room formats)

`pcb.layout.replicate.plan` plans the copy of one source room onto the other
channel rooms of a board: part poses (translation only), the room shape and,
with `copper: true`, the source room's tracks, arcs and vias remapped to each
target's nets. It reads only; the plan is applied with `pcb.room.apply`.
Channel parts are matched by the last segment of their source unique id.
Copper already on a target's mapped nets that a replication did not create
blocks the plan (`target-room-has-copper`); remove it first or plan without
copper. Placement operations keep each target part's own
`source_hierarchical_path`.

## Native coverage and safety

Altium native create/update/read-back is released for component placement,
designator/comment overlay placement, component classes, tracks, arcs, vias,
fills and text. The versioned IR can
capture and transform regions, polygons, keepouts, dimensions and test points.
All are natively published with save/reopen typed readback. Unsupported rule
regions remain fail-closed and are never approximated by another primitive.

Route-aware templates may additionally declare differential-pair, xSignal and
tuning-group contracts over managed geometry addresses. Altium apply treats these
as non-mutating verification operations: after save/close/reopen, every member
must resolve to exactly one native managed primitive. This preserves and checks
the intended routed members without pretending that the currently available ABI
can create Altium's native differential-pair or xSignal definitions. Those
native routing objects remain a separate capability gate.

Altium quantizes nanometre inputs to its internal coordinate grid. Verification
therefore allows at most 10 nm for coordinate and size round trips while keeping
net, layer, side, kind, text and membership checks exact.

On any mutation or read-back failure the original document is restored from a
private backup and its SHA-256 is verified. The runtime canary covers native
reusable and hierarchical sheet symbols, ten PCB geometry families, route
contract membership, component class membership, ordered bulk execution and a deliberate locked-component
rollback.

## Contracts

- `schemas/schematic-block.schema.json`
- `schemas/pcb-room-template.schema.json`

Canonical examples live under `fixtures/reusable-blocks/`.
