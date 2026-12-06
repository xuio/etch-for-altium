# Managed Altium extension

This clean-room extension loads as an out-of-tree C# server
without the closed-beta Altium SDK installer. It compiles only against the
managed ABI assemblies already installed with Altium and uses the conventional
DLL/INS/RCS extension loader.

The extension hosts the typed HTTP job API documented in
`../../docs/MANAGED-API.md`. Altium calls are executed only by the UI-thread
dispatcher; HTTP threads never touch native document objects.

Action implementations are compiled into
`Etch.Worker.dll` and loaded from a shadow copy in a
collectible `AssemblyLoadContext`. After the initial host installation, iterate
without restarting Altium:

```powershell
& <etch checkout>\windows\deploy-managed-worker.ps1
```

The deploy command builds, atomically stages, hash-binds, validates, and
activates the new generation without changing the X2 PID.
`system.worker.status` and `system.worker.reload` expose the same lifecycle
through the authenticated API. Reload fails closed while an asynchronous native
operation is active. AD26 retains contexts that resolve its SDK types, so the
host counts them and allows at most eight retired generations before returning
`WORKER_RESTART_REQUIRED`; a restart resets that budget. Pure non-SDK contexts
are collected and their shadow directories are removed. Hot reload needs
`developmentWorkerReload: true` in `server.json` (`etch dev install` sets it);
otherwise it returns `WORKER_RELOAD_DISABLED` and only the first load at plugin
start happens.

## Offline build and test

Transfer a SHA-512-verified portable Microsoft .NET 8 x64 SDK to
`C:\Etch\toolchains\dotnet-8.0.424`. The guest does not need
internet access. Then, with Altium closed:

```powershell
& <etch checkout>\windows\build-plugin.ps1
& <etch checkout>\windows\install-plugin.ps1
& <etch checkout>\windows\start-managed-altium.ps1 -ForceClose
```

Then check the authenticated API from the client with `etch doctor` and
`etch status`. After a worker change, `etch dev reload` exercises hot reload
(see above).

The managed launcher accepts readiness only when the interactive X2 PID, load
marker, listener marker and in-process HTTP health PID all match. A session-0
or windowless process is diagnostic failure, not a successful start.

`run-managed-plugin-install.ps1 -ForceClose` stops the managed launch task
before terminating X2, preventing the scheduled task from respawning Altium
between the process check and DLL replacement.

The installer modifies only its own extension directory and one registry item.
It creates a timestamped registry backup before every mutation. The uninstaller
removes the item by HRID and preserves another rollback backup; it does not
restore a stale whole-registry snapshot over unrelated later changes.

## Compatibility guard

`AbiInspector` reads PE/CLR metadata without loading Altium's mixed-mode
assemblies. Save its hashes and type signatures per supported Altium release.
Build and startup must fail closed if those fingerprints are not approved.

## Production boundary

The authenticated HTTP host never invokes Altium objects from worker threads. A
bounded queue serializes allowlisted actions on the UI dispatcher. IPC
generation, native library rendering and promoted inspection/writer handlers
are managed-only. IPC generation enables and reads back Altium's native
**Produce 3D/STEP model** and **Generate STEP Model Preview** controls by
default; callers opt out only with `no_3d_model=true`.

The IPC density contract is the installed-template contract: `M` selects Most
(Level A), `N` selects Nominal (Level B), and `L` selects Least (Level C).
`N` (Nominal, general purpose) is the automation default; ask for `L` or `M` explicitly. A blank
density is rejected whenever the installed template exposes that field.
Single-wizard generation records and verifies every nonblank package input by
visible named-control readback or an explicit native-derived/tied invariant;
control collisions, missing controls, and unreadable values are hard failures.
Package selection uses stable native tree identities and logical navigation,
not screen coordinates. Installed batch-template
families absent from Altium's single wizard are reported as unsupported and
produce no output; the extension does not replace them with a custom generator.

Component metadata templates and library-IR migrations also run inside the
authenticated extension. They use only allowlisted local paths, pin every
inheritance edge and plan input by SHA-256, require the approved plan hash at
apply, preserve explicit JSON nulls, and publish canonical Component/Symbol/
Release IR with backup, rollback and reopen validation. They never substitute
for native SchLib/PcbLib geometry mutation.

Productive `auto` generation uses Altium's registered native batch generator
for 36 installed template families. `Chip Array` falls back to Altium's native
single-footprint wizard because AD26 rejects its batch workbook token. AD26
also rejects its exact installed `SOF` workbook and exposes no SOF node in the
single wizard, so SOF fails explicitly without output. These are capability
facts returned by `ipc_footprint.options`, not silent omissions. Native 3D is
enabled by default. Seven legacy THT families create embedded Altium component
bodies but no separate STEP file; that distinction is reported separately.

The batch dialog uses a validated control profile loaded at the beginning of
every session, so control-ID corrections do not require an Altium restart.
The direct session-cancel endpoint remains responsive while the main dispatcher
is leased by the wizard. `start-managed-altium.ps1` launches Altium directly;
extension registration loads the automation host without a bootstrap document.

Promoted action payloads are closed schemas: unknown fields, blank list items,
duplicate targets, and fields that do not apply to the chosen document or
primitive type fail rather than being ignored. Mutations resolve the requested
native document by path instead of trusting whichever document is current.
`pcb.initialize` cleans a native PcbDoc template before applying a new outline;
`pcb.board_shape.apply` rejects existing content outside the new outline unless
the caller explicitly opts out of that safety check.

Native screenshots preserve the source viewport aspect ratio and letterbox to
the requested output size. Cache keys include the executing module identity so
a rebuilt renderer cannot reuse stale evidence.

Native PCB layers at the primitive boundary use AD26's zero-based `TV6_Layer`
values. `TLayerConstant` is one-based and must not be passed to
`IPCB_Primitive.SetState_Layer`; close/reopen canaries assert Top Overlay,
Multi-Layer, pad rotation, text position/rotation and fill rotation explicitly.

AD26 PcbLib factory pads do not persist nonzero manual paste/solder expansion
values through `IPCB_Primitive2`, even though the same interface reads those
values from existing libraries. Writers reject that mismatch and roll back.
Direct PTH generation uses Multi-Layer pads with rule mode and verifies paste
behavior in native Altium layer renders.

`library.plan` and `library.apply` also support SchLib symbols. The promoted
writer is component-owned by library reference and supports multipart pin/body
geometry plus hidden parameters. AD26 regenerates pin UniqueIDs during
component attachment; reconcile pins by `(part, display mode, designator)` and
use returned native IDs. Graphic primitive UniqueIDs survive close/reopen.

AD26 schematic polygon and wire vertices are 1-based. Index zero returns
sentinel geometry and must never be written or inspected. PcbLib fills persist
their corners rather than an independently writable center; inspection derives
the geometric center from those corners and reports the native anchor
separately. Native dimensions use the runtime `EDP.Utils` coordinate scale,
with widened arithmetic and explicit signed-range checks.

Job retention is bounded by count and serialized result bytes. Full native
inspections in `bulk.execute` require an allowlisted `artifact_path`, preventing
large primitive graphs from accumulating in Altium's managed heap.
