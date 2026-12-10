# Creating a component library with etch

This guide walks through one part, from datasheet to a footprint with a placed 3D model and a
schematic symbol. Every step works by hand, and every step is also reachable over MCP: pull, apply,
render and status are direct tools, while footprint generation (`ipc`) and the 3D alignment step
(`model inspect`, `model preview`, `model apply`) run through `etch_exec` (see "With an LLM" at the end). Altium does the CAD work: footprints come from its
IPC generator, pictures from its own renderer, and every write is read back from the saved file.

Commands below use a local working folder `libs/work/`. Keep libraries you publish (your
`release_paths`, [STANDALONE.md](STANDALONE.md)) separate: daily `etch apply` refuses them.

## 1. Read the datasheet

Collect the package dimensions the IPC generator needs: body length/width/height ranges, lead or
terminal dimensions, pitch, pin count, pin 1 position, and the manufacturer's 3D model (STEP) if one
exists. An LLM can extract these for you; check the numbers against the drawing before you go on.

## 2. Write an IPC batch file

etch drives Altium's IPC Compliant Footprint Generator in batch mode. The input is Altium's batch CSV
(or XLSX): row 1 names the package family and column groups, row 2 the column names, then one row per
footprint. For a chip resistor:

```text
Chip2PinSM,Package Specifications,...,Footprint Specifications
FootprintName,FootprintDescription,Lmin,Lmax,Wmin,Wmax,Tmin,Tmax,...,DensityLevel,...
```

Working examples for 38 families (BGA, QFN, SOIC, SOT23, ...) are in `fixtures/ipc/family-canaries/`;
copy the one for your family and edit the rows. `fixtures/ipc/ad26-template-schema.json` lists the
columns per family as recorded from the generator's installed templates; the columns your Altium
offers are the ones that count.

## 3. Generate the footprint

```sh
etch ipc my-parts.csv                 # -> ./etch-ipc/my-parts/<input>.PcbLib
etch ipc my-parts.csv --per-footprint # one PcbLib per footprint
etch ipc my-parts.csv --no-3d         # skip the generated 3D body
```

The generator adds a simple 3D body by default; replace it with the manufacturer STEP in step 7 when
you have one. Copy the result into `libs/work/` (or merge it into an existing working library).

## 4. Look at it

```sh
etch render libs/work/my-parts.PcbLib --only R0402 --strict   # PNGs + manifest.json in ./etch-render/my-parts/
etch model inspect libs/work/my-parts.PcbLib R0402            # pads, courtyard and 3D bodies as JSON
```

`--strict` fails (exit 3) on blank or edge-clipped captures. Check pad count and pitch, pin 1, the
courtyard, silkscreen clear of copper, and the body outline against the datasheet.

The repository also carries deeper footprint checks (courtyard encloses land and body, silk off
copper, paste split, polarity mark, model height and standoff, duplicate primitives) in
`scripts/validate-footprint-ir.py`. They read project policy files (approved footprint list,
manufacturing and stencil policy), so they suit a library repository that keeps those files; there is
no `etch` subcommand for them yet.

## 5. Make the schematic symbol

Symbols are edited as data and applied by Altium:

```sh
etch pull libs/work/my-parts.SchLib          # -> my-parts.observed.json (+ .assets/) next to the library
# a my-parts.PcbLib in the same folder pulls to the same name: give one of them --bundle my-parts.PcbLib.observed.json
# copy a similar symbol in the observed bundle, rename it, edit pins/graphics/parameters, save as desired.json
etch apply libs/work/my-parts.SchLib desired.json --dry-run   # diff + electrical-risk table only
etch apply libs/work/my-parts.SchLib desired.json             # converge, then the library is downloaded back
etch render libs/work/my-parts.SchLib --only MYPART           # check the symbol picture
```

`--only` is required when rendering a SchLib. The bundle format is `org.etch.library-bundle`
(`schemas/library-bundle.schema.json`, [LIBRARY-IR.md](LIBRARY-IR.md)).

Bundles from older etch versions are upgraded on apply: a symbol text's `font_id` 1 becomes the
`font_spec` of Altium's default font (Times New Roman 10), auto-positioned text loses its derived
`at_internal`, and pin maps are sorted. Altium keeps one designator and one Comment per symbol and no
area colour on text, so a repeated designator or Comment that matches the first copy is removed, and text
area colours become Altium's default (12632256). A parameter without a value gets the empty value,
which is what Altium reads back. etch prints one line per kind of change.

Two cases stop `etch apply` before anything is sent, because the library could never match them:
- `SCHLIB_FONT_ID_UNRESOLVED`: a text has another `font_id` and no `font_spec`. That ID depends on the old
  library's font table. Add a `font_spec` by hand, or pull the old library again with this etch.
- `SYMBOL_DUPLICATE_BUILTIN_TEXT`: a symbol has two designators or two Comment texts that differ. Keep one.

`etch pull` writes the bundle in the short form: defaults left out, one `shape` and size per pad when all
layers match, lengths with units (`"0.8mm"`), enums named as Altium shows them and `#RRGGBB` colours. It uses sorted keys,
two-space indent and LF line endings, so one change is one line of the diff: pad 1 from rectangular to
rounded is `"shape": "rectangular"` → `"shape": "rounded"`. Bundles in the long form earlier etch versions
wrote still work. Every field is listed in [LIBRARY-IR.md](LIBRARY-IR.md).

