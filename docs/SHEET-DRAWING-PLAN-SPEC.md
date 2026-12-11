# Sheet drawing plan — interchange spec

Status: **final, 0.1.1.** (0.1.1 is additive over 0.1.0: optional
symbol `comment`; `no_erc` added; §binding-hash defined.) Defined by etch and
consumed by `etch sheets plan|apply`; any schematic layout generator can emit it.

Machine schema: [`sheet-drawing-plan.schema.json`](sheet-drawing-plan.schema.json)
(`org.etch.sheet-drawing-plan` v0.1.1; 0.1.0 plans remain valid).

Book versions: **0.3.0** is the 0.2.0 book schema unchanged plus one rule:
a component (`symbol`) or `sheet_symbol` whose `id` equals its `designator`
is refused with `BOOK_ID_IS_DESIGNATOR` (designators are never keys; use a
stable id such as an instance path). 0.1.x and 0.2.0 plans keep working: the
same check is a non-blocking warning (`warnings[]`, code
`BOOK_ID_IS_DESIGNATOR`, count + first 5 ids), never a refusal.

## Binding-hash definition

`bindings.schlib_content_hash` is the **canonical observed-bundle
content_hash of the managed SchLib** (the semantic hash etch's mirror
computes) — NOT a hash of the raw .SchLib bytes, which churn on Altium
format resaves. etch publishes it per library state as
`published/library-hashes.json`
(`{library_path: {bundle_content_hash, native_sha256, published_utc}}`),
refreshed on every library pull/release, so plans bind without a VM
round-trip. Until first publication, generator-side stand-ins are tolerated
by the validator as `PLAN_STALE` (never applied), which is the correct
fail-closed behavior.

## Division of responsibility

- **The layout generator** computes geometry (placement + routing) from CSV design
  intent and emits one plan per sheet, including an explicit
  `expected_netlist`.
- **etch** owns all Altium contact: validates the plan host-side, applies it
  through the standard hash-bound transactional path, has Altium compile,
  and verifies the compiled netlist equals `expected_netlist` — rollback on
  any mismatch. etch never infers connectivity and never fixes geometry.

## Core contract (answer b)

etch does NOT replicate Altium's connectivity inference and never will (the
architecture forbids reimplementing Altium semantics). Instead:

> The apply FAILS unless Altium's own compiler produces exactly the plan's
> `expected_netlist` (local scope per sheet; `hierarchical` rows checked
> against the flattened project). Rollback is byte-exact.

The layout generator must therefore follow the conservative geometry discipline below,
inside which Altium's behavior is empirically unambiguous:

1. Electrical contact happens only at coinciding **on-grid points**: a wire
   *endpoint* on a pin terminal, port connection point, power-port point, or
   another wire's endpoint/vertex.
2. **Crossing doctrine (normative, closes the crossing question):**
   - **Plain crossings are legal and fully supported.** Two wires crossing
     at points interior to both segments, with no shared vertex and no
     junction, never join and compile as distinct nets. Dense schematics
     require flyover crossings; validators must ACCEPT them in generated
     and human sheets alike. (An earlier blanket prohibition of generated
     crossings is superseded by this rule.)
   - **Joins are T/Y-style only.** A `junction` is valid only where exactly
     three wire arms meet at an on-grid point that is an ENDPOINT of at least
     one participating wire, with every participating wire carrying an
     explicit vertex there. Component-pin contacts, corners, and two-wire
     continuations do not use junction markers. Never route a wire through a
     terminal without ending there. etch materializes exactly the declared
     junctions as persisted native three-arm wire topology; Altium derives
     the visible dot. It does not depend on the transient standalone
     `eJunction` object, which AD discards during SchDoc save.
   - **X-style joins are prohibited.** A junction at a point interior to
     two crossing wires (four continuing arms) is rejected by the
     validator and never materialized — the classic drafting rule: a 4-way
     dot is one faded pixel away from meaning the opposite. A four-way
     electrical meet is drawn as two offset T-joins.
   - The compiler remains the only authority on "connected"; these are
     drawing-discipline rules that make its inference unambiguous,
     enforced at plan validation, before Altium is touched.
