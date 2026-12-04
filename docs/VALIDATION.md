# Validation record

The production architecture is the managed extension loaded directly into
Altium plus the portable HTTP client. Validation never accepts reconstructed
CAD state as authority: native inspection, native editor renders, native
save/close/reopen read-back, project compilation and fresh output artifacts are
the release gates.

## Current coverage

- Runtime compatibility is capability-negotiated against the generated action
  catalog rather than pinned to an exact patch release.
- HTTP transport validation covers authentication, path allowlists, request
  schemas, idempotency, bounded queues, cancellation, replay and artifact hashes.
- Library validation covers native SchLib/PcbLib inspection, multipart symbol
  rendering, 2D/vector footprint rendering, orthographic 3D views including the
  underside, model alignment, native library mutation and IntLib compilation.
  Whole-library state validation additionally covers fail-closed refresh,
  cross-runtime canonical hashes, empty loss reports, hash-bound plans,
  transactional rollback, save/reopen re-export, empty second plans and durable
  state/apply receipts. Lineage/serial advancement, hash-bound idempotent replay,
  cross-process lock contention and atomic Git-state compare-and-swap are also
  exercised. The full production libraries are the production fixture;
  small clones exercise changed applies without modifying released binaries.
- PCB validation covers stackup, impedance, rules, board shape/cutouts, DXF
  import, schematic ECO, component links, routing topology, planes, teardrops,
  testpoints, drill pairs, mechanical checks and native DRC.
- Project validation covers native compile diagnostics, incremental compile,
  parameters, grids, variants, OutJobs, fabrication outputs and Draftsman.
- Multi-board validation covers schematic authoring, assembly documents,
  connector/mate topology, collision checks and reviewed waivers.
- Reliability validation covers hot worker reload, bounded retained generations,
  crash recovery, document leases, deterministic replay, native activity and
  Messages-panel capture.
- Design IR v2 validation covers fixed-radix Merkle determinism, bounded
  one-resource churn, recursive content-reference verification, and M9
  lossless wrapping of existing library and SchDoc v1 state. It also covers a
  read-only native PcbDoc census over copied open-source and installed-example
  boards: one serial iterator walk, inherited typed getter coverage, layer and
  route ownership, byte-invariant reads, and close/reopen identity probes. The
  promoted PcbDoc mirror adds native/.NET/Python manifest parity, stable
  endpoint correlation and split/merge lineage, per-resource loss, all-resource
  dirty reuse, an Altium-free native-file cache hit, and a 100,000-primitive
  locality gate. Its .NET diff hash-verifies Merkle leaves without decoding
  unchanged resource bodies; a deliberately opaque route body is the runtime
  regression proof. The M9 gate
  requires byte-equivalent canonical unwrap, identical .NET/Python wrappers,
  receipts and Merkle manifests, BOM-free output, observe-only ownership, and
  fail-closed rejection of tampering or unregistered source schemas. It is a
  pure dry run and performs no Altium/native mutation. MbaDoc mirror validation
  adds a small two-board candidate with a real native mate, exact child
  PcbDoc-manifest and connector-contract bindings, .NET/Python manifest
  equality, all-resource dirty reuse, an Altium-free cache hit, and fail-closed
  dangling/duplicate mate and child-binding fixtures.

## Evidence

Native receipts are written on the Windows host that ran the gate (under
`C:\Etch\evidence` by default) and are not part of this repository. The
host-side gate scripts that produce and re-check them belong to the
maintainers' release process and are not published either. Native handles may
vary and are never treated as the IR identity anchor.

The compact repeated-project fixture is the pinned, licensed NodeMCU project in
`fixtures/open-source/nodemcu-devkit`. Tests copy it to an allowlisted local
NTFS workspace and never modify the vendored source.

## Failure policy

Missing native properties, incomplete primitive families, stale hashes,
Messages-panel errors, clipped/blank renders, missing output files, mismatched
variants, unverified model transforms and nonzero post-apply drift all fail
closed. A successful host-side IR check alone never promotes a native feature.

## Whole-library acceptance

A library is managed only when `library.refresh` reports `complete: true`.
Unchanged acceptance requires every resource operation to be `no-op`. Changed
acceptance uses a disposable clone and requires native mutation, exact
save/close/reopen re-export, atomic publication and an empty second plan. The
portable Python implementation must produce the same canonical SHA-256 as the
native provider; transport paths and raw model bytes are verified separately.

Run `windows/test-library-import.ps1` for read-only adoption,
`windows/test-library-state.ps1` for refresh and
`windows/test-library-state-roundtrip.ps1` for plan or converge. The pragmatic
project gate exercises the full production PcbLib and SchLib plus one isolated
changed apply; deeper property matrices can grow as future projects encounter
new native state.
