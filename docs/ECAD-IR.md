# ECAD IR and whole-library state

The footprint IR is a deterministic authoring and interchange contract. It is
not a substitute renderer or an alternate release authority. A generated
library is releasable only after Altium opens, saves, reopens, enumerates,
renders and compiles it successfully.

## Coordinate contract

- Linear values are signed integer nanometres (`nm`).
- Angles are signed integer microdegrees (`udeg`).
- Positive X is right, positive Y is up, positive rotation is
  counter-clockwise, and geometry describes a top-side component.
- The footprint origin is explicit. No importer may silently recenter it.
- Conversion to Altium internal coordinates happens exactly once at the native
  boundary with decimal half-up rounding.

Floating point is forbidden. This prevents platform-dependent serialization,
binary rounding and visually invisible hash churn.

## Stable identity and canonical form

Every asset, citation, provenance record, pad stack, primitive and 3D body has a
stable lowercase ID. Canonicalization:

1. normalizes strings to Unicode NFC;
2. sorts object keys;
3. sorts ID-addressed collections by ID;
4. emits compact UTF-8 JSON for hashing; and
5. excludes `content_hash` from its own SHA-256 calculation.

Primitive IDs identify geometry across revisions. Pad designators identify
electrical terminals and must be unique within one footprint.

## Altium property completeness

Every pad stack, placed primitive and 3D body may carry an `altium` extension:

```json
{
  "object_kind": "IPCB_Pad",
  "minimum_version": "26",
  "round_trip_required": true,
  "properties": {"PasteMaskExpansionMode": "manual", "JumperID": 0}
}
```

This namespaced envelope is the lossless path for every Altium property,
including properties introduced by later AD releases. Property values may be
nested but must use deterministic JSON values: integer, string, boolean, null,
array or object. Native coordinates and angles remain integer `nm` and `udeg`;
floating point is forbidden. The complete extension participates in canonical
hashes and semantic diffs.

Portable, frequently validated properties stay typed in the core model. These
include primitive rotation, locking and keepout state; line end caps; region
holes; fills; text font/style/mirroring/justification; advanced drill geometry;
and 3D body height, opacity and embedding state. The native envelope covers the
long tail (pad-stack modes and per-layer shapes, mask/paste overrides, tenting,
test-point and jumper flags, union/net-tie metadata, text/barcode details,
region flags, and future AD object-interface properties).

A writer or extractor must never ignore this envelope. It must either set and
read back every property exactly or fail with an unsupported-property error.
This preserves Altium as the source of truth without making the portable schema
track every version-specific interface member.

## Geometry model

Pad stacks separate reusable copper/drill/mask/paste definitions from placed
pads. Released shape vocabulary is circle, rectangle, rounded rectangle and
oval. Primitives cover pads, lines, arcs, fills, polygonal regions (including
interior holes) and text on
domain-qualified layers such as `copper.top`, `silkscreen.top` and
`courtyard.top`.

`mask.*` and `paste.*` may be expressed as pad-stack expansions or explicit
primitives when a package needs custom apertures. Importers must reject any
construct they cannot reproduce exactly; approximation is never implicit.

## 3D assets

Assets are content-addressed and use bundle-relative POSIX paths. Each record
contains SHA-256, source URI and license. A body binds an asset to an exact XYZ
translation, XYZ microdegree rotation and RGBA color override. Importers must
record the final native transform and render multiple orthographic views.

Manufacturer STEP is preferred, followed by an Altium IPC-generated model.
Unverified third-party models and silent extrusions are not acceptable release
inputs.

## Provenance

Every footprint has one or more scoped provenance records classified as:

- `datasheet` or `vendor` — authoritative package/land information;
- `ipc` — a named IPC construction;
- `house` — an intentional internal manufacturing rule;
- `generic` — a declared standardized placeholder; or
- `inferred` — an explicit, reviewable inference.

Provenance refers to citation IDs. Source documents can be bundled as hashed
assets. A dimension is never allowed to appear authoritative merely because it
was serialized into the IR.