3. A `net_label` binds to the wire whose **vertex** it sits on (never
   mid-segment).
4. **Names are netlist identity**: same label/port name in scope = same net.
   Duplicate-net-names hazard:
   identical names in sibling scopes WITHOUT hierarchical continuation
   compile as disjoint namesake nets. etch rejects a plan whose
   `expected_netlist` would require joining namesakes. Within one sheet,
   repeated/local named connectivity uses `net_label`, never `port`. A `port`
   is exclusively a hierarchical boundary and defaults
   `requires_parent_entry: true`.

## Normative answers

### a. Grid
Base unit: native schematic unit, **1 tcoord = 10⁻⁷ inch** (1 mil =
10,000 tcoord; e.g. 45000000 = 4.50 in). Placement grid: **100 mil =
1,000,000 tcoord**. On-grid, mandatory, validated host-side before any
Altium contact: symbol origins, wire vertices, junctions, net-label
anchors, port connection points, power-port points, no-ERC markers.
Exempt: free text, attached designator/comment text offsets, title block.
Violation → `PLAN_INVALID:GRID_VIOLATION`, never applied.

### c. Pin hotspots
etch resolves terminals natively at apply: place, then read sheet-absolute
pin locations from the placed instance (Altium fact: post-placement
`GetState_Location` is sheet-absolute); free end = location ± pin length
along orientation. Guarantee the generator may rely on: **symbol origin
on-grid + SchLib symbol with on-grid pins and 100-mil-multiple lengths ⇒
all terminals on-grid.** The managed production SchLib is held to that
standard as a library gate. The generator MAY plan from
the library's symbol CSVs, but the trust anchor is the plan's
`schlib_content_hash` binding (library drift → `PLAN_STALE`) plus the
expected-netlist verification.

### d. Coordinates & conventions
Origin bottom-left, **Y-up**, integer tcoord. Rotation counter-clockwise in
{0, 90, 180, 270} about the symbol origin. `mirrored: true` = X-flip applied
**after** the rotation (Altium convention, read back natively in SCH-LINT1B:
a mirrored rot 90 part equals flip-then-rotate by 270). Attached-text offsets
are in the symbol's unrotated frame and follow the same order.

### Offline compile check (naming)

`validate-sheet-plan` also applies Altium's net-naming rules per sheet (Automatic scope = Hierarchical in a book
with sheet symbols). A sheet net is named by every net label, power port, port and sheet entry on it; a wire on a
harness connector entry is a member net named `<carrier>.<entry>` by the harness port or harness sheet entry of
that harness type on the sheet. Two names on one net = `NET_MULTIPLE_NAMES` (object_id = the disagreeing label).
A port and a net label of one name on one sheet are joined only by a wire: Altium does not connect them by
name on the same sheet, so a same-name label off the port's net = `PORT_LABEL_SAME_NAME` (object_id = the label;
fix: draw a wire to the port, or keep the one port and drop the label). A second port of one name on a sheet =
`SAME_SHEET_PORT_REUSE` (wire to the existing port).
A harness definition file must be `<sheet>.Harness` for a sheet holding a connector of that type
(`HARNESS_FILE_NOT_SHEET_NAMED`). Not modelled: Flat/Global scope, project name-priority options, pin geometry.

### e. Failure model
Atomicity unit = **one sheet = one plan = one transaction** with byte-exact
backup/rollback; no partial persistence ever. Error taxonomy (stable):
`PLAN_INVALID` (schema/grid/orthogonality/duplicate-id; host-side),
`PLAN_STALE` (binding hash mismatch), `LIBRARY_BLOCKER` (lib_ref absent or
ambiguous), `APPLY_FAULT` (native failure, rolled back), `NETLIST_MISMATCH`
(compiled ≠ expected, rolled back, report carries the diff),
`VERIFY_UNAVAILABLE` (compile failed, rolled back). Multi-sheet jobs are
ordered sheet transactions; failure stops the sequence and reports which
sheets landed (each individually consistent).