## 6. Change a footprint the same way

`etch pull` / edit / `etch apply` works for PcbLibs too (parameters, primitives, model links). Apply is
one native converge: electrical-risk rows (pin or net-relevant changes) are listed and approved for
exactly that before/after hash; conflicts and protected deletions stop with exit 3. Add
`--require-risk-approval` to make risks block instead. `etch status` shows the live sync state of the
libraries open on the host.

To edit a few parts of a large library, pull just those: `etch pull lib.PcbLib --select footprint.R0603
--select 'C*' --only r.patch.json` (MCP `etch_pull` `select=[...]`, `only=`) lists the selected resources
(address, name or glob; unique ids shortened to an unambiguous prefix) and writes them as a patch file bound
to this pull. Edit it and `etch apply lib.PcbLib r.patch.json`: the resources it does not name are taken
from the pull, so they plan as no-op, never as delete. A library or bundle changed since the pull is
refused (`PATCH_BASE_STALE`), as is a plan that touches anything the patch does not name
(`PATCH_SCOPE_VIOLATION`); pull again. The plain pull and its bundle are unchanged.

## 7. Add and align the 3D model

Put the manufacturer STEP next to the bundle as an asset (`<bundle stem>.assets/`) and reference it from
the footprint's body in the desired bundle, then `etch apply`. The models `etch pull` downloaded
(`<library>.observed.assets/`) are found without `--assets`; pass `--assets <dir>` for any other folder. Manufacturer models
take precedence over generated ones ([ECAD-IR.md](ECAD-IR.md)).

You do not type model hashes. When an asset has no `sha256`, or a `component-body` has no `model_sha256`,
`etch apply` computes them from the local file (the same STEP identity the host uses) and restamps the copy
it sends; your bundle file is not rewritten. A body takes the asset its `model_path` names, or the only
asset when there is one.

Altium re-exports an embedded STEP through its own writer, so a vendor file and Altium's copy of it have
different identities. `etch apply` handles this for you: after it uploads the assets, the host lets Altium
import and export each STEP once (`library.model.normalize`), and the copy apply sends names Altium's file
(`<identity>.step` in the host's `<library stem>.assets` folder) and its identity. A line such as
`normalized model part.stp -> Altium's copy ...` reports it; your bundle and your STEP file stay as they are.
A model that already is Altium's copy is left alone, so the next apply is a no-op.

`--no-restamp` and `--release` send the bundle as written and skip this step. With a vendor STEP that ends in
`LIBRARY_STATE_DRIFT_REMAINS` on the body; the error's `failed_observed_path` bundle names Altium's copy in the
host's `<library stem>.assets` folder, which you can use as the asset instead.

Then place the body on the pads with `etch model inspect | preview | apply`: you (or an LLM) look at
Altium's own renders of candidate poses and apply the one that fits. See
[MODEL-ALIGNMENT.md](MODEL-ALIGNMENT.md).

## 8. Publish

When the working library is done, copy it to where your projects use it. For an audited release (hash-
bound plan, review, approval and attribution ledger) use `etch release plan` / `etch release review` / `etch release approve` /
`etch release apply --plan P --approval A --attribution-ledger L`, or `etch apply --release`, which also makes
render QA findings fatal. Details in [CLI-REFERENCE.md](CLI-REFERENCE.md) ("Transaction planning and publication").

### Add the library to a project

A library that is a member of the project is a *project library*: the Components panel lists it under the
project, and compile and ECO resolve its parts. Add one (SchLib, PcbLib, IntLib, DbLib or SvnDbLib) like any
other project document:

```sh
etch call project.documents.add --params-file add-libraries.json
```

with `add-libraries.json`:

```json
{"project_path": "C:/work/board/board.PrjPcb",
 "paths": ["C:/work/board/my-parts.SchLib", "C:/work/board/my-parts.PcbLib"],
 "expected_project_sha256": "<sha256 of the .PrjPcb>"}
```

The call is hash-guarded, saves the project, reads the membership back and restores the project file on any
failure. Its result has a `libraries` block that lists the three places Altium looks for parts, which are separate:
`project_libraries` (project members, what this call adds), `search_paths` (the project's library search paths in
Project Options) and `installed_libraries` (the workspace's installed libraries, a user preference outside the
project, which etch reads but does not change).

## With an LLM

After `etch mcp install` your client has the `etch_pull`, `etch_apply`, `etch_render` and `etch_status`
tools; footprint generation (`ipc`) and 3D alignment (`model preview`, which returns its contact sheet as
an image, and `model apply`) run through `etch_exec`, and `etch_search` finds the other verbs. Claude Code also gets the **etch library** skill, which encodes this guide; for other
clients install it with `etch skills install --dir <path>`. A good prompt names the
part, attaches or links the datasheet and says which working library to use, for example:
"Create a footprint and symbol for TPS62840 (datasheet attached) in libs/work/power.PcbLib and
power.SchLib; show me the renders before applying anything."

Review the dry-run diff and the renders before you let it apply.