## Validation and linting

The dependency-free validator checks the published schema-critical contract,
IDs/references, exact numeric types, pad count, pin-one presence, asset hashes,
body transforms, courtyard/body/pad enclosure and geometric silkscreen-to-copper
clearance (including full circular arcs). More exact Altium-native geometry
checks remain mandatory after import.

Commands:

```text
python -m etch_for_altium.ir_cli validate footprint.json [--asset-root bundle]
python -m etch_for_altium.ir_cli canonicalize footprint.json [--output canonical.json]
python -m etch_for_altium.ir_cli hash footprint.json
python -m etch_for_altium.ir_cli diff before.json after.json
python -m etch_for_altium.ir_cli migrate old.json --output current.json
```

`diff` compares scalar fields and ID-addressed collections, so a pad move is a
change to one primitive rather than an opaque binary-file replacement.

## Versioning and migration

The `version` field describes the document schema. Readers accept only versions
they understand; migration is explicit and produces a new canonical hash. The
migration registry supports the development `0.0.1` form (`nanometer` and
degree rotation), and upgrades 0.1.0 documents to 0.2.0 without inventing
native properties. Lossy migration is forbidden.

Board-scale IR v2 adds a compatibility registry for existing whole-library
and SchDoc state. `ProviderDataCli migrate --input V1_JSON --address STABLE_ADDRESS
--output V2_JSON --receipt RECEIPT_JSON` wraps the entire canonical v1 document
as one `org.etch.wrapped-v1-resource` content leaf. The source payload,
including its legacy `content_hash`, is retained whole. The receipt binds old
and new roots and proves that unwrapping reproduces the exact canonical source
bytes. Compatibility leaves are observe-only; migration cannot silently make
their contents managed or require a second semantic representation as truth.

## Board-scale mirror discovery

`design.pcb.census` is the read-only precursor to the PcbDoc IR-v2 mirror. It
walks the native board exactly once, inventories every object family and its
typed getter surface, and publishes identity, physical-layer, net, and route
ownership evidence without saving the document. Unknown families fail closed.
Altium violation objects are explicitly derived DRC/check state, not desired
design resources.

Close/reopen probes demonstrate that native `UniqueID` and handle values are
not universal persistent identities, even when the PcbDoc bytes and all
semantic fields are unchanged. A resource therefore keeps the stable address
minted at first observation. Native IDs are correlation evidence; compiled
endpoint membership correlates net renames, and split/merge uses explicit
lineage. Coordinate or name proximity is never an identity fallback.

Physical V7 stack layers have unambiguous native roles. Mechanical,
documentation, assembly, and courtyard roles are not inferred from a layer
number or name: the bundle's explicit `layer_profile` chooses them, and an
ambiguous mapping blocks management.

`design.pcb.pull` is the promoted read-only PcbDoc mirror. It opens a saved
document through one serial board iterator and emits verified IR-v2 Merkle
roots with per-resource loss, stable component/net correlation, explicit
connection and route resources, dirty-address accounting, and a native-file
hash cache hit that does not touch Altium. `etch pull Board.PcbDoc --bundle
observed.bundle` is the operator surface. The bundle folder is replaced on
each pull, so pull refuses (`BUNDLE_OUTPUT_UNSAFE`) a folder that is or holds
the board's own folder, or a non-empty folder that is not an earlier bundle of
the same kind. Route geometry and component XY are
observed only: neither may be adopted or written. Incomplete or ambiguous
topology remains queryable with an addressed blocker; the provider never
invents an endpoint.

Bundle comparison walks decoded manifest/design/trie nodes while checking each
resource leaf's raw hash and byte count. Unchanged resource bodies are not
decoded. Assets and loss roots remain fully decoded and recursively verified,
and extra store objects fail closed. Python independently reconstructs the
same manifest and semantic diff; it is a cross-check, not the performance
path.