### f. Verification surfaces (generator Gate 1)
Per applied sheet, hash-bound, consumable off-VM: (i) the compiled
connectivity contract plus a normalized netlist export — field-level
compatibility with the consumer's netlist contract checker is pending
the format sample (open ask 1); (ii) the `etch check` ERC/compile report
(IR-addressed rows, stable identities, duplicate-net-name findings
first-class).

### g. Mirror direction (SchDoc → plan readback)
The schematic mirror already round-trips SchDoc geometry losslessly at
drawing fidelity. Plan-shaped readback is a thin host-side projection of the
existing bundle — no new Altium capability; expected to land with/after
the schematic apply path. Caveat: `meta` provenance survives only for objects written
through this schema; hand-drawn objects mirror back with empty `meta`
(which is the correct merge-tooling signal).

## Scope decisions

- **Buses + bus entries: excluded from v1** (not in the promoted mirror
  set; known adjacent AD quirks; nothing near-term needs them). Additive in
  0.2.0 — the object `oneOf` is closed, so v1 consumers are unaffected.
- **`no_erc`**: supported. Apply places the markers and verifies them on
  readback; a page that marks unconnected pins with `no_erc` needs no
  placeholder NC nets.
- **`meta`** (opaque provenance, per object): round-tripped byte-exact,
  hashed as part of the plan, never interpreted by etch.
- **Nothing uses SetState_HiddenNetName** (permanent footgun ban).
- Illegal states made unrepresentable where cheap: orthogonality is
  structural (consecutive vertices differ in exactly one axis), rotations
  are enums, connective coordinates are grid-validated, object ids unique.

## Resolved finalization points

1. **Netlist export format** (surface f(i)): normalized CSV with exact
   columns `board,designator,pin_number,pin_name,net,sheet` per
   the consumer's netlist contract checker. NC pins carry no net and
   are omitted entirely; an `NC`/`NC_*` placeholder net in a plan's
   expected_netlist is a `PLAN_INVALID` error; every connected pin appears
   exactly once.
2. **Member grammar frozen**: `<refdes>.<pin_designator>` (pin designators
   may be alphanumeric, e.g. `U1.AC13`), `port:NAME`, `power:NET@id`. No
   sheet-entry members in v1; off-sheet signals go through `port` objects
   (hierarchy), power nets through `power_port` (global).
3. **Title block enumerated**: `Title, Project, SheetNumber, SheetTotal,
   Revision, GeneratedBy, Date` — closed set in the schema.
4. **`meta` envelope confirmed**: observed max 88 B / avg 63 B per object
   (~70 KB worst-case sheet) — digest-budget-neutral.
5. **Multi-unit supported in v1**: `part` selects the unit of a multi-unit
   symbol (for example a PMIC split into A/B/C units). Acceptance includes
   one multi-unit placement.
6. **Golden fixtures**: the cross-tool acceptance set is three real pages
   (a small page with a 148-row expected netlist, a 1146-object page for
   scale, and a label-first page with 15 `no_erc` markers). They come from a
   private design and are not part of this repository; the public tests use
   the synthetic plans under `fixtures/`. Acceptance also cross-checks etch's
   §f netlist export against each page's expected netlist.
7. **Symbol `comment` (0.1.1)**: optional display-only
   string on `symbol` — the instance Comment value (e.g. "100nF 10% X7R
   25V"). Never netlist identity; pairs with `comment_text` for
   visibility/placement.

## Apply policy

- **Candidates**: a structurally valid plan that applies cleanly and passes
  expected-netlist verification auto-applies — no per-sheet approval.
- **Production documents**: every apply requires an explicit approval.
- **The acceptance bar is strict**: the golden fixtures apply and pass the
  native Gate 1 (netlist CSV + ERC), PLUS a regenerate→re-apply round on a
  changed page proving the plan touches only changed objects and Gate 1
  stays green — the incremental redraw workflow is proven before the
  real designs rely on it.
