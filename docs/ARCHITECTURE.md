# Architecture and invariants

```text
Mac or Windows client -- authenticated HTTP/TLS --> plugin in X2.exe
                                                        |
                                             bounded durable job queue
                                                        |
                                               serialized UI dispatcher
                                                        v
                       Altium PCB/Sch servers, IWorkspace/IProject, native editors
```

The same plugin and client work on one Windows machine or across two machines (remote mode); only
the bind/listen address changes. HTTP
polling and artifact downloads may be concurrent, while all Altium API work is
serialized because the editor is one interactive state machine.

## Invariants

1. Every input/output path resolves under an allowlisted root.
2. Shared-folder sources are staged on local NTFS before any future mutation.
3. No mutation is publishable without native save, close, reopen and exact
   enumeration for every primitive family, package checks, native render
   regression and a fresh IntLib compile.
4. PcbLib/SchLib screenshots are captured from the exact native library editor.
5. Direction and fit use Altium processes; the projection exception must be
   name-resolved, state-verified and closed before capture.
6. Altium enumeration, compile results, editor pixels and fresh output files
   outrank external binary parsing or reconstructed geometry.
7. Each output belongs to a durable job and carries source/output hashes plus a
   native worker session identifier where applicable.
8. Restartable renders and read-only library extraction resume only when request
   signature and source SHA-256 match. Other interrupted work fails with
   `CONTROLLER_RESTARTED`.
9. Unsupported primitives, layers, parameters and generic commands fail closed.
10. The service never exposes shell/process/script execution to remote clients. The one exception is `system.script.apply`: a script runs only when its SHA-256 is on the host script allowlist (instance root, not the repository), under a sealed single-use approval of the exact plan (effect destructive, a user step in restricted mode); the receipt keeps the script hash, entry procedure and the open-document before/after diff. Arbitrary scripts never run.
11. Desired-state apply is a three-way operation. Native objects not explicitly
    owned are preserved, simultaneous manual/desired edits conflict, deletion is
    protected by default, and the plan is bound to desired/native hashes.
12. A resource-family writer not present in the native capability matrix emits
    a blocked plan operation; it is never treated as a no-op or partial success.
13. Multi-board schematic connectivity is explicit across board connector pins,
    mating harness contacts and conductors. Physical pin mappings and unused
    positions cannot be inferred from matching signal names.

## Adapter boundary

The public protocol is independent of UI details. The plugin owns
authentication, validation, scheduling and typed in-process Altium operations;
the portable client owns canonical IR, plans, registries and durable
artifacts. Native editor rendering is performed through Altium editor commands
and verified native state. OutJob configuration is a deterministic
client-side rewrite of existing trusted generator records; managed
OutputBatch execution remains gated until a real native template passes.

Future intermediate-format support should sit above this boundary: validate and
canonicalize a versioned ECAD IR in the portable client, import it through a supported
Altium-native writer, then use this worker as the independent compile/render/
read-back oracle.

## Optional reverse-engineered routes

Every native route is either **CORE** (public SDK interface or export, published
COM/dispatch member, exact public .NET signature, or a governed exact dialog)
or **OPTIONAL-RE** (private-member reflection, internal/concrete classes,
undeclared exports, fixed RVAs or structure layouts). This repository contains
only CORE code. OPTIONAL-RE code lives in a private overlay that is not
published; the release plugin zip is built with it, a plugin built from this
source is not.

The seam is `native/managed-plugin/src/Etch.Plugin/ReOverlay.cs`. A build picks
up an overlay only when an `etch-overlay.props` file is found above the tree
(`native/managed-plugin/src/EtchReOverlay.targets`); otherwise
`ReOverlay.Current` is null. The actions in `ReOverlay.OverlayOnlyActions` then
fail with 501 `OPTIONAL_RE_NOT_IN_BUILD` before they change anything (for
example the ECO apply action `pcb.eco_from_schematic`: a source build shows and
plans ECOs, the release plugin applies them), and the actions in
`ReOverlay.DegradedActions` take their public fallback.
[`CAPABILITY-MATRIX.md`](CAPABILITY-MATRIX.md) marks both kinds in its
*Source build* column, and `etch actions` flags them `ovl` / `ovl~`.

Dynamically resolved bindings are declared in `config/native-bindings.json`
(embedded; an overlay may add entries). The running Altium version (X2.exe file
version) selects one build entry; each operation is then bound to the exact
SHA-256 of its module (and of any `required_modules`) or a full managed
signature/DispId/IID. Nothing is guessed or scanned.
`system.native_bindings.status` reports presence without invoking anything.
After an Altium upgrade, `scripts/native_binding_upgrade.py` proposes entries
for the new installation (`--altium-version` required).

`tests/test_public_re_leak_gate.py` keeps the tree free of RE constructs: no
`[OptionalRe]` members, no non-public reflection, no internal Altium types
looked up by name, no native structure offsets or undeclared exports and no
OPTIONAL-RE native-bindings entries. Etch reflecting over its own assemblies is
allowed on lines marked `// etch-self-reflection`.

## Native footprint inspection

Potentially unsafe COM properties are never added directly to the production
inspector. The cold-process matrix opens one representative footprint, reads one
allowlisted property family, records a phase before each COM property, and kills
the Altium process at a hard deadline. Only complete probes may be
promoted. A timeout or missing representative object remains explicitly
unsupported because Altium can deadlock instead of raising an exception.

Package-aware validation consumes only promoted fields. It checks pad identity,
grid, overlap and annular ring; silk-to-copper geometry; 3D presence; and package
contracts for chip passives, QFN, BGA/WLCSP, THT, connectors and polarized radial
parts. Missing primitive families fail a complete release.