`design.mba.pull` applies the same mirror-first cycle to a saved MbaDoc. A
versioned child-binding document maps each native design file to a recursively
verified PcbDoc manifest and an exact project connector-contract hash. Native
board parts, rigid transforms, connector components and mated pairs then become
addressed `org.etch.multiboard-resource` leaves. Mates resolve only through the
bound child connector identity: a missing endpoint, duplicate pair, missing
child, or ambiguous binding is an addressed loss blocker.

Rigid transforms use a deterministic integer 4×4 encoding: rotational
coefficients are q1e9 and native metric translations are nanometres. Native
bounds remain derived validation/capture data and are not desired transform
state. A binding-policy hash participates in the manifest, so changing a child
manifest, connector contract or mapping invalidates the cache before any
Altium read.

## Whole-library state provider

`org.etch.library-bundle` is the canonical desired/observed state for
an entire PcbLib or SchLib. It is independent of the older single-footprint
authoring document above. A bundle contains deterministic resource addresses,
typed component specifications, a configurable layer-role profile,
content-addressed assets, generator sources and an explicit loss report.

The in-process managed provider owns the complete state cycle:

1. `library.import` adopts an arbitrary native library without changing it. It
   performs a fresh empty-loss refresh, extracts content-addressed assets,
   verifies the native byte hash before and after, and publishes desired, state
   and adoption-report documents. Default and per-address ownership may be
   `managed`, `imported` or `observe`; incomplete exports publish only a blocked
   adoption report.
2. `library.refresh` opens the native library, inventories every component and
   primitive, exports binary assets and writes a canonical bundle. An unknown or
   non-writable native property is a loss blocker; incomplete exports cannot be
   adopted as managed state.
3. `library.state.plan` produces a semantic plan bound to desired, observed and
   prior-state hashes. It first hashes the native library file. When that hash,
   the layer profile, library name and provider codec fingerprint match a prior
   successful refresh, it reads the content-hash-verified observed bundle and
   does not touch the Altium object model. A cache miss performs one serial
   native refresh and publishes that observed bundle for later plans. Deletion
   is protected and simultaneous desired/native edits are conflicts. Resource
   lifecycle defaults `prevent_destroy` to true. `ignore_changes` contains JSON
   Pointers relative to `spec`; ignored values are replaced from observed state
   during both comparison and mutation materialization, so an unrelated update
   cannot overwrite them. Every operation carries canonical JSON-Pointer
   `property_changes` with exact before/after values, risk classes and required
   approvals. The summary contains deterministic before/after render target
   sets; it never infers targets from presentation text.
4. `library.state.review` recalculates and exact-hash-compares the saved plan
   before doing any rendering. It invokes Altium's native library painter only
   for affected resources that exist in the current pre-apply library, records
   unavailable create-only targets explicitly, verifies the native file stayed
   byte-identical, and writes a hash-bound review artifact. The host CLI can
   turn the plan plus this artifact into a self-contained filterable HTML view.
5. `library.state.apply` requires the reviewed plan hash. `library.converge`
   performs plan and apply in one call when policy permits.
6. Apply is backup-first and durable-journaled, then saves, closes, reopens and
   re-exports before requiring the second plan to contain only no-ops. PcbLib
   uses a local staging library and atomic publication. SchLib uses a
   hash-bound in-place transaction because the schematic server aliases staged
   copies by document identity; rollback restores and byte-verifies the backup
   on every failed postcondition.
7. State begins at serial 0 under a stable lineage UUID. A retained apply or
   explicit state move increments the serial and binds `previous_state_hash`.
   Receipts bind both native file hashes and the resulting state identity.
   Identical reviewed-plan retries replay from the durable receipt without
   touching Altium. State-critical native operations use process-independent
   file-handle locks in ProgramData, keyed by normalized native path; durable
   metadata remains inspectable after release without writing beside the library.
8. The optional local Git state backend uses an isolated index and atomic
   expected-HEAD `update-ref`, so concurrent or stale writers cannot silently
   overwrite state and unrelated files cannot enter a state commit.

