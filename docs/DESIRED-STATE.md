# Desired-state reconciliation 1.0

The reconciliation layer treats an Altium library or schematic as a graph of
stable, typed resources. It is deliberately similar to Terraform: inspect the
native source, adopt an initial state, plan a three-way change, apply only
promoted operations, then inspect and validate again.

```text
desired JSON ─┐
prior state ──┼─> three-way planner ─> immutable plan ─> typed native adapter
native read ──┘                                              │
                  <── read-back + compile/render gates <─────┘
```

## Identity, ownership and lifecycle

Every resource has a stable `address`, a resource `type` and complete
`properties`. Addresses, rather than array position or mutable display text,
bind an object across revisions. `depends_on` expresses ordering.

Ownership modes are:

- `managed`: desired state owns the declared properties;
- `imported`: record an existing native object without changing it; and
- `observe`: retain and report the object while allowing manual editing.

Native resources absent from both desired and prior state are preserved.
Deletion defaults to `prevent_destroy: true`. `ignore_changes` can delegate
specific dotted property paths—such as manually routed wire vertices—to the
Altium editor. The planner never infers ownership from proximity or names.

### Project state file

For the layer stack and rooms, `design.pcb` keeps ownership in
`<project dir>/.etch/state.json` (the directory of the nearest `.PrjPcb` at
or up to three levels above the PcbDoc, else the PcbDoc's directory) instead
of an `etch:` UniqueID on the native object. One row per managed address holds
the native id, the readable name and the last-applied spec. The file travels
with the project; `state_path` on `design.pcb.plan`/`design.pcb.apply`
overrides the location.

- An adopt of a state-backed kind writes a state row only: apply returns
  `status: "state-only"` and never opens the PcbDoc.
- A create or update writes the rows after the save/reopen/re-export from the
  read-back native ids, then proves the empty second plan against the new
  state. A rollback puts the previous state bytes back.
- A board that still carries `etch:` markers for these kinds and has no state
  rows plans with the markers imported in memory (`state.imported_in_memory`,
  `state.import_required: true`); apply refuses with 409
  `STATE_IMPORT_REQUIRED` until plan and apply run with `import_state: true`.
- Board design rules: `etch board apply` records each rule it creates as a
  `board-rule` row (name, kind, PcbDoc, scope fingerprint; a record only, not a
  `design.pcb` resource). A rule missing from the board-setup file is removed
  only when such a row owns it or the file names it under `remove_rules`;
  native and user-made rules stay (`BOARD_RULE_KEPT_NATIVE`). A state with no
  rows for the board removes nothing by omission and warns once. Rule names
  compare case-insensitively; a recorded rule changed by hand (kind or scope)
  is kept (`BOARD_RULE_DRIFT`); a failed state write is an error
  (`BOARD_RULE_STATE_NOT_RECORDED`). State files with these rows are version
  `1.1.0` (1.0.0 still read): update the etch CLI and host plugin together.
- Polygons (pours) are state-backed too (POUR-WRITE1C): a row per owned pour
  (address, name, last-applied hash as its fingerprint; never a designator or
  an in-file marker). A delete of an owned pour drops its row. `etch board place
  --pours` removes a pour that left the source only when the state owns it;
  an unowned (hand-drawn) pour is never touched. Pours made before the state
  file are adopted by source match (POUR-WRITE1D, H220): every pour the source
  names becomes owned on the next apply (an unchanged one is a state-only
  `adopt`). Ownership never reads the old `etch:` unique ids; they stay in the
  file untouched, and the writer no longer stamps them on new pours. The CLI
  host reads `<project dir>/.etch/state.json` on the host (downloaded by hash in
  remote mode) to know which pours it owns.
  A pulled pour binds its state row through one step (`bind_polygons`,
  POUR-WRITE1G/1H): by fingerprint (net + layer + outline; equal ones pair up
  in pour order) first, then by address, and no pour is bound twice. Plan,
  ownership, removal and the post-apply row update all use that binding, so a
  rerun after an apply plans nothing, dropping one pour from the source
  removes only that pour and its row, a pour renamed on the board stays owned,
  and an outline change refreshes the row's fingerprint in place. A pour
  renamed in the source is a new address: create + remove, unless the Board
  declares a `moved` block (POUR-MOVED1, Terraform style):
  `def moved(self): return [Moved("GND_TA", "GND_TOP")]` writes
  `"moved": [{"from", "to"}]` into `<board>.pours.json`, and
  `etch board place --pours` re-addresses the state row from `from` to `to`
  (same fingerprint; reported as `pours.move`, "N pour moved (state only)")
  so the pour binds to its row instead of create + remove.
  The move is shown in the plan and written only by apply (POUR-MOVED2,
  Terraform parity): `--dry-run` lists "N pour moved (state only)" beside
  the board plan and leaves the state file unchanged; apply writes the
  move (upload guarded by the expected state hash) in the same run as its
  board ops, re-plans against the moved state, applies, and moves the rows
  back if that re-plan or apply fails. The apply summary keeps `pours.move`.
  The move itself writes nothing to the board (a changed pour name is still
  the normal name update); with the block kept, the next run is a no-op.
  Refused: `from` still declared (`POUR_MOVED_DECLARED`), `to` not declared
  or no state row at `from` (`POUR_MOVED_UNKNOWN`), rows at both addresses
  (`POUR_MOVED_CONFLICT`), a bad block (`POUR_MOVED_INVALID`).
- Other kinds (classes, differential pairs, via-profile templates) keep their
  markers for now.

## Three-way planning

The planner compares desired, last-applied and freshly observed properties.
It distinguishes create, update, delete, no-op, preserved manual state,
conflict and blocked operations. A simultaneous desired and native edit is a
conflict, not last-writer-wins. Plans bind canonical hashes of every input.
Apply refuses a stale plan if desired JSON or the native observation changes.

Adapters publish capabilities by resource type and verb. An unsupported verb
is rewritten to an explicit blocked operation. It cannot disappear from the
plan. Native write capabilities are promoted only after an Altium staged
save/close/reopen/read-back fixture passes for that exact resource family.

Input completeness blockers are first-class plan blockers. A graph can remain
useful for inspection and semantic diff while unavailable native properties
still prevent apply or verification. Partial extraction is never treated as a
converged source of truth.

IR revisions are explicit. `ir.migrate` supports deterministic 0.9-to-1.0
resource-key migration and canonicalization, invokes the document-kind-specific
validator, defaults to dry-run, and refuses source or destination overwrite.

## Schematic IR

The SchDoc vocabulary covers components and pins; wires with every explicit
vertex; junctions, labels, ports and power ports; directives and masks;
hierarchical sheet symbols and entries; buses and entries; harness objects;
and annotations/graphics including text, notes, lines, polygons, Beziers,
images, tables, callouts, hyperlinks, dimensions and title blocks.

Coordinates are integer nanometres and angles are integer microdegrees.
Images are content-addressed. Graphics require explicit style. Connectivity
uses resource addresses so a plan can prove whether an endpoint is retained.
Manual routing is preserved by `ownership: observe` or by ignoring
`vertices_nm`; annotations use the same mechanism.

The reference schema is `schemas/schematic-ir.schema.json`, and
`fixtures/schematic-ir/complete.json` is a deterministic mixed-resource
fixture.

## Multi-board schematic IR

`document_kind: mbsdoc` models the electrical assembly above individual
`.PrjPcb` projects without describing PCB placement or routing. Nested
assemblies contain board modules; each board module references one project and
owns schematic interfaces, module ports, connectors and connector pins.
Multiple board-module instances may reference the same `.PrjPcb`. Connector
pins and module ports carry a stable endpoint reference into that child
project's schematic connectivity contract.
Each board module also binds that contract by bundle-relative path and SHA-256.
Bundle validation opens the child contracts and proves every external endpoint
exists, so a renamed child-sheet port or connector pin cannot leave a dangling
assembly connection.

Physical cable assemblies are first-class objects. A harness owns ends,
contacts, conductors, splices, bundles, shields and differential pairs. Each
harness end declares its physical connector part, position count, gender and
keying plus the board connector it mates with. Each contact explicitly maps to
one connector pin. Unused connector positions and harness contacts must be
listed rather than disappearing from the model. Direct board-to-board
connections may link connector pins or module ports without inventing a cable.

Validation checks project-reference uniqueness, assembly ownership, connector
designators and pin coverage, mating gender/keying/position compatibility,
one-to-one pin maps, conductor fan-out, signal continuity and differential-pair
membership. The cross-board connectivity contract traces every circuit through
board pins, mating contacts and conductors. It also records connector identities,
harness BOM identities, physical mate pin maps, differential pairs and direct
connections, so any pin swap becomes a reviewable contract change.

The schemas are `schemas/multiboard-ir.schema.json` and
`schemas/multiboard-connectivity.schema.json`. The two-board reference fixture
is `fixtures/multiboard-ir/two-board-harness.json`.

## Public workflow

1. `design.state.inspect` creates independently hashed native scopes.
2. Author or adopt a canonical desired graph and validate its document-specific IR.
3. `design.state.diff` reports semantic differences without mutation.
4. `design.state.plan` creates a hash-bound, ownership-aware change plan.
5. `design.state.apply` accepts only a non-stale reviewed plan, uses promoted
   native Altium setters, and performs rollback plus close/reopen read-back.
6. Reinspect, require zero drift, compile, render in Altium and run the relevant
   connectivity and output gates before publication.

This safety boundary is intentional: the resource model and planner are
complete without pretending that an unverified Altium setter is productive.
