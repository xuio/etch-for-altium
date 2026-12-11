# When a new Altium version comes out (maintainers)

What etch does by itself on a new Altium release, what a maintainer checks, what may need changing, and how
to publish the result. Users only need [COMPATIBILITY.md](COMPATIBILITY.md) and
[INSTALL.md](INSTALL.md#after-an-altium-update).

## What happens automatically

Nothing needs a rebuild. On a user's machine:

- **Surface probe.** Each plugin and worker build embeds a manifest of the Altium API items every action uses
  (`Etch.AltiumSurface.json.gz`, see [MANAGED-API.md](MANAGED-API.md#altium-surface-manifest)). When Altium loads
  the plugin, and after each worker reload, the plugin checks that manifest against the running Altium in
  well under a second.
- **Hidden actions.** An action whose API is gone is marked `unavailable-altium-incompatible` in
  `GET /v1/capabilities` and answers 409 `ALTIUM_SURFACE_INCOMPATIBLE` with the reasons. Every other action
  keeps working. An action that uses reflection, native bindings or an external process is
  `compatible-unverified`, never hidden.
- **Host floor.** If an item the plugin needs just to load is gone (an Altium base class member, or a member
  added to an Altium interface etch implements), the plugin serves only `/v1/health`, `/v1/ready`,
  `/v1/altium-compat` and `/v1/openapi.json`, and answers everything else with 409 `ALTIUM_HOST_INCOMPATIBLE`.
  That needs a new etch release.
- **Writes wait.** A write in a family that no record qualifies for this exact Altium build (version and
  module hashes) answers 409 `ALTIUM_FAMILY_UNQUALIFIED` with a one-line hint. Reads are never blocked.
- **One notice.** The first time Altium starts on such a build, the plugin writes one `[Warning]` line to
  Altium's Messages panel and the etch panel, with the probe counts and the three ways to qualify. It never
  opens a dialog and never runs the check itself.

## What to check

Use a test Windows machine with the new Altium, not a machine with real designs on it.

1. **Before installing anything**, check the release manifest offline against the new Altium's `System`
   folder:

   ```sh
   dotnet run --project native/managed-plugin/tools/AltiumSurface -c Release -- check \
     --manifest Etch.AltiumSurface.json --altium-system "<new Altium>\System"
   ```

   It lists the actions the new Altium would hide and why (`member-missing`, `signature-changed`,
   `enum-member-missing`, `const-changed`, `iid-changed`, `type-missing`).
2. **Install** the new Altium and the current etch release (installer or `etch setup --plugin-zip`). Setup
   prints a note that the Altium differs from the build's Altium; that is expected.
3. **Start Altium and watch it come up.** It must start without an error dialog, and the Messages panel must
   show the one etch notice. The plugin registers Altium's notification handler late-bound at DISPID 266, after
   the first UI ticks. A handler Altium cannot dispatch to aborts Altium's startup, so if Altium fails to
   start with etch installed, look at `AltiumNotifications.cs` first. Save a document and check that export on
   save still fires (`GET /v1/notifications`, the etch panel's documents list).
4. **`etch doctor`.** The `altium` row shows the probe counts and the write qualification, for example
   `Altium <version>: API surface compatible for 285/285 actions; writes qualified for 0/26 families`. "API surface
   compatible" is a static check (names, types, enum members, constructors). It says nothing about behaviour: a
   route can break on a build whose surface matches. Only the write qualification after it is behavioural. A
   qualification that rests on smoke cases alone (a self test or list entry from before the route cases) is
   labelled `surface + smoke only`. A `warn` that the plugin
   is too old for the compatibility check means the install did not take.
5. **Probe results.** `GET /v1/altium-compat` (or `etch upgrade status` for the families) lists compatible,
   unverified and incompatible actions with reasons. Any incompatible action is a finding: see the next section.
6. **`etch upgrade check`.** The self test runs one verified smoke write case per family, then one route case per
   distinct native write route of that family (`etch_upgrade_families.ROUTES`), on throwaway copies of bundled
   fixtures. It takes a few minutes. A family is `passed` only when its smoke case **and every one of its route
   cases** passed. One failed route fails the family. One skipped route leaves it `skipped`, so the family is not
   qualified: for example a route that has no self test yet, a route input that is not configured, or a route
   action that the build hides. Each family ends `passed`, `failed(reason)`, `skipped(reason)` or
   `not-self-testable`. The receipt lists every route under `routes`. Rerun one family with `--family F`. Keep the
   receipt (`selftest-receipt.json`); the maintainer list needs its sha256.

   | Route | Family | Self test |
   |---|---|---|
   | `outjob-run` | output | the self test makes an OutJob (`outjob.outputs.apply`: Gerber + NC drill in `Fabrication`, pick and place in `AssemblyData`; a second apply must write nothing), then `outjob.run` of both containers |
   | `board-step` | import-export | the self test makes an OutJob with a STEP output (`outjob.outputs.apply`), then board STEP through it (`pcb.mcad.export_step`), file read back as STEP |
   | `rules-import` | pcb | `pcb.rules.import` (add-replace) of the site `.RUL` file (route input `rules`) or, without one, of the staged board's own rules exported by `pcb.rules.export` (Altium's Rules Editor export); the rule names must read back unchanged |
   | `routing-topology` | routing | managed track created, read back, deleted, absence read back |
   | `xsignals` | routing | xSignals C1 -> U1 (`pcb.xsignals.apply`, `between_components`) planned, applied, re-plan after save/reopen must be `noop`, then deleted again (`present: false`) with an empty re-plan |
   | `fanout` | routing | `pcb.routing.fanout.apply` must refuse with `FANOUT_APPLY_NO_COPPER` and leave the board byte-unchanged (the apply is disabled until it makes copper live); the route fails once the apply is enabled |
   | `snippet` | project | a snippet of C1 made from the staged sheet (`design.snippet.create.apply`, source byte-unchanged, a second create must refuse `SNIPPET_EXISTS`), then placed into the sheet with `designators: reset` (`design.snippet.place.apply`); re-plan after save/reopen must be `noop` |
   | `silkscreen` | routing | designators auto-positioned (`pcb.silkscreen.apply`); the re-plan after save/reopen (`pcb.silkscreen.plan`) must read the new positions back |
   | `unions` | routing | a native simple union of two free tracks (`pcb.unions.create`); the union must read back as persisted |
   | `stitching` | routing | none yet: via stitching works live since 1.8.2 (the host dialog policy acknowledges the Information box of Altium's stitching fill on 26.12), but there is no self-test runner |
   | `eco` | pcb | ECO schematic -> PCB on the staged copy (`pcb.eco_from_schematic`, self-test canary exemption) must converge; a second `pcb.eco.plan` must select 0 changes |
   | `design-pcb-apply` | pcb-state | none yet: needs an IR-v2 desired-bundle edit (pull, change one resource, re-hash the manifest); the self-test canary exemption is in place, the family is hand-proven |
   | `schematic-apply` | schematic | net label created (`schematic.apply`), read back (`schematic.inspect`), deleted, absence read back |
   | `library-apply` | library | footprint created (`library.apply`), read back (`library.inspect`), deleted, absence read back |
   | `harness` | harness-multiboard | harness connector created (`harness.apply`), read back (`schematic.inspect`), deleted, absence read back |
   | `multiboard-system` | harness-multiboard | two child projects (`multiboard.project.create`), a system diagram plan with 2 module changes and no conflict, apply creates both modules, the re-plan must be empty |
   | `draftsman` | draftsman | expected-blocked: Draftsman's "Updating Board Information" progress window fails the job host-side, so the route is skipped and the family stays hand-proven |

   This table must list exactly the routes of `etch_upgrade_families.ROUTES` (a test compares them). The self
   test never runs scripts: `system.script.apply` always needs a sealed approval, so it has no route; the `system`
   family's script route is hand-proven (step 5 of the list section below).

   The OutJob routes need no site file. The rules-import route takes `ETCH_CANARY_RULES` (or `upgrade_canary.rules`
   in the etch config) when set; otherwise it exports the staged board's rules. A named instance stages under `C:\Etch\canaries\instances\<id>`. When the
   instance's `allowedRoots` miss that folder, the check stops before staging and names the fix:
   `etch --instance <id> setup --add-root C:\Etch\canaries\instances\<id>`.
   `windows/configure-managed-http-listener.ps1` now adds that folder for a named instance.
7. **Families the self test cannot cover.** Check them by hand on scratch copies, then record the result with
   `etch upgrade qualify --manual --family <family> --reason "..."`:

   | Family | Why it is not self-tested | Check by hand |
   |---|---|---|
   | draftsman | its writers are only in the release build | `design.draftsman.drawing.plan`, `.apply` and `.export` of a single-sheet assembly and fabrication drawing of a sample board (limits below) |
   | project-state | writes need an approval; the self test never makes approvals | plan, approve and apply a small project-state change |
   | variant-bom | `design.variant.apply` needs an approval | apply a variant and an ActiveBOM change through approved plans |
   | state | needs an approved schema-migration plan on a stored IR | run one approved migration on a copy |

8. **Render and DRC spot checks.** On the NodeMCU sample: `etch render` of a schematic sheet, the PCB in 2D
   and 3D, and a footprint; `etch check --drc`; `etch render --drc`. Compare each with what Altium shows.
   Colours come from Altium's own view configuration, so they should match Altium exactly.
9. **Dialogs.** Run `etch selftest` and the daily commands you use most. A new or changed Altium dialog that no
   policy matches stops the job and leaves a receipt, and a denied dialog (sign-in, account and the like) is
   closed. See "Governed unsolicited blocking dialogs" in [MANAGED-API.md](MANAGED-API.md).
10. **Native entry points.** Some actions call Altium's native code through bindings that are pinned to exact
    Altium builds (`config/native-bindings.json`; the release build has more of the same kind).
    `system.native_bindings.status` reports which ones fit the running Altium. They are not in the surface
    manifest, so a new Altium build always needs new entries before those operations work again (next section).

## What may need changing

- **A renamed or removed member** (`member-missing`, `signature-changed`, `type-missing`, `iid-changed`). Change
  the code so it works on both the oldest supported Altium and the new one, for example by looking the member
  up by name and naming it with `[AltiumSurface("Type", "Member")]`; or raise the oldest supported version
  (below). The manifest is regenerated by every build.
- **A member added to an Altium interface etch implements** (`interface-member-added`). The CLR refuses the
  plugin's type, so this is a host-floor failure and needs an etch release.
- **Renumbered enums.** Nothing to do: etch looks every Altium enum member up by name at run time, and files
  carry the member name (`layer_kind`, `object_kind`). A removed or renamed member shows up as
  `enum-member-missing`.
- **New dialogs.** Add the dialog's structural identity to `config/dialog-structural-identities.json` and a
  policy to `config/dialog-policy-registry.json`. Policies need an operator approval record; never learn them
  from a live window.
- **Native bindings.** `scripts/native_binding_upgrade.py --bindings config/native-bindings.json --altium-root
  <new Altium> --altium-version <version> --output <proposal.json>` proposes entries and an impact report. It
  never edits the table. Add an entry only after a live run and a known-answer check pass on that build.
- **.NET runtime.** The plugin targets .NET 8 x64 and runs on the runtime Altium ships (Altium 26.12 ships
  .NET 10 assemblies). Keep compiling against the oldest supported Altium: a build against a newer Altium's
  `System` folder can reference assemblies the older Altium lacks. If Altium drops a runtime API etch uses, the
  plugin fails to load on that Altium, and that needs an etch release.
- **Self-test cases.** The cases are in `src/etch_for_altium/etch_upgrade_families.py` (`CASES`). A case whose
  parameters the new Altium no longer accepts fails only its own family. Every family with writes needs a case
  or a reason in `NOT_SELF_TESTABLE`; a test checks this.
- **Upgrade-gate baseline.** After any plugin change, refresh `config/upgrade-gate-baseline.json` from the new
  build ([RELEASING.md](RELEASING.md), step 2).

## Raising the oldest supported version

Do this when etch must use an API the oldest supported Altium lacks, or when that Altium is dropped.

1. Set `ALTIUM_COMPILE_TARGET` in `src/etch_for_altium/etch_product.py` and `$CompileTarget` in
   `windows/build-plugin.ps1` to the new version. A test checks that the two agree. `scripts/stamp_release_pin.py`
   reads the value from `etch_product.py` and refuses a zip compiled against anything else.
2. Make a reference set for it on the build machine: a folder with that Altium's `X2.EXE` and `System` folder,
   by default `C:\Etch\altium-refs\<version>`, passed as `-AltiumRefs` (or `ETCH_ALTIUM_REFS`). Never commit it.
   Copy `Extensions\Draftsman\Altium.Designer.PcbDrawing.dll` into the new set as well. When you move the Draftsman
   pin to another Altium, update `ALTIUM_DRAFTSMAN_REFERENCE` and `ALTIUM_DRAFTSMAN_SHA256` in `etch_product.py` and
   `$DraftsmanTarget` / `$DraftsmanSha256` in `windows/build-plugin.ps1` together (a test checks that they agree).
3. Search the tests for the old version string and update the ones that mean "the build target". Some only use
   it as fixture data.
4. Update [COMPATIBILITY.md](COMPATIBILITY.md), [BUILDING.md](../BUILDING.md) and [RELEASING.md](RELEASING.md),
   and add a CHANGELOG line.

## Publishing a maintainer-list entry

The maintainer list (`etch-altium-compat.json`, schema `org.etch.altium-compat` version 1) tells installed etch
versions which Altium builds are known good, so their users need not run the self test.

1. Build the list with `scripts/make_altium_compat_list.py`, one entry per Altium build:

   ```sh
   python scripts/make_altium_compat_list.py --etch-version 1.8.0 \
     --surface-manifest <the build's Etch.Worker/bin/Release/net8.0-windows/Etch.AltiumSurface.json> \
     --receipt selftest-receipt.json \
     --manual 26.10.1.5 <Altium 26.10.1.5 System folder> library,pcb \
     --previous <last published etch-altium-compat.json> --out etch-altium-compat.json
   ```

   `--receipt` takes the Altium version, module hashes, passed families and receipt sha256 from a self-test
   receipt. The surface is the **worker's** manifest: the plugin reports the worker build's surface, and a list made
   from the plugin project's manifest (a different file) applies to no build. `--manual VERSION SYSTEM_DIR FAMILIES` hashes the modules in
   that Altium `System` folder for families you checked by hand (`selftest_receipt_sha256` is null). `--surface-sha256 <sha>` (from
   `GET /v1/altium-compat`) can stand in for `--surface-manifest`. With `--previous` the serial is one above the
   last list and that list's entries for other etch versions or builds are kept (`--no-carry` drops them). The
   script parses the result with etch's own list parser and checks that every entry applies to its build. The
   document it writes has this shape:

   ```json
   {"schema": "org.etch.altium-compat", "version": 1, "serial": 2, "issued_utc": "2026-12-05T00:00:00Z",
    "entries": [{"etch_version": "1.8.0", "altium_version": "<version>",
                 "altium_modules_sha256": {"<module>": "<sha256>"},
                 "etch_surface_sha256": "<surface sha256>",
                 "families": ["library", "pcb"],
                 "selftest_receipt_sha256": "<receipt sha256>"}]}
   ```

   The module hashes come from the self-test receipt (`altium`) or the `System` folder, the surface hash from `GET /v1/altium-compat`
   of the released build. List only families that passed the self test or that you checked by hand. An entry
   covers exactly one Altium build: the module hashes must match in full. A receipt with
   `qualification_basis: routes` gives its entry `"basis": "routes"`. Entries without it (every entry made for
   etch 1.8.0) are shown as `surface + smoke only`. The field is optional and old etch versions ignore it.
2. Make sure `serial` is above the last published list (`--previous` does it). Installed etch refuses a list
   with a lower serial.
3. The owner signs it on the machine that holds the update key:
   `scripts/sign-altium-compat-list.sh <private key> etch-altium-compat.json`. It writes the `.sig` (one base64
   line) and checks it with etch's own verifier.
4. Ship both files twice: as assets on the newest release (`etch update check` fetches them from there), and
   as the bundled copy `config/etch-altium-compat.json` + `.sig` in the next etch build (see "Known-good Altium
   list" in [RELEASING.md](RELEASING.md)).

### Release run for the route-based list (integrator, on the VM)

What the integrator runs at release to re-sign a list whose families mean "smoke case and every write route
passed". Everything here runs on the Altium machine.

1. Deploy the release build to the default instance of the 26.12.2.9 VM.
2. Optional: `ETCH_CANARY_RULES` = an Altium-exported `.RUL` file for the rules-import route (without it the route
   exports the staged board's rules). The OutJob routes make their own OutJobs. Use the four extended-canary inputs (`ETCH_CANARY_SCHLIB`, `_PCBLIB`, `_OUTJOB`, `_STEP`).
3. `etch upgrade check --json > upgrade-check.json`. Keep `selftest-receipt.json` from the evidence folder it
   names. The receipt must say `"qualification_basis": "routes"`.
4. Read `routes` in the receipt. Every route with a runner must be `passed`. A `failed` route means the route
   is broken on this build: its family leaves the list, and the failure is a release finding. Routes without a
   runner are `skipped`, and their families are not in the receipt's passed set.
5. Families with a route that has no runner yet (pcb-state: `design-pcb-apply`; routing: `stitching`) or an
   expected-blocked route (draftsman) go on the list only through a `--manual` entry for the same build. Before you
   add one, prove each such route by hand on scratch copies (`design.pcb.apply` of an approved plan, via stitching
   apply, the Draftsman drawing routes). Never list a family by hand without that proof.
   harness-multiboard, variant-bom, multiboard, project-state, draftsman, operations, schematic-state, state, connectivity, pcb-state and system are standing hand-proven families: after their hand check
   on the release build, pass `--proven` with the proven ones (for example `--proven harness-multiboard,draftsman`) to `make_altium_compat_list.py` (step 6). The entry then records the
   proven routes and the documented limits under `hand_proven` (`etch_upgrade_families.MAINTAINER_PROVEN`). Draftsman
   limits: a new fabrication view draws only the board outline; Altium prints the drill table's Plated column with
   fixed Russian yes/no words; an added sheet keeps Altium's Add Sheet size (A4 landscape) unless the page names a
   `sheet_template`. harness-multiboard: proven on 26.12.2.9 for `harness.document.inspect` and
   `harness.document.create` only; the multiboard writes (`harness.apply`, `multiboard.apply`,
   `multiboard.assembly.apply`) are not covered, and the self test covers the family only when multi-board writes are on.
   variant-bom: `design.variant.pull`, `bom.activebom.apply` and `design.variant.apply` (an approved plan), each with
   read back and a byte-exact rollback on scratch copies. multiboard: reads only (`multiboard.native_types`).
   project-state: `project.options.pull` only; `project.options.apply` is not exercised.
   connectivity has no write action (proof: a live `pcb.eco.describe` on a board copy); pcb-state has no self-test
   runner for `design.pcb.apply` (proof: a live pull, plan and apply on a scratch board copy).
   system: the self test covers its smoke write but never runs scripts. `system.script.apply` always needs a sealed
   approval and an allowlisted script, so the proof is a live `system.script.plan`, approval and apply on the
   release build. Record that job id in `MAINTAINER_PROVEN["system"]["proof_job"]`; `--proven system` is refused
   while the field is empty, and the entry carries the id under `hand_proven.system.proof_job`.
6. `python scripts/make_altium_compat_list.py --etch-version <v> --surface-manifest <worker manifest>
   --receipt selftest-receipt.json --previous <last list> --out etch-altium-compat.json`. Check that the new entry
   has `"basis": "routes"`, then sign and ship it as above.

### The 26.10.1.5 entry

The etch 1.8.0 list has a second entry, for Altium 26.10.1.5. It is **carried over, with no receipt**
(`selftest_receipt_sha256` is null): no self test backs it on that build. It stays in the signed list until the
next release decides on 26.10 support. Read it as a hand qualification of 17 families, not as a self-test result.

## Signed binding updates

Some advanced actions depend on build-specific data that the plugin needs for each Altium build. On a build that
etch's own table does not list, the plugin works in this order and reports the result per operation in
`etch doctor` (row `native_bindings`) and in `GET /v1/altium-compat` (`native_bindings`):

1. Operations that Altium exposes by name (exports, IDispatch members, .NET methods) resolve automatically when the
   running Altium has exactly the declared name and signature (and DispId or interface IID where recorded).
2. Where the plugin can determine build-specific data itself and prove it, it caches the result for exactly that
   build (all module hashes). Such an entry stays off until a self test on a throwaway canary document passed with
   it on that build (`etch upgrade check`); a failed or interrupted run turns it off for the build.
3. Everything else comes from a **signed binding update**: `etch-native-bindings.json` + `.sig`, attached to the
   newest release like the known-good list. `etch update check` fetches it, checks the GitHub digest and the
   Ed25519 signature (the update key) and keeps the highest serial; `etch upgrade status`, `etch upgrade check` and
   `etch doctor` hand it to the plugin, which verifies the signature again with the key it ships. Offline:
   `etch update bindings <file>` (the `.sig` next to it).
4. Anything still unresolved stays off with the usual "not declared for this Altium build" error; all other
   actions keep working.

Rules the plugin enforces for an update (schema `org.etch.altium-native-bindings.update`, version 1): an entry
applies only when every module hash listed for its build equals the running Altium; it may only supply data for an
operation etch already knows, of the build-specific class, with the same module, classification and fields; it never
adds operations or code. A serial not higher than the installed one is ignored, and the table built into etch always
wins for the builds it lists.

Publishing one: the maintainer produces the document (one file may carry several builds; raise `serial` every
time), proves it on that Altium, signs it with `scripts/sign-native-bindings.sh <private key>
etch-native-bindings.json` and attaches both files to the newest release. No new etch release is needed.

## Updating COMPATIBILITY.md

Add a row for the new Altium version with what was actually tested: the self-test result, the hand-checked
families and whether it is in the maintainer list. Move a version to "not supported" when the oldest supported
version is raised past it. Keep the table to versions and their status.