Provider-local model paths, raw STEP transport hashes, Altium import-instance
checksums and timestamps do not participate in semantic identity. Embedded
models use the shared normalized STEP shape/product graph; raw bytes remain
hash-verified during transport. STEP normalization is cached by raw SHA-256 in
the versioned `step-semantic/v1` namespace. Observed-bundle caches are keyed by
the native file SHA-256, library name, exact layer profile and explicit native
observation-codec fingerprint. Mutation-only provider builds therefore retain
valid observations; any exporter semantic change must bump that fingerprint.
Neither cache has time-based expiry: changed bytes/profile/codec
select a different key, and invalid or hash-stale entries are ignored. Primitive
IR identities are deterministic content-occurrence IDs: a canonical semantic
primitive hash plus an occurrence suffix for identical duplicates. Altium
runtime UniqueIDs are diagnostic only because some factory objects discard or
regenerate them on save. Inserting a distinct primitive therefore retains every
existing identity; duplicate occurrences remain deterministic.

Resource renames use top-level Terraform-style `moved` declarations containing
explicit `from` and `to` addresses. The authoritative native planner emits one
move while the source exists, treats the declaration as inert after the target
has converged, and fails closed on missing sources, kind mismatches, collisions,
or ambiguous mappings. A state-only move helper updates an address without
touching Altium and refuses missing sources or occupied targets.

Ownership is operational, not descriptive. `managed` resources may be created,
updated, moved and—under lifecycle approval—destroyed. `imported` resources are
recorded but preserved until explicitly promoted to managed. `observe`
resources are likewise preserved while native drift remains visible in plans.
A non-managed resource cannot be created or moved, and removing a non-managed
resource from desired state never deletes its native counterpart.

Electrically risky changes fail closed until the operator supplies the exact
approval row emitted by the plan. Approval identity is the tuple of resource
address, risk class, observed-spec hash and effective desired-spec hash. The
v1 risk classes are pin numbers, pad designators, pin/pad maps, drill geometry,
plating and layer roles. Stale approvals cannot match a changed plan and do not
carry forward implicitly. After an approved apply advances prior state, the
same desired state plans empty without recurring approval. Layer-role changes
are explicit state-only operations when native geometry is otherwise unchanged.

Native generators are data sources. `library.generator.capture` binds exact
inputs and a runtime capability fingerprint to a baseline bundle; intentional
downstream changes remain ordinary reviewable IR deltas. The host client can
atomically stage a portable bundle and all assets, but Altium alone performs
refresh, mutation and read-back authority.

Whole-library operations are deterministic and resumable through native job and
transaction journals. Altium object-model reads and writes always run through
one serialized main-thread queue; only AD-free hashing, canonicalization,
normalization and diff work may run on host workers. State and receipts live
beside desired bundles in the project. The production guarantee is an empty loss report plus
`diff(desired, re-exported) == empty`; renders remain human-review evidence.

## Compiled design: emitted files

`etch design compile <board.py> -o <dir>` splits a compiled design into files that existing etch writers apply
as they are (no hand-written glue, no second unit converter):

