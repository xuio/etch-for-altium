# Altium versions

Which Altium Designer versions etch 1.8 is tested with.

| Altium Designer | Status |
|---|---|
| 26.12.2.9 | Supported. The self test passes; 13 families are qualified for writes on the route basis; listed in the maintainer list. |
| 26.10.1.5 | Not supported from etch 1.8.1 on (`etch setup` refuses it, `etch doctor` fails). etch 1.8.0 runs on it. |
| 26.8.1.31 | Worked with earlier etch versions. Not tested with etch 1.8 and not supported. |

- **Windows:** Windows 10 or 11, x64, where Altium Designer runs. The etch client also runs on macOS and Linux
  and drives Altium on the Windows PC in remote mode.
- **Minimum version:** Altium 26.12. On an older Altium, `etch setup` stops with `ALTIUM_UNSUPPORTED`, `etch doctor`
  fails its `altium` row, and no qualification is recorded.
- **One build for every supported version.** The plugin is a .NET 8 x64 assembly. Each release is compiled against
  one pinned set of Altium reference assemblies, and that one build runs on 26.12 and every newer Altium. You never
  rebuild etch for an Altium update.

## Newer Altium

An Altium release newer than the table usually works without an etch update:

- **etch checks Altium's API when Altium loads the plugin.** It compares each etch action with the classes,
  members and enum names it finds in the running Altium. Only an action whose API is really gone is hidden
  (`ALTIUM_SURFACE_INCOMPATIBLE`); everything else, reads included, keeps working.
- **Writes wait for a check.** On an Altium build that nothing has qualified yet, a change answers
  `ALTIUM_FAMILY_UNQUALIFIED` with a one-line hint. Altium's Messages panel and the etch panel say so once.
- **Qualify the build in one of three ways:**
  1. `etch upgrade check`: the self test. It runs on throwaway copies of bundled fixtures, never on your
     documents, and qualifies every family that passes.
  2. `etch upgrade qualify --manual --family <family> --reason "..."`: your own decision, for example after you
     tried the family by hand. `--revoke` takes it back; its dry run lists an `id` per record, and
     `--record <id>` (repeatable; a recorded-at value also works) removes only the named records.
  3. The maintainer list: a signed list of known-good Altium builds. `etch update check` fetches the newest
     one.

`etch doctor` and `etch upgrade status` show where you stand. If this etch cannot run on a new Altium at all, the
plugin says "update etch" and serves only its health and compatibility routes.

Details: [INSTALL.md](INSTALL.md#after-an-altium-update). What maintainers check and change for a new Altium
release: [ALTIUM-UPDATES.md](ALTIUM-UPDATES.md).

## Known issues

- **IPC-2581 on Altium 26.12.** The IPC2581 extension installed with Altium 26.12.2.9 calls an API member that
  26.12 no longer has (`IPCB_CustomShapeDonutParameters.GetSatete_OuterDiameter`), so Altium's own IPC-2581
  exporter cannot run. `etch outputs` (and every OutJob run etch drives) then skips the IPC-2581 output, writes the
  rest of the container, and reports a loud `IPC2581_EXPORTER_BROKEN` warning with the extension's path and file
  date. `etch outputs --strict-outputs` (plugin parameter `strict_outputs`) fails instead. etch decides this from the
  exporter's own failure, not from the Altium version, so IPC-2581 comes back by itself once Altium ships a working
  extension. The Fabrication OutJob that `etch outputs --package fab|manufacturing` makes keeps IPC-2581 in its own
  `IPC2581` container, so the skip never touches the Gerber, drill and ODB++ outputs.
- **CAM structure inspection per CAM viewer build.** `cam.verify.inspect` and `cam.verify.capture` are bound to the
  CAM viewer builds they were verified on (Altium 26.10.1.5 and 26.12.2.9) and answer `CAM_NATIVE_ABI_UNVERIFIED`
  (412, listing the bound builds) on any other build. Check a fab package on such a build with
  `etch cam compare <PcbDoc> --fab <folder>` (netlist compare of the copper Gerbers and NC drill against the board's
  pads), which does not depend on the CAM viewer.
- **Via stitching Information box.** While `pcb.stitching.apply` fills the stitching vias, Altium shows a one-button
  "Information" box. etch closes it and reports `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED`, although the vias are
  placed and saved. Confirm with `pcb.stitching.inspect`. The self test lists the stitching route as pending.
- **Draftsman board views.** Adding a board view (assembly or drill view cloned from a template) opens Draftsman's
  "Updating Board Information" progress window. etch closes it and reports `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED`,
  although the view is saved. Check the document in Altium, or leave board views out for now.
- **Source builds and via-mask seeds.** Fixed after 1.8.1: the via state that needed a seed library (paste off,
  solder mask manual 2.5 mil, tented top and bottom) is made in memory, so a plugin built from a source checkout
  runs those `library.apply` steps too. With 1.8.1 and older source builds they fail with
  `PROVIDER_VIA_SEED_RESOURCE_MISSING`; release zips are not affected. Since then no seed library is built in at
  all: an Altium that refuses the in-memory seed answers `PROVIDER_VIA_SEED_SYNTHESIS_FAILED`.
