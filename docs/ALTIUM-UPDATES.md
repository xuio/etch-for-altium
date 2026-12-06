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
   `Altium <version>: 285/285 actions compatible; writes qualified for 0/26 families`. A `warn` that the plugin
   is too old for the compatibility check means the install did not take.
5. **Probe results.** `GET /v1/altium-compat` (or `etch upgrade status` for the families) lists compatible,
   unverified and incompatible actions with reasons. Any incompatible action is a finding: see the next section.
6. **`etch upgrade check`.** The self test runs one verified write case per family with writes on throwaway
   copies of bundled fixtures and takes a few minutes. Each family ends `passed`, `failed(reason)`,
   `skipped(reason)` or `not-self-testable`. Rerun one family with `--family F`. Keep the receipt
   (`selftest-receipt.json`); the maintainer list needs its sha256.
7. **Families the self test cannot cover.** Check them by hand on scratch copies, then record the result with
   `etch upgrade qualify --manual --family <family> --reason "..."`:

   | Family | Why it is not self-tested | Check by hand |
   |---|---|---|
   | draftsman | its writers are only in the release build | update a Draftsman document from a sample board |
   | harness-multiboard | needs multi-board and harness templates | open a sample multi-board project and run its writes |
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
   covers exactly one Altium build: the module hashes must match in full.
2. Make sure `serial` is above the last published list (`--previous` does it). Installed etch refuses a list
   with a lower serial.
3. The owner signs it on the machine that holds the update key:
   `scripts/sign-altium-compat-list.sh <private key> etch-altium-compat.json`. It writes the `.sig` (one base64
   line) and checks it with etch's own verifier.
4. Ship both files twice: as assets on the newest release (`etch update check` fetches them from there), and
   as the bundled copy `config/etch-altium-compat.json` + `.sig` in the next etch build (see "Known-good Altium
   list" in [RELEASING.md](RELEASING.md)).

## Updating COMPATIBILITY.md

Add a row for the new Altium version with what was actually tested: the self-test result, the hand-checked
families and whether it is in the maintainer list. Move a version to "not supported" when the oldest supported
version is raised past it. Keep the table to versions and their status.