| File | Form | Applied by |
| --- | --- | --- |
| `<library>.desired.json` | `org.etch.library-bundle` per Symbol/Footprint library | the library-bundle apply path (unchanged) |
| `<board>.links.json` | component address -> symbol, SchLib, footprint, PcbLib, designator | link data (unchanged) |
| `<board>.book.json` | `org.etch.sheet-drawing-plan` 0.3.0 book from `Board.sheets()` (sheet symbol ids are child hierarchy addresses; `bindings.schlib_content_hash` is a stand-in until bound to the published SchLib) | `etch sheets apply` |
| `<board>.board.json` | `org.etch.board-setup` 1.0.0: stackup rows in the `pcb.stackup.apply` form (see below), rules (header gaps left out), net classes | `etch board apply --file` |
| `<board>.mcad.json` | `org.etch.mcad-exchange` 1.0.0 (mm): polygon outline as line segments, holes `H1..n` without owner | `etch mcad import --only outline --only holes` |
| `<board>.pairs.json` | `{"pairs": [{name, positive_net, negative_net, present}]}` | `pcb.diff_pairs.plan` / `.apply` params |
| `<board>.planes.json` | `{"internal_planes": [{layer, net_name}]}` from stackup `plane_net` | `pcb.planes.apply` params (caller adds `path`, `expected_sha256`, `managed_prefix`) |
| `<board>.placement.json` | `{schema: "org.etch.pcb-placement-plan", status: "declared", moves: [{designator, to: {at_nm, rotation_udeg}, side}], routes?: [{address, segments}]}` from `Board.placement()` (designators in natural order); optional `routes` = declared copper of the moved parts' pad nets, carried in the same change set | `etch board place --placement` (binds `from` against the pulled board) |
| `<board>.rooms.json` | `pcb.room.plan` apply form, status `planned`: `rooms[]` (`action` create, `name`, `component_class`, `boundary_nm`, `shape_kind` rectangle/polygon, `rectangle_nm` or null, `constraint_layer_id` 1/32 + `constraint_layer_name` eV6_TopLayer/eV6_BottomLayer by side, `confinement_style` 0, `lock_components` false, `enabled` true) + `component_classes[]` (`action` create, `name`, `members` designators) from `Board.rooms()` | `etch board place --rooms` (binds create/update/no change against the pulled board) |
| `<board>.pours.json` | `{schema: "org.etch.pcb-pour-plan", status: "declared", board, polygons: [...], polygon_manager: {address, order}}` from `Board.pours()`: one `design.pcb` polygon resource per `Pour(name, net=, layer=, outline=, order=)` (`address`, `net_name`, `spec` with name, signal `layer_name`, line-segment `boundary` in nm, `pour_settings`; `board_margin("0.5mm")` insets the lattice-snapped header outline), `polygon_manager.order` = the declared `order` | `etch board place --pours` (binds by address, then name: create / update / no change) |

A Symbol carries at most one current footprint model: an implementation with `model_type` PCBLIB (the default) and
`is_current` not False (the bundle form defaults it to True, Altium keeps one) counts as current. A second one is
`SYMBOL_CURRENT_MODEL_MULTIPLE` at compile, one finding per symbol with its source line, `symbol` and `models`;
set `is_current: False` on the extra models (BENCH1R-1D: a two-model CAP/RES drifted on apply).

