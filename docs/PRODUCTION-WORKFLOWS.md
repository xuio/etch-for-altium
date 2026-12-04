# Production workflows

This document is the release boundary for the managed extension and
the offline controller. A capability is production-supported only when its
native writer performs backup, save, close, reopen, typed readback and rollback,
and its capability catalogue entry is `available`.

## Desired state and transactions

`production.change_set.validate`, `production.change_set.plan` and
`production.change_set.review` produce a strict, dependency-ordered,
human-reviewable multi-document plan. Every resource is bound to an exact
SHA-256 and unsaved native documents are conflicts. `change_set.apply` runs only
promoted managed actions, snapshots every affected file first, and restores all
resources if any child action or final close/reopen hash check fails. This is
the Terraform-like assess/plan/apply boundary; manual and unowned primitives
are preserved by each child writer's stable ownership IDs.

The reusable asset registry gives schematic blocks, PCB rooms, IntLibs,
OutJobs, harnesses and multi-board contracts semantic versions, hashes and
dependency constraints. Resolution emits a deterministic lock; stale-consumer
inspection detects both version and content drift.

Selective library reuse is a promoted transaction. `library.transfer.plan`
and `library.transfer.apply` copy complete native SchLib symbols or PcbLib
footprints between same-kind files with optional renaming and explicit
fail/replace collision policy. Source and destination hashes are mandatory;
unselected destination components are retained and a failed save/reopen
semantic readback restores the original destination bytes.

## Native coverage

- PCB reusable-layout apply supports component placement and ownership-tagged
  track, arc, via, fill, text, region, polygon, keepout, testpoint and dimension
  primitives. It also carries route net scope, differential-pair/xSignal and
  tuning metadata through the room IR. Altium exposes no writable `IPCB_Room`
  factory, so the durable native room identity is a component class plus exact
  ownership parameters on physical primitives.
- Board shape, board-cutout regions, the existing physical layer topology,
  controlled-impedance profiles and 16 scalar rule families have exact native
  readback. New layer topology is initialized from an approved native PcbDoc
  template; it is never synthesized from undocumented binary state.
- Schematic desired state supports connectivity, annotations, images,
  hierarchical/repeated sheet blocks and signal harness objects. The validated runtime only
  persists left-side harness entries and resets an entry display override, so
  those unsupported requests are rejected.
- Project variants support fitted, DNP, alternate choice and parameter
  variations. `bom.reconcile` additionally gates designator/quantity coverage,
  manufacturer and MPN identity, library/footprint attachment, alternate MPN
  and footprint completeness, and configurable sourcing channels/statuses.
- Multi-board/harness IR validates physical connector identities, positions,
  mates, contacts, conductors, splices, bundles, shields, terminations and
  differential pairs. Deterministic materialization emits assembly schematic
  IR, board endpoint overlays and JSON/CSV harness pin maps. Native MbsDoc
  mutation remains gated; schematic materialization and native SchDoc harness
  creation are the supported boundary.

## Compilation, diagnostics and outputs

Project compilation returns bounded structured diagnostics. DRC findings can
be converted into focused `render.document` requests using exact primitive
UniqueIDs, native 2D or orthographic 3D view and native single-layer mode.
Library packages compile through `IProject.DM_Compile`; a fresh non-empty IntLib
and SHA-256 are mandatory.

OutJob configuration is a typed rewrite of a trusted, Altium-authored ASCII
template followed by parse/readback. Generator creation from guessed serialized
records is forbidden. `outjob.discover` is native and released. `outjob.run` is
native-canary promoted using real Altium-authored Draftsman/PDF, variant PDF and
fabrication Gerber/ODB++/PDF fixtures. Netlist, BOM, Gerber X2, IPC-2581, NC
drill, pick/place, test-point and print configuration remain available through
trusted templates; each additional family still requires its own fresh-output
golden before being claimed as release-covered.

ECO differs between the two plugin builds. `pcb.eco.plan` (and `etch eco`)
compiles and hash-binds the complete logical document set and shows the
schematic-to-PCB differences in every build. The release plugin zip on GitHub,
built with the private overlay, also applies an approved plan headlessly
(`pcb.eco_from_schematic`, `etch eco --apply`). A plugin built from public source
has no headless apply path (the public managed API has no ECO factory or commit
service): it plans the ECO, and you apply it with Altium's Design > Update PCB.

## Deployment and transport

Extension installs are immutable, content-addressed releases with receipts and
registry backups. Rollback consumes an exact receipt. The watchdog records
health samples; control profiles, server configuration and job data are loaded
without rebuilding the DLL, while a DLL update still requires one controlled
Altium restart because the CLR cannot unload the extension assembly safely.

Loopback mode uses bearer authentication. Host-only mode requires HTTPS, an
explicit machine certificate, exact client-address and filesystem-root
allowlists, HMAC-SHA256 request signing, timestamp windows, nonce replay
protection and idempotency keys for mutations. No listener is exposed on an
internet-facing interface by default.

## Runtime evidence

The following committed receipts are authoritative:

- `managed-reusable-blocks-ad26.json`: all ten PCB geometry families and exact
  rollback;
- `managed-production-features-ad26.json`: stackup, rule, cutout, native
  document renders, harnesses and variants;
- `managed-rule-matrix-ad26.json`: 16 rule families after close/reopen;
- `managed-eco-boundary-ad26.json`: compiled hash-bound ECO plan and explicit
  ABI blocker;
- `managed-library-package-ad26.json`: fresh 6.4 MB IntLib and SHA-256;
- `managed-library-transfer-ad26.json`: SchLib/PcbLib create, collision
  rejection, replace, source immutability and native close/reopen readback;
- `managed-transport-security-ad26.json`: signed success, replay 409 and
  unsigned 401.

Matched-length amplitude/gap/style and assembly-testpoint board-edge clearance
exist as ABI setters but reset on save in the validated runtime. They are deliberately not
accepted as writable properties. Polygon `poured` is likewise exposed only as
observed cache state because Altium recomputes it during save/reopen.