Rule scopes in `<board>.board.json` carry the IR's unit-suffixed text (`InRegion(26.7mm, 11.7mm, ...)`): the file
is etch input and `pcb.rules.apply` requires a unit on every length inside `InRegion(...)`
(`RULE_SCOPE_UNIT_REQUIRED`, H170); the writer converts to Altium's stored bare mil (B21/H171). Each scope must have
an Altium encoding under the design-plan scope normalizer (the twin of the C# `PcbRuleScopeCore.Normalize`): a
`Rule` whose scope has none (for example a sub-nm length outside `InRegion`) is `RULE_SCOPE_INVALID` at compile with
the source line, and the emitter refuses such a scope in a hand-edited IR the same way. `etch board apply` compares a
pulled scope (bare mil) and a source scope (units) in one form, both normalized to bare mil, so the same region is no
change and a 0.01 mm shift is. Rule priorities in the source are checked per kind at compile: each is 1..n (n = the source's rules of that kind) and used once, else `RULE_PRIORITY_INVALID` with the source line. Files appear only when the design declares their content (a Board without
`sheets()` emits no book).

Stackup rows in `<board>.board.json` carry every field `pcb.stackup.apply` writes: `name`, `layer_kind` (first copper
`eV6_TopLayer`, last `eV6_BottomLayer`, inner signal layers `eV6_MidLayerN`, `plane_net` layers
`eV6_InternalPlaneN`, numbered top down), `copper_thickness_nm` and `dielectric` = `{material, height_nm,
dielectric_constant, loss_tangent, type}` (constant and loss tangent as decimals, `type` the `PCB.TDielectricType`
ordinal: none 0, core 1, prepreg 2, surface-material 3, film 4) or null. The IR header keeps
`dielectric_constant_ppm`, `loss_tangent_ppm` and the `type` name. The source states each value
(`Dielectric(height, er=, loss_tangent=, type=)`); a missing one is `HEADER_STACKUP_VALUE_MISSING` with the source
line, never a default, and an internal plane as first or last layer is `HEADER_ITEM_INVALID`. Plane nets stay in
`<board>.planes.json`.
Every net the header names (a rule scope's `InNet('...')`, a net class member, a diff pair net, a stackup
`plane_net`) must be a net of the compiled netlist: an unknown one is `HEADER_NET_UNKNOWN`, one finding with the
source line per header item.

Placement and rooms: a Board may define `def placement(self) -> list[Place]` with `Place(designator, x, y,
rotation="0", side="top")` (reference point with units, rotation in degrees, normalized to 0..360) and
`def rooms(self) -> list[Room]` with `Room(name, rect=(x1, y1, x2, y2) | polygon=[(x, y), ...] | margin=length,
members=[...], sheets=[...], side="top", component_class=None)` (members by designator and/or every part of a
hierarchy sheet page key; the component class defaults to the room name). `margin=` makes the room the rectangle
around every member's pads (from its `Place` and library `Footprint`: bottom mirrors x, then rotation) plus the
margin, rounded outward to the lattice, so a source cannot cut a room tighter than its parts; a member without a
`Place` or a Footprint with pads is refused (`ROOM_MEMBER_GEOMETRY_UNKNOWN`). A hand `rect=`/`polygon=` whose placed
members' pads reach outside it compiles with the warning `ROOM_TIGHTER_THAN_MEMBERS` (`warnings[]`, not in the IR). Every length is snapped to Altium's coordinate lattice
(1 coord = 2.54 nm), the value a pull reads back (20 mm is 20000001 nm). Compile refuses, with the source line:
`PLACE_UNKNOWN_DESIGNATOR`, `PLACE_DUPLICATE`, `PLACE_OUTSIDE_OUTLINE` (reference point outside the header
outline; on the edge is inside; no check without an outline), `ROOM_MEMBER_UNKNOWN`, `ROOM_SHEET_UNKNOWN`,
`ROOM_DUPLICATE` (room or component class name twice); bad arguments are refused at the call (`PLACE_INVALID`,
`ROOM_INVALID`, `FLOAT_QUANTITY`, `BARE_LENGTH`). The IR carries `placement` / `rooms` only when the Board defines
the hook, so a Board without them keeps its content hash and emits neither file. Emit refusals: `SHEETS_INVALID`, `SHEET_DUPLICATE`,
`SHEET_UNKNOWN`, `SHEET_MISSING`, `MCAD_OUTLINE_KIND`, `RULE_SCOPE_INVALID`.

Inputs `etch sheets plan|apply` needs beside the book:

- `--library <L.SchLib>`: the local working-copy SchLib the book's symbols come from (staged to the host).
- `--library-hashes <libs/published/library-hashes.json>`: written by `etch pull <local L.SchLib>` (a complete
  export only) as `{host library path: {bundle_content_hash, native_sha256, published_utc}}`, the publication
  record of docs/SHEET-DRAWING-PLAN-SPEC.md. The key is the host path the pull staged the SchLib to, which is
  the `library_path` `etch sheets --library <same local SchLib>` sends. The book's
  `bindings.schlib_content_hash` must equal that `bundle_content_hash` (`<L>.observed.json` content hash), or
  the plan refuses with `PLAN_STALE`. A host SchLib pulled with `etch pull --background <host L.SchLib> --bundle
  <host bundle>` writes the same record on the host, at `<library folder>\published\library-hashes.json` keyed by
  that host path; pass that host path as `--library-hashes`. `--bundle` must be a host path too: a local one is
  refused before the submit (`ARGUMENT_INVALID`), as the job could only fail on it on the host.
- `--template <blank .SchDoc>` (optional): a full host path, or a plain name resolved under etch's template root
  `C:\Etch\templates`. Without it, each new page is created through Altium's new-document route (as
  `project.scaffold` does) on Altium's default 100 mil snap grid. With it, the plan refuses a template whose snap
  grid does not divide 100 mil (`TEMPLATE_GRID_INCOMPATIBLE`). The single-sheet plan (`schematic.sheet_plan.*`)
  takes the same optional `template_path` for a new sheet: without it Altium's new-document route, a template that is
  not a `.SchDoc` (`TEMPLATE_INVALID`) or is missing (`TEMPLATE_NOT_FOUND`) is a plan blocker, and the reply's
  `new_sheet` names the source and whether the sheet joins the existing project. The library actions still require a
  template (`TEMPLATE_REQUIRED`).
- Local paths may be relative to the current folder; a relative path that does not exist here is refused
  before upload (`file not found ... needs its absolute path`), never sent for the host to resolve.

Offline book check (no Altium): the ProviderDataCli `validate-sheet-plan` verb runs the same plan core the host
uses at plan time:

```
dotnet native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll validate-sheet-plan \
  --plan <board>.book.json [--library-hashes libs/published/library-hashes.json --library-key <host SchLib path>] \
  [--schlib-bundle <L>.observed.json] [--output report.json]
```

It prints `org.etch.sheet-drawing-plan-validation` (`status`, `violations[]` with `code`); 0 violations means the
book passes the schema, geometry and (with `--library-hashes`) binding checks. It is a ProviderDataCli verb, not
an `etch sheets` action.

### Flow from a compiled design to a PCB

The emitted files go through five etch commands, in this order, with no glue script in between:

```
etch design compile boards/bench/board.py -o out/                       # 1. emit the files above (offline)
etch apply lib/Bench.SchLib out/Bench.desired.json                      # 2. library apply (each emitted library;
etch apply lib/BenchFootprints.PcbLib out/BenchFootprints.desired.json  #    then `etch pull` the SchLib to publish its hashes)
etch sheets apply out/Bench.book.json --project <PrjPcb> --target TOP.SchDoc \
  --library lib/Bench.SchLib --library-hashes lib/published/library-hashes.json \
  --links out/Bench.links.json [--footprint-library lib/BenchFootprints.PcbLib]   # 3. sheets + footprint links
etch project complete out/Bench.board.json --prjpcb <PrjPcb> \
  [--footprint-library lib/BenchFootprints.PcbLib]                     # 4. PcbDoc, outline, PcbLib members
etch eco <PrjPcb> --apply                                          # 5. schematic -> PCB
```

- Step 3, `--links <board>.links.json`: after the book is applied, each page's placed parts get their footprint
  library link (`schematic.component_links.plan` + `.apply` per page, matched by designator, bound to the page
  hash the plan read). The pages are then accepted as the book's baseline, so the next `etch sheets plan` is not
  `PLAN_STALE` because of the links. It also runs when the book plan is empty (pages already drawn: each page
  reports `unchanged` when the links are already written). A link whose designator the book does not place is
  refused before any host call. `--footprint-library` (repeatable) names the PcbLib the links point to; the
  default is `<pcblib>.PcbLib` beside `--library`.
- Step 4, `etch project complete <board>.board.json --prjpcb <PrjPcb>`: the `org.etch.board-setup` file is
  detected by its schema. The board outline comes from the sibling `<board>.mcad.json` (etch repeats the first
  vertex to close it). The PcbDoc and the PcbLibs the sibling `<board>.links.json` names (or
  `--footprint-library`) are added as project members in one call. An existing PcbDoc is never re-initialized,
  so the step is safe to re-run.
- Step 5, `etch eco`: the PCB gets the components with the footprints step 3 linked. Stackup, rules and classes
  from `<board>.board.json` are applied with `etch board apply --file`, holes with `etch mcad import`.
