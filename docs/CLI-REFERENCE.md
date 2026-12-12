# etch CLI and API reference

The long-form reference. Start with the [README](../README.md); this page
lists every daily verb, the staging rules and the managed API families.

## Quick start (same machine as Altium)

Most people run etch on the Windows PC that runs Altium Designer ("local mode": no ssh, tunnel or
file staging). From a terminal opened with **Run as administrator**:

1. Install Python 3.11+ from python.org.
2. `pip install etch_for_altium-<version>-py3-none-any.whl` from the GitHub release (gives `etch` and
   `etch-mcp`; brings Pillow and `resvg-py`, downloads nothing at run time).
3. Close Altium, then `etch setup --plugin-zip etch-plugin-<version>.zip` (the prebuilt plugin; or
   `--from-source` with the .NET 8 SDK). It finds Altium in the registry (`--altium <version>` when several
   are installed), checks prerequisites, registers the plugin, starts Altium, waits for the plugin,
   writes `%APPDATA%\etch\config.json` (`"mode": "local"`, no secrets: the token stays in the plugin's
   `server.json`) and runs `etch doctor`. Re-run to repair or upgrade; `--dry-run` shows the plan;
   `--skip-plugin` only configures an already installed plugin. `etch uninstall` removes it again.
   Setup skips the plugin step only when the same build is installed AND Altium's `ExtensionsRegistry.xml`
   points at that release; after `etch dev install` it registers the release again (as `--force` would).
   On the host, `etch doctor` shows a `registration` row when Altium loads another build than the one setup installed.
   The release wheel carries the sha256 of the release zip of the same version; setup checks the zip against
   it before unpacking anything and refuses another zip or another version. A `.sha256` file next to the zip
   is not trusted (it comes from the same place as the zip). For another zip pass `--sha256 <hex>` from a
   channel you trust; only for a zip you built yourself, `--allow-unverified` (prints a warning).
   The plugin credentials go to the Windows account that runs Altium: by default the user of the desktop
   you run setup in (also when the terminal is elevated with another admin account), else the invoking user
   if no other user is logged on; anything else is refused until you pass `--runtime-user <DOMAIN\user>`.
   The plan prints the chosen account.
   The zip records the Altium it was compiled against (the oldest supported one) and installs on every
   supported Altium; on another build setup notes that the plugin checks each action against the running
   Altium when it loads and that writes wait for `etch upgrade check` or the maintainer list.
4. `etch mcp install --client claude-code` (or `claude-desktop`; `etch mcp config` prints a generic
   stdio entry). The entry runs this Python by absolute path and carries no secret.

Paths are passed to Altium as they are. The plugin only touches files under its `allowedRoots`
(`C:\Etch` by default, in `%ProgramData%\Etch\Plugin\server.json`);
a file elsewhere is copied into its work root and written back, as in remote mode. To work in place on
another folder, run `etch setup --add-root <dir>` on the host (`--remove-root <dir>` undoes it; no
restart needed).

Mode selection: `--local`/`--remote` or `ETCH_MODE`, then config `"mode"`, then the default: local only on
Windows with the plugin installed and no non-loopback `url` configured; every Mac/Linux client is remote.
`etch doctor` shows the mode and why.

Prebuilt plugin zips come from `etch plugin package` on a Windows build of the plugin
(`windows/build-plugin.ps1`): DLLs, manifests, install scripts and `etch-plugin.json`
(etch version, Altium version and module hashes it was built against, per-file sha256, and whether the
binaries carry the test-only approval channel) plus a `.sha256` file for your own builds. `--release`
refuses binaries with the test channel (build them with `windows/build-plugin.ps1 -Release`). Setup
verifies all of it and refuses a package built for other Altium modules (`--from-source` or `--force`).

## Remote quick start (macOS, Linux or another Windows PC)

The Windows PC that runs Altium + the etch plugin is the *host*. Remote mode talks to the host's plugin
over HTTPS only (pinned certificate, bearer token, signed requests, client allowlist); no ssh.

1. On the host (administrator terminal, plugin already installed with `etch setup`):

   ```powershell
   etch setup --allow-remote <client-address-or-CIDR>      # repeatable; --dry-run shows the plan
   ```

   It creates (or reuses) the host's TLS certificate, adds the listener `https://<host address>:8766`
   with signed requests (keeping `http://127.0.0.1:8766` for etch on the host itself), limits the firewall
   rule `etch Altium API (host-only)` (named instances: `... (host-only) <instance>`) to the given IPv4 <!-- etch-cli:skip (firewall rule name) -->
   client addresses (blocks wider than /8 need `--allow-broad-remote`), and prints one line
   `etch-connect/1 url=https://... cert-sha256=... token=... hmac=... instance=...`.
   That line carries the credentials: move it to the client only, and don't store it anywhere else.
   Restart Altium so the plugin listens on the new address. `--listen-address`/`--port` override the
   detected address (the one that routes to the first client) and the current port.

2. On the client:

   ```sh
   pip install etch_for_altium-<version>-py3-none-any.whl   # from the GitHub release, or: pip install -e <etch checkout>
   etch setup --connect -        # paste the line; stdin keeps it out of argv and shell history
   ```

   etch fetches the host certificate, refuses unless its SHA-256 matches the line, stores url, token,
   signing secret and the pinned certificate (`host-ca.pem`) in `~/.config/etch` (Windows:
   `%USERPROFILE%\.config\etch` or `%APPDATA%\etch`) with owner-only permissions, and runs `etch doctor`.

`~/.config/etch/config.json` keys (each has an `ETCH_*` env override): `url`,
`token_file` (default `token`), `hmac_secret_file` (default `hmac-secret`), `ca_file`
(default `host-ca.pem`), `host_work_root` (default `C:\Etch\work`),
`state_dir` (default `~/.cache/etch`), `mode` (`ETCH_MODE`, local/remote),
`server_config` (`ETCH_SERVER_CONFIG`, local mode: the plugin's server.json), and the non-env keys
`release_paths`, `work_paths`, `upgrade_canary` (docs/STANDALONE.md). Remote mode is chosen for a
non-loopback `url` (or `--remote` / `"mode": "remote"`). Developer-only extras (`etch dev install`, ssh
tunnels, `host_ssh`) are described in docs/STANDALONE.md under "Developer: ssh".

```sh
etch status                                            # live host library sync status
etch log [--limit 30] [--since TIME]                   # the plugin access log: who ran what in Altium
mkdir -p libs/work && cp libs/mylib.PcbLib libs/work/   # daily working copy (gitignored)
etch apply libs/work/mylib.PcbLib libs/desired/mylib.pcblib.json
etch apply libs/work/mylib.PcbLib libs/desired/mylib.pcblib.json --dry-run   # diff + electrical-risk table only
etch render libs/work/mylib.PcbLib --only SOD-323   # PNGs into ./etch-render/mylib
etch render path/to/Board.PcbDoc [out_dir] [--size 1920x1080]   # SchDoc/PcbDoc (local: staged with its project) -> PNGs + manifest.json in ./etch-render/<stem>/
etch render path/to/Board.PcbDoc --part U500,C505 [--margin 3mm] [--net VDD_3V3]   # frame parts (pcb.query bounds + margin), net-color highlight
etch render path/to/Board.PcbDoc --highlight-part U2 [--net-class Power] [--component-class 'All Components'] [--query "IsVia"] [--highlight-mode dim|filter|dim-thicken|graph-thicken]   # Altium's own highlight of one query (terms joined with Or; default dim: the rest dimmed)
etch render path/to/Sheet.SchDoc --query IsPart   # SchDoc: schematic query, Altium's filter highlight (whole sheet, no --part/--region)
# --net alone keeps the net-color highlight; with another focus flag or --highlight-mode it joins the query as InNet('<net>').
# Names are quoted for Altium ('All Nets' is fine); a name containing ' is refused (write the term with --query). No match fails
# HIGHLIGHT_QUERY_EMPTY. Highlights are 2D (and single-layer --layers captures); 3D views are not highlighted.
etch render path/to/Board.PcbDoc --region 10mm,20mm,40mm,45mm | --layers "Top Layer,Top Overlay"   # region: each coordinate with a unit, from the board origin (frame of etch view/export); add --region-absolute for etch find's absolute bounds_mm
etch render path/to/project.PrjPcb --all-sheets --pdf   # every SchDoc (+ PcbDocs) as PNGs and one <stem>.pdf; read-only, no OutJob
etch render path/to/Board.PcbDoc --drc   # run Altium's DRC, capture Altium's own violation display (DRC error + detail markers), then clear the violations
etch render path/to/Board.PcbDoc --violation 3 [--margin 3mm]   # frame DRC violation 3 (etch check --drc row order) with Altium's violation display (implies --drc)
etch render libs/work/mylib.PcbLib --only SOD-323 --options '{"views":["isometric"]}' --projection perspective   # 3D: Altium's own perspective projection (default orthographic)
etch render path/to/Board.PcbDoc --views isometric [--projection perspective] [--force]   # PcbDoc/PrjPcb 3D: Altium's own cameras (2d, top, bottom, front, back, left, right, isometric; comma list), same as --options '{"views":[...]}'
# A document render takes only views in --options (any other key is refused, not ignored). 3D views are whole-board captures:
# not with --part/--region/--violation or a highlight focus (client error); a SchDoc renders 2d only; a PrjPcb's SchDocs list --views as ignored.
# All render colours are Altium's own (the current view configuration: layer colours, 2D/3D background, 3D copper/mask/silk);
# 3D captures report them as camera.altium_colors. Changed Altium colours? re-render with --force.
etch pull libs/work/mylib.PcbLib         # host-observed bundle + models -> mylib.observed.json(+.assets), edit and apply it
                                         # a SchLib of the same name in that folder needs --bundle mylib.SchLib.observed.json
etch fetch libs/work/mylib.PcbLib        # host working copy -> local (after --detach / Ctrl-C)
etch new libs/work/mylib.SchLib          # empty SchLib made by Altium (native API), downloaded; --overwrite replaces
                                         # a relative path resolves against the caller's folder (ETCH_CALLER_CWD, else cwd);
                                         # so does a relative --out of every command (host paths stay as given),
                                         # every relative file/dir input (--desired, --actual, --plan, project, ...)
                                         # and the default etch-outputs/ folder of sync and mcad export
                                         # (Altium 26 keeps one default symbol, Component_1; the first etch apply that adds a symbol removes it)
etch new libs/work/mylib.PcbLib --template C:\Etch\templates\seed.PcbLib   # a PcbLib is copied from a native template and cleared
etch check path/to/project.PrjPcb [--drc]              # compile/ERC (+ native DRC) table; exit 3 on errors/violations
# check counts errors/warnings as Altium does: violations suppressed by No-ERC directives or the project's
# error reporting are shown apart ("suppressed: N") and do not fail the check; every counted violation is listed.
etch doctor                                            # config, network, TLS, server proof, auth/signing, Altium readiness, dialogs, host disk: each with a fix hint
etch clean [--older-than 14] [--yes]                   # list (then remove) stale host work-root slots, including old job result folders; unpulled host edits and open documents are kept
etch sync path/to/project.PrjPcb [--drc] [--apply-eco] [--outputs fab]   # daily round trip: pull host edits, ECO, compile/DRC, outputs; one summary
etch eco path/to/project.PrjPcb [--apply] [--only ID]   # schematic -> PCB differences; --apply updates the PCB and pulls it back
etch eco path/to/project.PrjPcb --to schematic [--apply]   # back-annotate PCB changes (footprints, re-annotation, swaps) into the schematics
etch eco path/to/project.PrjPcb --apply --expected-plan-hash HASH   # HASH = plan hash a reviewed `etch eco` printed;
                                                       # a design changed since then refuses ECO_PLAN_STALE
# ECO apply: the release plugin applies ECOs; a plugin built from this source shows and plans them (--apply,
# sync --apply-eco: 501 OPTIONAL_RE_NOT_IN_BUILD). Other release-only actions: docs/CAPABILITY-MATRIX.md.
etch outputs path/to/project.PrjPcb --package fab|assembly|manufacturing|docs|all [--allow-project-changes] [--strict-outputs]  # Gerber/drill/ODB++/IPC-2581 (+ copper-layer check), pick&place/STEP/assembly BOM (CSV + Excel, Simple BOM fallback; BOM_REPORT_MISSING warning without it), PDFs -> ./etch-outputs/<stem>/<medium>/; a missing Fabrication/Assembly OutJob is made through Altium
etch outputs path/to/project.PrjPcb --outjob Fab.OutJob [--medium Fabrication]   # any one OutJob container
etch export path/to/project.PrjPcb [--out design.json]  # the design as JSON: parts, placement/heights, nets, BOM, outline, stackup, rules
etch view netlist|parts|placement|stackup path/to/project.PrjPcb [--sheet G] [--net G] [--part G] [--fitted-only] [--format text|tsv|json]   # compact views of the export
etch view part U500 path/to/project.PrjPcb             # card: value, part number, datasheet, sheet, position, every pin with its net
etch view net VCC_3V3 path/to/project.PrjPcb           # every pin on the net; two-pin parts show the net on their other side
etch view near U500 path/to/project.PrjPcb --within 5mm  # parts whose centre lies within 5 mm (centre distance)
etch snapshot path/to/project.PrjPcb                  # read once (read-only scopes) -> handle; ETCH_SNAPSHOT=<handle> etch view parts reads offline
etch islands path/to/project.PrjPcb|design.json [--r-bridge 1M] [--rules r.yaml] [--main NET] [--json]   # galvanic islands and the parts bridging them
etch summary path/to/project.PrjPcb|design.json [--erc P|--no-erc] [--json]   # sheets, counts, part kinds, rails, classes, pairs, variants, parameters, compile state, ERC setup
etch ask multi-driver|single-pin-nets|unconnected-pins|rails|cross-sheet|diff-pairs|classes|hierarchy|variants path/to/project.PrjPcb|design.json   # named questions
etch ask nets|pins|parts|classes|diff_pairs|sheets|variants design.json --where 'FIELD OP VALUE' [--select a,b] [--group-by F] [--sort F] [--variant V] [--limit 50]   # declarative query, no code
etch erc-config path/to/project.PrjPcb|options.json [--all] [--json]   # ERC levels per violation type and the connection matrix (native read, no compile)
etch result ~/.cache/etch/results/mcp/<sha>.json [--key components] [--cursor C] [--limit 50]   # one page of a result too large to print (next_cursor pages on)
etch diff path/to/project.PrjPcb [--from HEAD~3] [--to HEAD]   # semantic diff between git revisions (default HEAD vs working tree)
etch diff path/to/project.PrjPcb --against copy/project.PrjPcb --review review/   # two projects, plus one review artifact (HTML + JSON + Altium renders)
etch board pull path/to/project.PrjPcb                 # <PcbDoc>.board-setup.json: stackup, rules, classes, impedance, drill pairs
etch board apply path/to/project.PrjPcb [--dry-run]    # write only the sections you changed, then pull the PcbDoc back
etch board apply path/to/project.PrjPcb --expected-plan-hash HASH   # HASH = plan hash --dry-run printed; a PcbDoc or
                                                       # setup file changed since then refuses BOARD_PLAN_STALE before any write
etch board place path/to/project.PrjPcb --placement b.placement.json --rooms b.rooms.json [--dry-run]   # a compiled Board's placement + rooms
etch mcad export path/to/project.PrjPcb                # enclosure loop: <PcbDoc>.mcad.json + board STEP (holes) for the mechanical tool
etch mcad import path/to/project.PrjPcb from-mcad.json [--only holes] [--dry-run]   # outline/cutouts/mounting holes/keepouts back in
etch sheets plan|apply book.json --project boards/main/Main.PrjPcb --library L.SchLib --library-hashes H.json [--template T.SchDoc]
                                                       # sch-layout book -> sheets; a hand-edited sheet blocks (PLAN_STALE)
etch sheets apply book.json --project boards/main/Main.PrjPcb --library L.SchLib --library-hashes H.json --expected-plan-hash HASH
                                                       # HASH = what sheets plan printed; apply only that plan: a book,
                                                       # library or sheet changed since the plan refuses PLAN_STALE; the plan
                                                       # hash covers host paths (target, project, staged inputs), so a plan
                                                       # for another folder never matches. plan prints N change(s) as object
                                                       # ops + book-level items (page entries, project/order/harness/netlist)
etch sheets apply book.json --project boards/main/Main.PrjPcb --library L.SchLib --library-hashes H.json --links board.links.json [--footprint-library F.PcbLib]   # + footprint links per page
                                                       # (designator match, page-hash bound; pages accepted as the baseline;
                                                       # runs also on an empty book plan; default PcbLib <pcblib>.PcbLib beside --library)
etch sheets apply book.json --project boards/main/Main.PrjPcb --library L.SchLib --library-hashes H.json --links board.links.json --expected-links-digest DIGEST
                                                       # DIGEST = links digest `sheets plan --links` printed; checked after the
                                                       # book step, before any link write: a change refuses LINKS_PLAN_STALE
                                                       # (no link written, book step applied); without it: "links not checked"
etch project pull boards/main/Main.PrjPcb       # changed + newly generated documents back into the project folder
etch project complete boards/main/board.json     # after the first book: add PcbDoc, OutJob, parameters (board.json)
etch project complete out/B.board.json --prjpcb <PrjPcb> [--footprint-library F.PcbLib]   # emitted board-setup file:
                                                       # outline from out/B.mcad.json, PcbDoc + the PcbLibs of out/B.links.json
                                                       # added as members; an existing PcbDoc is not re-initialized (docs/ECAD-IR.md)
etch reuse capture 'C:\...\Src.PcbDoc' --book Src.book.json --page SENSOR --anchor U2 --out sensor.block.json   # block: page + parts + own copper
etch reuse plan 'C:\...\Dst.PcbDoc' --block sensor.block.json --book Dst.book.json --placements place.json --out reuse.plan.json
etch reuse apply reuse.plan.json --pcb 'C:\...\Dst.PcbDoc' --project 'C:\...\Dst.PrjPcb' --book Dst.book.json --target Top.SchDoc --library L.SchLib --library-hashes H.json --template T.SchDoc
# over MCP: etch_exec name='reuse apply' (a design write: refused in read-only mode, the user's step in restricted mode)
etch sheets restore DIGITAL --project boards/main/Main.PrjPcb   # PLAN_STALE: discard a hand edit
etch sheets keep DIGITAL --project boards/main/Main.PrjPcb      # PLAN_STALE: accept a hand edit (pull it first)
etch open 'C:\...\P.PrjPcb' [--no-compile] [--close]   # live editor: open a project as you would and keep it open
                                                       # a local project (relative or absolute) is staged into its host slot first, as etch eco does;
                                                       # --close of a local project closes that slot copy (nothing is uploaded).
                                                       # find and show stage a local PcbDoc/SchDoc into the same slot (never over a host-side edit).
                                                       # --close refuses (UNSAVED_DOCUMENT_CHANGES) while the project or a sheet has unsaved edits; it never saves.
                                                       # Altium marks an older project modified right after loading it (it also adds an in-memory ActiveBOM.VirtualBOM);
                                                       # etch clears only that flag, only for a project it loaded itself with the file unchanged on disk.
etch find 'C:\...\B.PcbDoc' "InNet('GND') and IsPad"    # Altium's own query language (PcbDoc or SchDoc) -> object records
etch show 'C:\...\B.PcbDoc' --net GND | --designator C1 [--pad 1] | --pin U1-5 | --uid U | --drc-result r.json --index 3 | --record rec.json
                                                       # select + frame one object in Altium for you (view/selection only)
etch selection [--json] [--selection-id ID] [--validate ID|file.json]   # what you selected in Altium, as records (schematic -> footprint when the project is open)
etch ipc footprints/out/QFN-batch.csv [--per-footprint] [--pad-shape profile|wizard] # Altium IPC batch generator -> new PcbLib(s) in ./etch-ipc/ (profile: rounded leaded/QFN lands)
etch job <id> --wait [--timeout N] | --cancel         # after --detach, --wait-timeout or --wait-seconds (also an MCP call's job_id)
etch recovery                                          # host startup recovery (GET /v1/recovery): interrupted jobs, restart_rollback {status, reason, restored_paths}, stale document locks
etch selftest                                          # host smoke test (~8 s): ready, dialogs, catalog, refresh/converge/render
etch upgrade check [--family F ...] [--json]           # after an Altium update: self test, one smoke case per family with writes plus one case per native write route of that family (docs/ALTIUM-UPDATES.md), on throwaway copies of bundled fixtures (route inputs ETCH_CANARY_OUTJOB_FAB / _OUTJOB_ASSEMBLY / _RULES are site files; never your documents); per family passed (smoke + every route passed) | failed(reason) | skipped(reason) | not-self-testable; passed families get a selftest qualification record (altium-qualification.json, INSTALL.md) and may write; target <= 10 min; builds nothing; stops before staging (UPGRADE_CHECK_ALTIUM_INCOMPATIBLE) when the plugin reports this Altium build as incompatible, or (UPGRADE_CANARY_ROOT_NOT_ALLOWED) when the instance cannot stage under its canary root
                                                       # with the four ETCH_CANARY_* site inputs set, a full run also runs the extended canary (pin frame, pose matrix; remote: needs ETCH_HOST_SSH) and records the behavioral-canary receipt on the host
etch upgrade status                                    # per-family write qualification of the running Altium build (maintainer list, selftest, manual, or unqualified); applies the cached/bundled maintainer list first
etch upgrade qualify --manual --family F [--family G] --reason "..."   # your own override: qualify writes in these families on the running Altium build (--all: every family)
etch upgrade qualify --manual --revoke [--yes]         # remove your own manual qualifications for the running Altium build (asks first)
etch upgrade qualify --manual --revoke --record ID [--record ID2] [--yes]   # remove only these records (ids or recorded-at values from the dry run); an unknown id is refused with the list
etch update check | install [--yes] | auto on|off|status | skip X.Y.Z   # Windows installer installs: daily check, asks, installs only a digest- and signature-verified installer (INSTALL.md "Automatic updates"); pip installs: check only; also fetches the signed list of known-good Altium builds (`etch upgrade status` applies it)
etch dialog status | dismiss | clear                 # guard health; close a blocking Altium dialog (screenshots); clear the latch
etch call <action> --params '{...}'                    # any managed action, signed and idempotent
etch call <action> --read-only --compact --fields K   # MCP etch_exec_read shape; --idempotency-key KEY as etch_exec
etch host wait-idle --args '{"timeout_ms": 500}'     # raw host tool (health, activity, wait-idle, artifacts, ...), MCP params
etch dev reload | install                              # plugin dev loop: worker hot reload (~25 s) / host install + restart (~50 s)
```

Local paths are uploaded to a stable host slot
(`C:\Etch\work\<repo-relative path>`, model assets into `<lib>.assets`),
a stale desired `content_hash` is restamped on the fly (the file on disk is left
alone), and after `apply` the converged library is downloaded back over the local
file. Daily `apply` is one `library.converge`: electrical-risk rows are shown and
auto-approved for that exact before/after hash; conflicts and protected deletions
always stop (exit 3). Waits never time out a healthy job (`--wait-timeout` caps
them, exit 124; `--wait-seconds N` instead prints a `{job_id, status: "running"}` handle after N s, exit 0,
and `etch job <id> --wait` later prints the same reply the call would have; a multi-step verb stops after its
host job, as with `--detach`); Ctrl-C cancels a queued job and leaves a running one to finish on the host (exit 130); `--timeout` is per request.

Project verbs (`check`, `sync`, `eco`, `outputs`, …) stage the project folder plus the libraries
the `.PrjPcb` declares: library `[DocumentN]` entries (relative ones such as `..\Libs\X.PcbLib`
included), `[SearchPathN]` library folders and the members of a declared `.LibPkg`. Each goes to
its own repo-relative slot, so the project's relative references still resolve on the host, with the
same skip-if-unchanged hashing and `<lib>.assets` model folder. A dependency outside the repository
or missing locally stops staging before any upload (`PROJECTDEPENDENCYERROR`, naming the file).
Libraries referenced only from inside documents (for example an absolute Mac `LibraryPath`) are not
project dependencies; Altium on the host cannot use them, so declare the library in the project.

Libraries under the configured `release_paths` (STANDALONE.md) are production: daily `apply` refuses
them (only `--dry-run` is allowed there; publish with the audited `etch release apply` chain). Iterate on copies under
`work_paths` (for example a gitignored `libs/work/`), then publish through your release flow.

Release mode is separate and stays audited: `etch release apply LIBRARY DESIRED --plan P
--approval A --attribution-ledger L` runs the hash-bound `library.state.apply` chain.
The release flow lives under `etch release`: `plan`, `review`, `review-plan`, `approve`,
`reject`, `apply`, `attribution`, `verify`, and `batch compile` / `batch apply` for a
multi-library release. Each library row of a batch draft names its `approval_path` and
`attribution_ledger_path`. The first `batch apply` prepares the staging copies, writes one plan per
library and stops with phase `awaiting_approval` (the journal lists the plans); review and
approve each plan with `release review-plan` / `release approve`, then run `batch apply` again to
apply every approved plan and publish all libraries together. On the daily `apply`, `--require-risk-approval` / `--release` make
risks block (and `--release` also disables restamping and fails `render` on QA findings).

The hash-bound schematic and design checks (`--report`, `--index`, `--contract`, `--verify`,
`--previous`, `--design`) are `etch evidence check`; `etch check` is the daily compile/ERC/DRC.
Its JSON names files, not host paths (`project`, `drc[].pcb`, `drc[].report`), gives each message a
`severity`, and lists each DRC violation under `drc[].rows` (rule, Altium's message, the objects with kind,
designator, net and `bounds_mm`). `etch eco` and `etch sync` JSON name the project and PCB by file name too.
The native sync artifacts are checked with `etch evidence sync-verify ARTIFACT` and
`etch evidence sync-replay ARTIFACT`; the replay adds a readable `differences` list (Altium's kind without
the `eDifference_` prefix, its descriptor, the update directions that are valid) and shows the advisory with
file names and without native object pointers. The hashed `canonical` part is unchanged. The offline project drift report is
`etch drift --input FILE [--output REPORT] [--cached-only]`; `etch status` is the live host
library sync status.

PCB copper questions are one group, `etch pcb`, over one cached copper fetch per board:
`etch pcb geometry PCB` (fetch and cache), `copper-at`, `under`, `gaps` (copper gaps from a net to
other nets within a distance), `net` (one net's summary), `clearance`, `distance`, `pair` and
`reference`. `etch view near DES --within MM` is different: part centre distance from the design export.

Token-cheap offline routing context is `etch copper`, over saved replies (a `pcb.routing.context` reply plus,
optionally, a pull-copper reply; no host): `etch copper digest CTX [--copper CU]` prints a board digest of about
2 kB (outline, layers, rules summary, parts with pose and side, nets with pads and routed/open state; cut at
`--max-bytes`, default 2048, marked TRUNCATED). With `--nets A,B`, `--parts [A,B]` or `--region X0,Y0,X1,Y1
[--layer L]` it prints capped rows instead (`--limit`, default 40); a cut ends with `... +N more rows (TRUNCATED;
next: --page K ...)` and `--page K` (1-based) prints the next rows under a `page K/P` line; `--out FILE` writes the
uncapped text. `etch copper freemap CTX [--copper CU] --layer L --region .. --width LEN [--clearance LEN] [--net N]
[--step LEN]` prints, per row of the region, the free intervals where a track of that width keeps the clearance
(default: the rule gap). Every length needs a unit (`24mm`); errors are `DIGEST_INPUT_INVALID`,
`DIGEST_UNKNOWN_NET`, `DIGEST_UNKNOWN_PART`, `DIGEST_UNKNOWN_LAYER`, `DIGEST_REGION_TOO_LARGE` and
`ARGUMENT_INVALID` (a `--page` outside 1..P).
`etch copper check` takes the board's user net classes from the context (`net_classes` {class: [nets]})
and their enabled state (`net_classes_enabled` {class: true|false|null}, null = not readable); `--net-classes` rows
may carry `enabled` and override both. A rule whose `InNetClass` scope names a disabled class stays native only
(`coverage.native_only`, reason `net class 'X' is disabled ...`): native DRC behaviour for a disabled class is not
measured yet.

`etch cam compare PCB [--fab DIR] [--ipc356 FILE] [--resolution MM] [--json]` is a read-only netlist compare
(a CAM open/short check). Copper is the fab package in `DIR` (RS-274X copper Gerbers + Excellon NC drill, for
example from `etch outputs ... --out DIR`) or, without `--fab`, the board's own copper database (one
`pcb.copper.inspect` fetch). The reference is the board's pads (designator, pin, net, position, copper layers)
or an IPC-D-356/356A file. Each copper layer is rasterised in drawing order (Gerber clear polarity cuts pours),
copper pixels are labelled into islands, plated holes and vias join layers, and every pad is located in the
islands under it. Per net: one island = matched, more = `opens` (pad groups, the nearest pads and the closest
copper approach between the groups), an island reached by two or more nets = `shorts` (pads per net and, from the
board database, where the nets' copper touches), a pad with no copper = `unconnected_pads`; islands no pad
reaches are listed as `floating_islands` (information). Pads without a net count as their own net, so copper
from a named net onto them is a short. Anything that could hide or invent copper (unsupported Gerber constructs
such as step-and-repeat or single-quadrant arcs, plane layers, missing layers or drill files, a package that does
not line up with the board, a raster coarser than 0.05 mm) is an `indeterminate_reasons` entry. Files are named
by base name and SHA-256 only. Exit 0 = match, 1 = differences, 3 = indeterminate, 2 = usage/input error.
Altium's own CAMtastic netlist compare is not used: its import, extract and compare commands are dialog-driven
and its results have no public typed read-back.

MCP: `etch-mcp` uses the same `~/.config/etch` client and the same code as the CLI. By default it lists
a hybrid surface of 14 tools: direct daily tools (`etch_status`, `etch_summary`, `etch_pull`, `etch_apply` (library,
desired, dry_run, require_risk_approval, assets), `etch_check` (project, drc, pcb), `etch_render`
(library with only/strict, or a SchDoc/PcbDoc/PrjPcb document), `etch_find`, `etch_show`, `etch_plan`,
`etch_review`) plus `etch_search`, `etch_describe`, `etch_exec_read` and `etch_exec`, which reach every
other verb, native action and raw host tool through one catalog. Results are compact JSON (counts, risks,
blockers, local paths) with the CLI's `exit_code`; staging, restamp, write-back and the canonical-library
guard are identical. Relative paths resolve against the server's working directory, so agents should pass
absolute paths. `etch-mcp --all-tools` (or `ETCH_MCP_PROFILE=all`, or `etch mcp install --all-tools`)
lists the full legacy tool set instead, where the older argument shapes of
`etch_apply`/`etch_pull`/`etch_check`/`etch_render`/`etch_status` (plan, bundle, report, host output or
drift-report arguments) still select the audited tools. See [`CLIENTS-AND-MCP.md`](CLIENTS-AND-MCP.md).
`etch mcp access [full|restricted|read-only]` shows or sets what MCP agents may run (default `full`; `restricted`
keeps approvals, risk rows, releases, `model apply` and `etch clean --force` as your steps; `read-only` lets agents
only read, check, list and render, with renders in etch's artifact folder and nothing written on the host); `etch mcp install --restricted` or
`--read-only` writes `ETCH_MCP_ACCESS` into the entry instead (it can only tighten the config). See
[`SECURITY.md`](../SECURITY.md). `etch mcp uninstall --client claude-code|claude-desktop` removes the entry
again (other servers stay; `--only-command <python>` removes it only when it runs that interpreter) and the
unchanged shipped skills next to it; `etch skills uninstall --dir <folder>` removes the skills that
`etch skills install` put there and leaves edited ones.

etch has three parts: the `etch` CLI, the `etch-mcp` MCP server, and the plugin,
which hosts an authenticated HTTP job service directly inside `X2.exe`. IR schema
IDs are `org.etch.*`. Clients run on the Altium PC itself or on another machine
(remote mode); Altium API work is serialized on its UI thread.

The current production capability map, native limitations, transaction model,
security posture and native evidence are summarized in
[`PRODUCTION-WORKFLOWS.md`](PRODUCTION-WORKFLOWS.md).
Installation, upgrade and removal are `etch setup` and `etch uninstall` (see [INSTALL.md](INSTALL.md)).
The stable Python CLI and stdio MCP adapter are documented in
[`CLIENTS-AND-MCP.md`](CLIENTS-AND-MCP.md).

This directory is self-contained so it can be released as its own repository.
It downloads nothing at runtime and treats native Altium documents, APIs,
editors, compilers and output generators as the acceptance authority.

The managed plug-in in `native/managed-plugin/` now hosts an authenticated HTTP
job service directly inside the validated Altium runtime. UI-thread dispatch, workspace inspection,
native compile diagnostics, indexed PcbLib inspection, managed bulk jobs, IPC
single-wizard queues and native library rendering are promoted; other feature
families remain explicitly canary-gated. See `MANAGED-API.md`.
Complete symbols and footprints can also be selectively copied between native
same-kind libraries with hash-bound planning, rename/collision policy,
save/reopen verification and rollback through `library.transfer.*`.
The plugin also discovers Altium's installed IPC Footprint Generator through
its typed server record. `ipc_footprint.batch` drives Altium's built-in native
batch creator as the primary path, with a managed queue of built-in single
wizards only for explicit fallback families. Native 3D generation defaults on
and the IPC density default is Nominal (`N`; ask for `L` or `M` explicitly).

The managed API also exposes a versioned design-state v2 layer and canonical
BOM management. Agents can inspect/diff independently hashed native scopes,
plan and apply explicit native changes with rollback and final no-drift proof,
export variant-aware canonical/JLC BOMs or native OutJob BOM outputs, and place
BOM, ECO, diagnostic, visual and multiboard evidence into one review queue.
Project snapshot v1.1 remains compatible for existing callers.

## Help, errors, colour and shell completion

- **Help.** `etch --help` lists the daily commands in groups (Everyday, Project and board files, Libraries,
  Ask the design, PCB queries, Setup and health, Advanced). `etch --help-all` adds the release, evidence and
  lab commands. `etch COMMAND --help` shows the options and ends with one or two example command lines. A <!-- etch-cli:skip (placeholder verb) -->
  mistyped command gets a suggestion: `etch: error: unknown command 'rendr'. Did you mean 'render'?`
- **Local file or host path.** A path you give a command is either a file on this machine (staged to the host
  in remote mode) or an absolute Windows path on the Altium host (`C:\...` or `\\server\share\...`). A relative
  or POSIX path that does not exist here fails at once with `PATH_NOT_FOUND` ("file not found"); it is never
  sent to the host, where Altium would look for it in its own working folder.
- **Errors.** On a terminal a failure is one line plus a hint:

  ```text
  error PATH_NOT_FOUND: file not found: nothere.PrjPcb (a file on the Altium host needs its absolute path, ...)
  hint: ...
  ```

  While a command waits for a job, stderr shows the job's progress: on a terminal one line, redrawn in place,
  with a bar, "123 / 456", the current step and "about 2 min left" (cleared when the job ends); when stderr is
  piped, a plain `etch: progress ...` line when the step changes and at most every 10 s otherwise; with `--json`
  nothing. `etch upgrade check` adds `[n/N, about ... left]` to each family's PASS/FAIL line.
  When stderr is not a terminal (agents, scripts, the MCP server) etch prints the JSON envelope
  `{"error": {"code": ..., "message": ..., "retryable": ..., "next": {"mcp": ..., "cli": ...}}}`, followed by
  `etch: <hint>` ([ERROR-CODES.md](ERROR-CODES.md); a terminal shows `next: <command>`). `--json` (or a command's own
  `--json`, or `--verbose`) prints the envelope on a terminal too; `ETCH_ERRORS=json` forces the envelope; `ETCH_ERRORS=human` applies on a terminal only and never overrides `--json`, a pipe or MCP.
  Input errors found before anything is sent to Altium have their own codes: `PATH_NOT_FOUND`,
  `ARGUMENT_REQUIRED` (an option the command needs is missing), `ARGUMENT_INVALID` (a value or a combination
  of options is not accepted), `PATH_TYPE_UNSUPPORTED`, `TEMPLATE_REQUIRED` (`etch new x.PcbLib` needs
  `--template`), `BUNDLE_REQUIRED` (`etch pull` of a host path needs `--bundle`), `HOST_COPY_NOT_FOUND`
  (`etch fetch` with no host working copy), `FILE_EXISTS` and `HOST_SLOT_OCCUPIED` (`etch new` without
  `--overwrite`), `LIBRARY_TYPE_UNSUPPORTED`, `LIBRARY_KIND_INVALID` (a bundle's `library_kind` is not
  PcbLib or SchLib), `ASSET_PATH_INVALID` and `ASSETS_NOT_FOUND` (bundle model assets).
  Exit codes: 0 ok, 2 usage or input error, 3 the check found problems (or a result is incomplete), 124 a job
  wait timed out, 130 interrupted.
- **Large replies.** Every verb's JSON (`--json`, or any output on a pipe) obeys the 32 KiB reply cap of the MCP
  replies (`ETCH_REPLY_INLINE_MAX_BYTES`): over it the reply is written to `<state dir>/results/mcp/` and etch prints
  `result_file`, `result_inline: false`, a `summary` (list counts, first rows) and a hint; page it with
  `etch result <result_file.local_path>`. The global `--inline` flag before the verb (or `ETCH_REPLY_INLINE=1`) prints it in full;
  `etch pull` and `etch job` also take `--inline` after the verb (`etch pull B.PcbDoc --bundle C:\w\b --scope pcb.copper
  --select ... --inline`, `etch job <id> --inline`). One size rule on every path (MCP, `etch call`, `pull`, `job`, every
  verb): the reply spills when its compact UTF-8 JSON (no spaces) is over 32 KiB; `result_file.bytes`/`sha256` are of
  those compact bytes. The CLI prints indented JSON, so an inline print can be about 1.5x the cap (a 47.8 KB print
  is a reply under 32 KiB compact); re-encode it compactly to compare it with a `result_file` sha256.
- **Usage notes.** `etch pull` of a host path needs `--bundle` with a host path (a Mac or local folder is refused
  with `PATH_NOT_ALLOWED`; missing `--bundle` is `BUNDLE_REQUIRED`). A pull replaces the `--bundle` folder, so it
  refuses with `BUNDLE_OUTPUT_UNSAFE` (nothing moved or deleted) a folder that is or contains the source document's
  folder, or a non-empty folder that is not an earlier bundle of the same kind: give every pull its own new folder. In `etch board pull`'s board-setup.json a Width
  rule's limits are `min`, `preferred` and `max` (lengths, the `min_nm`/`preferred_nm`/`max_nm` writer params) with
  per-layer values under `layers`; there are no `min_width`/`preferred_width` keys. `etch ipc`'s observed.json is
  taken before the pad-shape pass (pads still read rounded); a second `etch pull` of the PcbLib gives the final pads.
  `etch design compile -o` takes the IR file path (e.g. `-o ir4/Board.ir.json`), not a directory.
  `etch call` takes the shared paging params `limit` and `page` on the reads that page and returns `paging`
  (`limit`, `page`, `truncated`, `next_page`, `hint`); `--compact` lists the largest multi-row reads as
  `{columns, rows}` (locators with `--fields locator`).
- **Colour.** Only on a terminal: errors red, warnings yellow, passes green, hints dim, `etch doctor` rows
  with ✓/✗ (ASCII `ok`/`x` when the console code page cannot show them). `--color auto|always|never` (or
  `ETCH_COLOR`) wins; otherwise `NO_COLOR` turns it off and `FORCE_COLOR`/`CLICOLOR_FORCE` on, and `TERM=dumb`
  turns it off. JSON output is never coloured. On Windows etch enables VT processing in Windows Terminal and
  the PowerShell console; a console that cannot do it gets no colour, never raw escape codes.
- **Shell completion.** `etch completion zsh|bash|powershell` prints a completion script generated from the
  CLI itself (commands, subcommands, options, choices, and file paths filtered by extension such as `.PrjPcb`,
  `.PcbLib`, `.SchDoc`, `.PcbDoc`, `.json`). With no argument it uses the current shell. Install it once:

  <!-- etch-cli:skip-block (shell redirection and pipelines) -->
  ```text
  # zsh: a folder on $fpath, then restart the shell (or: source <(etch completion zsh))
  etch completion zsh > "${fpath[1]}/_etch"
  # bash
  echo 'source <(etch completion bash)' >> ~/.bashrc
  # PowerShell (Windows PowerShell 5.1 or pwsh): add this line to $PROFILE
  etch completion powershell | Out-String | Invoke-Expression
  # ... or write it once and dot-source the file from $PROFILE
  etch completion powershell > "$HOME\etch-completion.ps1"
  ```

  Regenerate the script after upgrading etch; it follows the installed version's commands.

## Blocking dialogs

Every etch verb (and every MCP daily tool) watches the host's dialog guard while it waits for a
job, and when a submit is refused because a dialog blocks Altium. By default etch only reports such a
dialog (fail fast: the host latched it because no approved policy admits it in that context) and the
refused job fails with the guard's error; it never closes the dialog on its own.
`etch dialog dismiss` closes it by hand through the plugin API action `system.dialog.dismiss`
(`POST /v1/dialog-policy/dismiss`, token + signature like every request): the plugin starts its own
shipped `dismiss-altium-dialog.ps1` as a separate, hidden, time-bounded helper process in Altium's
desktop session. The client sends only the latched dialog's title and class (they must match the
incident the plugin reported); the helper screenshots the screen and the dialog (into
`~/.cache/etch/dialogs/`) and posts WM_CLOSE to that exact process-owned window only (never buttons,
keys or mouse; account/license dialogs are never touched), then the guard latch is cleared. This
works the same in local and remote mode and needs no ssh. `ETCH_AUTO_DISMISS_DIALOGS=1` makes every
verb dismiss automatically, as before 1.8.3; `ETCH_AUTO_DISMISS_DIALOGS=0` turns the watch off.

**Sign-in windows.** etch never triggers, uses or completes an Altium 365 / account sign-in. A window whose
title or class looks like a sign-in (sign in, log in, Altium 365, account, Workspace login) is closed by
WM_CLOSE without typing anything (the only button etch may ever press on it is the exact Cancel), the incident
is recorded, and the job fails at once with `ALTIUM_SIGN_IN_REQUIRED` and the hint to sign in to Altium yourself,
then retry (OWNER H240). This also holds when a dialog etch is driving turns into a sign-in window. etch never
continues the job as an advisory pass and does not dismiss-and-retry or resubmit around it.
Licence windows keep `ACTION_DIALOG_SIGNIN_LICENSE_DENIED`.

**Progress windows.** A native progress window that has nothing to press (Draftsman's "Updating Board
Information" / "Waiting for background tasks" while a board view is added) is waited for, not closed: the job
keeps running and the dialog receipt records `DIALOG_PROGRESS_WAIT`. A progress window still open after
10 minutes stops the job with `DIALOG_PROGRESS_TIMEOUT`. Altium's one-button "Information" box at the end of a
via-stitching fill is acknowledged with its OK button by `pcb.stitching.apply` and listed in the receipt step
(`acknowledged_dialogs`).

## Keeping the host fast

- **Warm documents.** After a successful `etch eco` or `etch outputs` on a project in the daily
  work root, its documents stay open in Altium, so the next compare or output run skips reloading
  them (ECO plan ~4.9 s cold, ~1.3 s warm). Only one project stays warm. A warm document is closed
  at the start of the next job when its file changed on disk (e.g. a newer staged copy), after 30
  minutes unused, or when another project warms up; one with unsaved changes is never closed.
- **Documents kept for the next queued job.** When a render, DRC, design check, library render,
  library inspect or model preview finishes while another such job for the same document is
  already queued, the document stays open for it (receipt lease
  `job-kept-open-for-next-queued-job`). Otherwise it closes as before. A board that still shows
  DRC violations is only kept for a job that clears them first (`pcb.drc`, a design check,
  `render --drc`). A kept document is closed when the queue for it is empty, when its file content
  (SHA-256) changed, when it is modified, after an error, after 30 minutes, or when the next job
  for it is a write (which keeps its normal lease and lifecycle rules).
- **PcbDoc closes wait while another PcbDoc is loaded.** Closing a PcbDoc while another PcbDoc
  stays loaded leaves that other board stale in Altium (every later query or apply on it fails
  with E_UNEXPECTED). So a PcbDoc that a job opened only for itself (for example `pcb.query` on a
  board that was not open) stays loaded while any other PcbDoc is loaded: receipt lease
  `job-deferred-pcb-close`, advisory finding and job warning `PCB_CLOSE_DEFERRED`. The first later
  job that ends with no other PcbDoc loaded closes it. etch never closes or reopens a modified
  document for this; a deferred board modified in the meantime stays open and is reported. The
  one-time stale-board recovery (close and reopen the owning project) stays as the safety net.
  A worker reload forgets the deferred closes: those boards then stay open as if a user had
  opened them.
- **Nightly Altium restart (off by default).** A long-running Altium gets slower. Setting these
  keys in the host's `server.json` lets the host ask the watchdog for a restart once all hold:
  inside the window, Altium up long enough, no etch job and no keyboard/mouse input for the idle
  period, and no document with unsaved changes. `etch doctor` and `/v1/health` (`idle_recycle`)
  show the setting and the last decision.

  ```json
  "idleRecycleEnabled": true,
  "idleRecycleWindow": "02:00-05:00",
  "idleRecycleMinimumUptimeHours": 12,
  "idleRecycleIdleMinutes": 30
  ```

- **Profiling (off by default).** Adding `--profile` to any command (`etch render Parts.PcbLib --profile`) profiles it and prints where the time
  went (top spans by self time, per-action breakdown, client vs server time) on stderr. Add
  `--profile-trace FILE` to also write a Chrome trace. `etch profile start [--scope ACTION]... [--max-events N]
  [--details]`, `stop`, `status`, `report [--top N] [--job ID]...`, `trace [--out FILE] [--job ID]...` and
  `clear` control a longer session, also from another machine. See [PROFILING.md](PROFILING.md).
- **Engine warm-up (on by default).** Once Altium has finished starting (at least 2 minutes after the start) and is
  idle, the plugin starts the PCB, schematic and 3D engines without opening a document, so the first job does not wait for them. `etch doctor`
  shows a `warm-up` row; `"warmUpAtStart": false` in `server.json` turns it off.
- **Quiet batch writes (on by default).** Bulk, change-set and apply jobs run without Altium repainting after
  every change (never jobs that render or capture); `"quietBatchWrites": false` turns it off.
- **Push and connection reuse.** The CLI and MCP wait for a job on the plugin's push stream and fall back to
  polling on an older plugin; requests reuse one connection to the plugin. `ETCH_KEEPALIVE=0` turns connection
  reuse off (e.g. behind a network device that drops idle connections).

## Safety and support boundary

- Altium automation follows a strict native-first hierarchy: typed Altium API
  calls are preferred, documented Altium process commands are used only when a
  usable typed call is unavailable, and UI automation is an explicit last
  resort. OS process/CPU telemetry is diagnostic-only and is never accepted as
  proof that an Altium operation started, completed, or succeeded.
- The API is bearer-authenticated, action-allowlisted, schema-validated and
  confined to configured filesystem roots. There is no remote shell, generic
  process launcher or arbitrary script endpoint. The only processes the plugin
  starts are the two fixed exceptions listed in MANAGED-API (dialog recovery and
  the non-interactive Git ref launcher, which never pushes).
- Productive Altium jobs are serialized. Durable job state, idempotency keys,
  checkpoints, hashes and results live in SQLite.
- PcbLib images come directly from the active **PcbLib editor**. They are not
  reconstructed from STEP and footprints are never placed on a PcbDoc for
  rendering. SchLib images likewise come from the active **SchLib editor**.
- PcbDoc validation images come directly from the active **PcbDoc editor**.
  native acceptance covers 2D and state-restored single-layer batches.
  Orthographic PcbDoc 3D is fail-closed until its projection can be verified
  without depending on an inaccessible View Options item.
- The renderer captures the exact native editor child (`TPCBView_GraphicalForm`
  or `SchView`), excluding Altium tool panels and surrounding chrome.
- `visual.inspect` binds those canvases to typed native semantic state and the
  exact source hash. The client creates zoom tiles, deterministic lint, an HTML
  gallery and hash-bound review/waiver receipts. `/v1/ui/snapshot.png` remains
  available during a busy UI job so an agent can see Altium loading or a modal
  error, while `/v1/activity` reports the machine-readable state.
- Native footprint inspection promotes only native property families that survive
  a fresh-process matrix. Unsupported counts are returned as `null`, never as
  an empty list masquerading as proof. Each untrusted family runs in a cold
  Altium process with a hard timeout and durable last-property marker.
- General-purpose publication remains gated. A fresh-process
  A native matrix proved two pad-only writer orders through exact save/close/reopen
  read-back when robot registration messages are omitted. All three robot-message
  variants deadlocked at their message call. The tightly scoped
  `library.writer_canary` therefore defaults to the verified no-robot sequence,
  edits only a disposable staged copy, and exposes no publication destination.
- Primitive-family and SchLib writer canaries also use disposable NTFS copies
  and exact save/close/reopen read-back. Region, embedded STEP/body and SchLib
  publication remain blocked until their separate native canaries pass.
- Fourteen state-restorable PcbLib layers are supported: Top/Bottom/Multi-Layer,
  Top/Bottom Overlay, Paste and Solder, plus Mechanical 9, 11, 13, 15 and 16.
- OutJobs are parsed and configured through typed generator profiles, then run
  through Altium's native OutputBatch processes. The acceptance fixture
  covers Gerber, NC drill and ODB++ generation with fresh-file hashes.
- The Altium PC does not need internet access.

## Reliability contract

- Every request and result is bound to the in-process plugin generation and
  native Altium process identity. Stale results from a prior generation are rejected.
- Native sessions are bounded by call count and age. Unsafe research probes use
  one cold Altium process per property family.
- Timeouts persist phase markers and pending-request diagnostics. Read-only
  operations may bootstrap and retry once; native mutations never retry after
  an ambiguous timeout.
- Every successful HTTP job includes a `_execution` envelope with maturity,
  complete/partial outcome, worker identities, source hashes, artifact hashes
  and blockers. Incomplete inspection is explicitly `partial`.
- PcbDoc layer batches compare complete native layer state before and after the
  batch. Blank or edge-clipped native captures fail the render quality gate.
- The production gate API adds a three-case native acceptance corpus,
  transactional mutation receipts, connected-content render metrics and
  timestamp-insensitive compile/manufacturing semantic contracts.
- Transaction publication supports deterministic fault injection at every
  publication boundary and recovery chooses rollback or commit from hashes.

## Layout

```text
src/etch_for_altium/    the etch CLI, the MCP server, the agent skills and offline IR tools
native/managed-plugin/  the in-process Altium plugin and the .NET tools (ProviderDataCli)
windows/                plugin install, launch, validation and packaging scripts; the installer
config/                 shipped policy and binding data the plugin and client read
generated/              the action catalogue and API surface (generated; see CONTRIBUTING.md)
schemas/                public JSON Schema contracts
fixtures/               canonical IR acceptance corpus, hashed assets and the NodeMCU sample
examples/               example action requests and a sample plugin server.json
scripts/                generators and maintainer tools
tests/                  local deterministic tests
docs/                   user guides and reference (index: docs/README.md)
```

## Install on Windows

`etch setup` (Quick start) runs the build/install steps below for you. By hand: build and install the
plugin while Altium is closed, configure its
loopback listener, then start Altium in the interactive Windows session:

```powershell
Set-ExecutionPolicy -Scope Process Bypass -Force
& '<etch checkout>\windows\build-plugin.ps1'
& '<etch checkout>\windows\install-plugin.ps1'
& '<etch checkout>\windows\configure-managed-http-listener.ps1' `
  -Mode Loopback -AllowedRoots @('C:\Etch')
& '<etch checkout>\windows\start-managed-altium.ps1'
```

The default endpoint is `http://127.0.0.1:8766`. Host-only mode requires TLS,
an exact client allowlist and a Windows Firewall rule generated by the same
configuration script. The portable Python client can run on Windows, macOS or Linux.

The plugin starts with no bootstrap document and requires no script
project or startup UI step. `windows/start-managed-altium.ps1`
requires PID-bound load/listener markers and HTTP health. An `X2.exe` process
without an accessible main window is never accepted as ready. A virtual machine
must have an unlocked, active console session for the interactive scheduled task;
session-0 launches are rejected.

## API and CLI

`etch actions [filter] [--family F] [--read-only]` lists every managed action (read/mutating, maturity, one-line summary).
`etch actions --live [--json]` asks the host instead (GET /v1/capabilities): the count per state, every action not
plain `available` with its reasons, and exit code 1 when an action is `unavailable-altium-incompatible` or its live
state differs from `generated/actions.json` (both named on the FAIL line). `available-test-only` rows (`test.host.*`)
are listed, never a failure; names on one side only are listed (`etch doctor` judges those). `etch doctor`'s
`versions` check compares states too: same names with another live state warn as `state-drift`.
`etch search [words] [--kind verb|action|tool] [--limit N] [--read-only|--writes] [--include-legacy] [--include-hidden]`
finds verbs,
native actions and raw host tools: the same rows as MCP `etch_search`. Each row carries `sig`, the name with its
required params (`pcb.query(expression, path)`); a pull/plan/apply set is one row (the prefix named once, `members`
such as `plan(path, plan_path)`). Rows not callable here (not promoted, or needing the private overlay in a build
without it) and legacy aliases are left out and counted per reason in `hidden` (`not_promoted`, `overlay_absent`,
`legacy`); `--include-legacy` shows the legacy aliases, `--include-hidden` every row. Legacy aliases (`outjob.apply`,
`variant.apply`, `draftsman.apply`, `library.plan`) still run for one release: `etch call` prints an
`ACTION_DEPRECATED` warning (also first in the job's `warnings`, with `replacement` and `next`), and describe shows
`deprecated: {replacement, then, removal}`. Use `design.outjob.plan`/`apply`, `design.variant.plan`/`apply`,
`design.draftsman.plan`/`apply` and `library.state.plan`/`apply`. Renamed actions and params (canonical names such as
`bom.check`, `project`, `out_dir`, `if_hash`; table in CLIENTS-AND-MCP.md, "Action and param names") work the same
way: the old name still runs until the next minor release and `etch call` prints `ACTION_DEPRECATED` or
`PARAM_DEPRECATED` on stderr; a param given under both names is refused with `ARGUMENT_INVALID`. A reply stays under the 32 KiB inline cap: rows beyond it count in `truncated` with `truncated_by`. `etch describe <name> [<name> ...] [--sections KEY ...]
[--verbose]` takes any of those names, a set's prefix (its members) or a direct tool (`etch_open`); several names
give `{count, results}`. With `--json` it prints exactly the `etch_describe` reply. The short form clips
descriptions and param help to 120 characters; `--verbose` adds the full texts, error codes and guarantees, and an
entry over about 4 KB drops its largest sections (named in `omitted`; `--sections` returns them). `etch describe <name>
--schema` (MCP `etch_describe sections=["schema"]`, the same JSON) prints only the typed JSON Schemas:
`{name, kind, schema: {$schema, params, result}}` (verbs included: `params` from their CLI
options); `result` is null for names whose reply is not catalogued yet (see
docs/MANAGED-API.md, "Typed action schemas"). Both share one implementation with the MCP tools, and `tests/test_cli_mcp_parity.py` checks that every
MCP tool, catalogue action and raw host tool has a CLI twin with the same parameter names (both directions; known
differences are listed there with a reason). The direct MCP tools take their param types from the same
argparse definitions (`etch_mcp_cli_schema`), so a CLI flag's type and choices are what MCP advertises.

Offline drift: `etch status --input <file> [--output F] [--cached-only]` is `etch drift` (MCP `etch_status` with
`input_path`). The library IR verbs also accept the MCP spellings: `release plan/review` and `import`
`--desired-bundle-path`, `release review --output-directory`.
How to explore an existing design step by step: the etch-review skill ([SKILL.md](../src/etch_for_altium/skills/etch-review/SKILL.md)).

- `GET /v1/health` — in-process plugin liveness
- `GET /v1/ready` — worker heartbeat plus exact AD version
- `GET /v1/capabilities` — actions and per-action maturity
- `GET /v1/openapi.json` — machine-readable public contract
- `POST /v1/jobs` — submit `{ "action": "...", "params": {...} }`
- `GET /v1/jobs/{id}` and `POST /v1/jobs/{id}/cancel`
- `GET /v1/jobs/{id}/artifacts` and `/v1/jobs/{id}/artifacts/{opaque-id}`

`etch status` (`value.loaded_build`) and `etch selftest` (`loaded_build`) report the worker build the
host actually loaded, read from `/v1/health` `worker.build` (the loaded assembly's build stamp, not the
install folder): `stamp` (`commit`, `dirty`, `kind`, `built_at`, `source`, `worker_version`,
`host_version`, `sha256`, `loaded_utc`) or `null` with a `reason` (health unreachable, no worker block,
worker not ready, no build stamp, commit unknown), plus `worker_generation` and `generation_rule`. The
generation counts worker loads per Altium process: 1 at startup, +1 per hot reload (a candidate that
fails validation included); an Altium restart (instance restart, host install) starts again at 1, so a
lower number than before means Altium restarted. `built_at` is the committer time (UTC) of the built
commit, stamped by `etch dev reload` / `build-plugin.ps1` (never the wall clock, so the same source builds
the same bytes); null for a build without a commit. `loaded_utc` is when the host loaded this worker; the
health worker block does not carry it, so it is read from `system.worker.status` (the value the
`etch dev reload` reply shows) and stays null with `stamp.loaded_utc_reason` when that read fails or names
another worker. `etch selftest` step `catalog parity` counts actions that exist only under the host's
test flag (maturity `available-test-only`, `test.host.*`) as test-only ("+N test-only"), not as
live-only; any other action on one side only fails the step. Error envelopes carry `error.http_status`
([ERROR-CODES.md](ERROR-CODES.md)).

With `etch`, use `etch doctor` / `etch status` for health and readiness,
`etch actions` / `etch describe` for capabilities, and `etch call` / `etch job`
for jobs. From Python, `etch_for_altium.managed_bridge.ManagedBridge` is the one
client of these routes. Results that can be far over the 16 MiB job reply
(`design.annotation_swap.inspect`) are written by the plugin to a file under
`<host work root>\_results\` and streamed to `<state dir>/results/` with a sha256
check (the host allows up to 2 GiB for these files, also when you set your own
`host_work_root` inside an allowed root; other artifacts stay at 256 MiB). `etch call` then prints them as `result` and names the file in
`result_file` (`local_path` is the local copy). A result over 16 MiB is not
printed: `result` is left out, `result_inline` is `false`, and stderr says where
the file is. Add `--inline` to print it anyway. The MCP `etch_call` and
`etch_exec_read` behave the same way, without `--inline`. Pass your own
`artifact_path` to keep the file on the host instead. The host keeps these
result folders (`_results\<job or key>\`) until `etch clean` removes them: each
one is a work slot of kind `result`, removed once it is older than
`--older-than` days (default 14), like any other stale slot. That covers the
host's work root and a `host_work_root` inside it (`C:\Etch\work\proj`); result
folders under a work root outside `C:\Etch\work` are not listed, so delete those
by hand.

Released actions include native liveness/capabilities; PcbLib and SchLib
enumeration; fail-closed footprint inspection; direct editor rendering; project
and ASCII OutJob inspection/configuration; native OutJob execution; project and
LibPkg-to-IntLib compile; render comparison; and reviewed baseline approval.
Specialized netlist, BOM, PDF, ERC and DRC actions perform fail-closed semantic
validation. The authoritative action and maturity catalog is generated from the
plugin at [`generated/actions.json`](../generated/actions.json).
`ir.migrate` performs deterministic, schema-aware desired-state migrations;
it defaults to dry-run and never overwrites either its source or an existing
destination.

Local library metadata additionally uses `library.template.validate`,
`library.template.plan`, `library.template.apply`, `library.schema.plan` and
`library.schema.apply`. These plugin actions provide hash-pinned
template inheritance, typed and locked parameter policy, canonical Component
IR create/update/no-op plans, and lossless versioned symbol/component/release
migrations. Apply is bound to the approved plan and input hashes, publishes
atomically with rollback, and requires target-schema readback. The native
acceptance run writes its receipt under `C:\Etch\evidence` on the host.

## Reusable circuit blocks

Reusable circuits use a versioned electrical block contract plus a separately
versioned PCB-room layout contract. The workflow supports repeated hierarchical
channels, explicit instances, native reusable-sheet symbols, parameter and
port binding, logical component identity, orthogonal rotation, bottom-side
mirroring, strict local/port/global net mapping, ownership-aware updates and
transactional native room replication. See
[`REUSABLE-BLOCKS.md`](REUSABLE-BLOCKS.md).

## Complete project scaffolding

`project.scaffold.plan` and
`project.scaffold.apply` accept the strict
[`project-scaffold.schema.json`](../schemas/project-scaffold.schema.json) contract.
The IR configures project hierarchy and net naming, all 17 ERC connection-matrix
rows, project/document class generation, project parameters, SchDoc sheet size,
orientation, border, title block and template, ports, net labels, child-sheet
symbols/entries, signal harnesses/connectors/entries, PCB copper stackup and
typed design rules. Binary SchDoc/PcbDoc/OutJob documents are copied from
explicit trusted templates or, when a document names no `template`, created by
Altium itself (its own new-document route, then a native save-as); no synthetic
Altium binary is invented. Sheet format and board outline are applied the same
way in both cases. PcbDoc scaffold entries carry an explicit polygonal outline
and are initialized through Altium's native board object model before the
project is compiled. Later managed PCB and OutJob plans own their detailed intent.

Lengths may be written in mm: `vertices_mm: [[0, 0], [50, 0], [50, 30], [0, 30], [0, 0]]`,
a unit string (`"at": ["30mm", "20mm"]`, `"offset": "200mil"`), or the older
`*_nm` integers. The schema accepts all three, and every client path (`etch call`,
the MCP passthrough, the CLI) sends the expanded `*_nm` form, so plan and apply
hash the same whichever form or entry point you use.

Within one schematic sheet, named connectivity is authored with net labels.
Ports and sheet entries are reserved for hierarchy boundaries. Altium keeps a
strict segment-interior crossing electrically separate when neither wire has a
vertex there and no junction exists; endpoints, vertices, collinear overlap and
explicit junctions connect. The native crossing canary verifies both the
compiled nets and the Altium-authored SVG/PNG render.

Apply uses a private staged directory, mutates through native APIs, reads
every promoted family back from Altium, compiles the exact `.PrjPcb`, and only
then atomically publishes a new destination directory. It cannot merge into or
overwrite an existing project. Native acceptance is exercised by the managed
schematic, PCB, ECO, rules and production-feature test scripts.

Altium stores `ClassGenNCAutoScope` as a native enum rather than arbitrary text;
the released schema therefore permits only the observed safe value `None`.
Unsupported values are rejected before Altium opens the project. Harness
definition files themselves remain template-based project documents; promoted
native creation covers schematic harness connectivity and graphics.

## Design data, board setup and the enclosure loop

- **`etch export`** normalizes one `design.state.inspect` read into `org.etch.design-export`:
  components keyed by designator (comment, footprint, library ref, user parameters, PCB-side parameters, fitted,
  placement x/y/rotation/side/lock and height), nets as sorted pin lists in Altium's spelling (`R1-1`), grouped
  BOM lines, board outline, stackup, rules, classes, diff pairs and drill pairs. Host slot paths
  are dropped so two checkouts of the same design export identically. Cached by file content. Export 1.4.0
  uses the names of the editable formats (`copper_thickness_mm`, dielectric `thickness_mm` and
  `dielectric_constant`, drill pairs `start_layer`/`stop_layer`, rule kinds such as `Clearance`) and plain
  numbers with one unit per side: `_mm` on the board, `_mil` for schematic sheet positions. Saved, cached and
  snapshot exports of earlier versions (pins `R1.1`) are read in the current form, so `etch diff` across
  versions shows no spurious change. Pin filters (`--net R1-1`, `--part R1-1`, `--pin`, `--pad`) accept
  `R1.1` too.
- **`etch snapshot`** reads a project once with the catalogue's read-only actions (export scopes, schematic
  connectivity, per PcbDoc bulk copper and PCB connectivity) and stores the results on the client under a handle
  keyed on exactly the files staging uploads, the planned scopes, the host build and the Altium build (same
  files -> same handle, no Altium job; changed file -> new handle). Only a complete snapshot (all scopes ok,
  no missing library, no host-side drift) is reused; `--refresh` reads again and replaces it; `--prune
  [--keep N]` keeps the newest N per project. Failed scopes are recorded with their error and surfaced
  (`SNAPSHOT_SCOPE_FAILED`), never stored as empty; an empty export exits 1. `--snapshot H` or
  `ETCH_SNAPSHOT=H` puts etch in offline mode: `view`, `export`, `islands` and `snapshot --show/--scope/--list`
  read the stored data (MCP: `etch_exec_read` names `view`/`export`/`islands` with `snapshot_handle`), and every command that
  would need the host fails with `SNAPSHOT_UNSUPPORTED` (the client
  refuses to build a host connection). `etch describe <action>` prints what the catalogue states about side
  effects (modifies documents = the `mutating` flag; focus as worded in the description; it does not record
  documents outside the staging slot). `etch outputs --package` never writes into the local project unless
  `--allow-project-changes` is given (making a Fabrication/Assembly OutJob through Altium, adding a template OutJob
  or binding a medium changes the .PrjPcb). The project may also be a host .PrjPcb path.
- **`etch view`** prints one compact view of that export so a first read of a design fits an
  agent's context (a 4-layer test board, 242 parts / 154 nets: netlist 7 kB + parts 30 kB, placement 12 kB, versus 576 kB
  connectivity, 590 kB BOM and 5.3 MB placement for the raw reads). Kinds: `netlist` (one line per net: name, pin count,
  `U500-19` pins, as Altium writes them), `parts` (designator, value with `=Param` comments resolved, manufacturer part
  number, fitted, sheet, footprint), `placement` (x, y, rotation, side), `stackup`, `part DES`,
  `net NAME` (for each two-pin part on the net, the net on its other side) and `near DES --within MM`
  (centre distance, not edge clearance). Filters: `--sheet`, `--net`, `--part` (case-insensitive
  globs) and `--fitted-only`; `--format text|tsv|json`. It uses the cached export (same key as
  `etch export`), or a saved export `.json` given instead of the project (no host needed). The sheet
  is the owning SchDoc reported by the BOM read (export 1.1.0); older cached exports have none and
  `--sheet` then asks for `--no-cache`.
- **`etch diff`** writes each revision's project folder (Git LFS resolved) under
  `~/.cache/etch/revisions/<commit>`, exports it and reports parts added/removed/changed,
  moved parts, net pin changes, BOM line changes and board sections that changed. Rotations compare
  modulo 360 (Altium saves 360 as 0, which is not a move). Component parameter changes are listed per
  parameter: added, removed and changed, both for the schematic/BOM parameters (`parameters`) and for the
  parameters the PCB component holds itself (`pcb_parameters`, for example those an ECO "parameters synced"
  change writes). The diff schema is `org.etch.design-diff` 1.5.0; PCB parameters are compared only when
  both exports carry them (export 1.3.0, `board.pcb_parameters_reported`; `pcb_parameters_compared` says
  whether they were), so a diff against an older cached export does not report every part losing them.
  `--against OTHER.PrjPcb` compares the project as it is with a second project (local or host path, for example a
  copy with a planned change) instead of git revisions. `--review DIR` also writes one review artifact into a local
  directory, read-only on both boards: `review.html` (inline CSS, no external assets), `review.json` (schema
  `org.etch.review-artifact` 1.0.0: the semantic diff summary, the copper route delta keyed on Altium's geometry
  id, the DRC delta from Altium's batch DRC on both boards, the focus and the image list with hashes) and six PNGs
  with fixed names (`before-2d.png`, `before-bottom.png`, `before-3d.png`, `after-...`). The 2D renders focus the
  changed parts and nets with Altium's own dim highlight (`InComponent('R3') Or InNet('SDA')`: the changed objects
  drawn normally, everything else dimmed by Altium; before: removed/moved/changed parts and nets with removed copper,
  after: added/moved/changed parts and nets with added copper); the Bottom Layer render is Altium's single-layer
  mode of the same highlight; the 3D isometric view is not highlighted. Renders keep Altium's current view colours
  (PNG optimisation is lossless; `--review-size WxH`, default 1200x800). The artifact carries no host or local
  paths, job ids or timestamps. A focus that matches nothing on one side renders that side plain. A DRC that fails
  on one side is reported (`drc.available: false` with the error code) and the rest is still written.
- **`etch board pull|apply`** round-trips a PcbDoc's board setup through
  `<PcbDoc>.board-setup.json`, the inputs of the typed writers (`pcb.stackup.apply`, `pcb.rules.apply`,
  `pcb.connectivity.apply`, `pcb.impedance.apply`, `pcb.drill_pairs.apply`) in a short form: stackup
  rows name a layer by `name` (the board fills in `layer_id` and the Altium member name `layer_kind`; a
  long-form `layer_id` without `layer_kind` is deprecated), lengths
  with a unit (`"copper_thickness": "0.03556mm"`, `"gap": "0.1778mm"`; `mil`/`in`/`um`/`nm` accepted; a bare number such as `0.2` or `"0.2"` is
  refused with `BARE_LENGTH` naming the field, text that is not a whole nm with `QUANTITY_PRECISION`), the
  dielectric `thickness` and `dielectric_constant` as in Altium's Layer Stack Manager, rule kinds with
  Altium's names (`Clearance`, `MaxMinHoleSize`), class kinds `net`/`component`, and no defaults
  (`scope1`/`scope2` `All`, `enabled` true, empty `comment`, `inverted` false, the one substack of a
  single-stack board) or nulls. The 1.8.0 form (`*_nm` integers, `height_nm`, kebab-case kinds such as
  `max-min-hole-size`, `upsert-net-class`) stays valid input; etch expands either form to the writers'
  shape before it compares or sends anything. A net class row carries `enabled: false` when the class object is
  disabled (pull) and `upsert-net-class` takes an optional `enabled` (omitted = unchanged, a new class is enabled;
  the plan effect shows `enabled_before`/`enabled_changed`). A class's enabled state is session-only in Altium (the
  saved PcbDoc has no field for it), so `enabled: false` is refused at plan time with
  `NET_CLASS_ENABLED_NOT_PERSISTED`, by `etch board plan` offline before any section is planned and by the plugin
  plan alike; use rule scope instead. `enabled: true` and omitted are unchanged. For example:

  ```json
  {"name": "Top Layer", "copper_thickness": "0.03556mm",
   "dielectric": {"material": "FR-4", "thickness": "0.32004mm", "dielectric_constant": 4.8}}
  {"name": "Clearance", "kind": "Clearance", "properties": {"gap": "0.1778mm"}}
  ```

  Apply compares section by section (allowing the native 2.54 nm grid)
  and calls only the writers whose section changed. A rule's `priority` (1 = highest within its
  kind) is written and read back: the writer re-adds the rules of that kind in the requested order
  (Altium exposes no priority setter) and compares the stored order after save/reopen. A rule
  without `priority` keeps its place (a new one lands at the top of its kind), so give priorities
  when scopes overlap (an InRegion rule must outrank the board-wide one). Priorities are checked offline
  before any write: within a kind each stated priority is 1..n (n = rules of that kind after the apply,
  kept board rules included) and used once, else the plan refuses with `RULE_PRIORITY_INVALID`. The
  stackup compare treats a dielectric type 0 read back as an absent type and ignores `is_stiffener: false`,
  so a matching stackup plans no change. A rule is compared the way `pcb.rules.apply` rewrites it: a property
  the file leaves out counts as the writer's default (`impedance_driven` false, `check_connected_copper` true,
  `relief_entries` 4, `via_style` through-hole, ...), so a board read back at that default plans no write and any
  other value does; width `min/preferred/max_ohm` without `preferred_ohm` are kept by the writer and not compared.
  A scoped Width rule (scope other than `All`) that leaves `check_connected_copper` at that default while a
  competing enabled Width rule that also matches its objects sets it false gives a `RULE_WIDTH_CCC_DEFAULT`
  warning (never an error; exit code, plan and emitted files unchanged) in `etch board apply` and in
  `etch design compile` (`warnings` in its summary, with both rules' source lines): with the check on, DRC judges
  connected-copper groups and a region or component term may never take the pads it was written for. Overlap is
  judged from the `InNet`/`InNetClass` terms of `scope1` (`All`, no net term or `Not` = may match anything). Fix:
  state `check_connected_copper` explicitly on the scoped rule; the default stays true.
  Board classes the file does not list (the ECO's per-sheet component classes) are reported `board-only`, not as
  a change. A section absent from the file
  (no `rules` key, say) leaves that part of the board untouched; an explicit empty list `[]` means
  "remove what etch may remove". A rule missing from a present `rules` list is removed only when etch created it
  (a `board-rule` row in the project state `<project dir>/.etch/state.json`, written by `etch board apply` for every
  rule it creates; see [FORMATS.md](FORMATS.md#project-state-file)) or the file names it under `remove_rules`; a
  native or user-made rule stays with a `BOARD_RULE_KEPT_NATIVE` warning (a state with no rows for the board warns
  once that nothing is removable by omission). Even an owned rule stays when it is one of
  Altium's default-named rules (the catch-all `PlaneConnect`, `PolygonConnect`, `Clearance`, `Width`, ...: they stay
  even when the file declares other rules of their kind) and the last rule of a kind Altium re-creates on
  save/reopen (NetAntennae, ShortCircuit, ...); a `BOARD_RULE_KEPT_NATIVE` warning names each kept rule (edit it
  instead). To remove a default-named rule, name it under the top-level `remove_rules` list
  (`"remove_rules": ["PlaneConnect"]`): a name must not also be declared under `rules`, and the file needs a
  `rules` section. A name that is not on the board (already removed) is a no-op with a `remove_rules: not on the
  board` warning, so applying the same file twice changes nothing. A named rule is removed while another rule of
  its kind stays on the board; naming every rule of a kind Altium re-creates on save/reopen is refused (edit the
  rule instead, or declare another rule of that kind). Classes and impedance profiles are only upserted; at the board's layer count the stackup names
  must match, a different row count adds/removes unused mid and plane layers (new rows give
  `layer_kind`; a used layer is refused with `LAYER_IN_USE`). Rule kinds the writer cannot author are
  listed as `unmanaged_rules` and never touched. When the recorded rows change, the summary carries the new
  `state_hash` (the state file's `content_hash`).
  The project may also be a host `.PrjPcb` (`C:\...`, like `etch outputs` and `project complete --prjpcb`):
  it is used in place, nothing is staged or pulled back; `--pcb` takes a project-relative name or a host
  PcbDoc path (without it the one PcbDoc the project lists is used), and `--file` defaults to
  `<PcbDoc stem>.board-setup.json` in the current directory, e.g.
  `etch board apply 'C:\Etch\work\B1\B1.PrjPcb' --file ir/B1.board.json`.
- **`etch board place`** writes the placement and rooms of a compiled Board (`Place(...)`, `Room(...)`,
  see [docs/ECAD-IR.md](ECAD-IR.md)): `--placement <board>.placement.json` (status `declared`) and/or
  `--rooms <board>.rooms.json` and/or `--pours <board>.pours.json`, as `etch design compile` emits them. etch pulls the PcbDoc (`design.pcb.pull`
  into a fresh `<PcbDoc dir>\_etch-place\<stem>.<utc>.pull` folder), binds the declared files to the pulled
  board, plans with `design.pcb.plan` and, without `--dry-run`, applies that plan by `plan_id`
  (`design.pcb.apply`). Binding fills each move's `from` with the pulled position, rotation and side; a part
  already at its target (position within 1 nm per axis, the planner's `HALF_NATIVE_UNIT_NM`, so Altium's readback
  rounding is no move; rotation compared modulo a full turn) drops out. A designator the board lacks, one
  that matches twice, one moved twice or a side other than `top`/`bottom` is refused. Rooms bind to create
  or shape update, their component classes to create or add/remove members; an unknown member, a room bound
  to another class or a create-only field that differs from the board (layer, confinement, lock, enabled) is refused.
  A move whose part origin lies outside the pulled board outline is refused with `BOARD_PLACE_OFF_BOARD`. Only the
  origin point is tested: part extents and rotation are not checked, board cutouts are not checked, and an outline
  with arcs is tested by its bounding box. Without an outline, an origin with |x| or |y| above 100 in (2540000000 nm)
  is refused with `BOARD_PLACE_OUT_OF_RANGE`; this is a sanity limit, not Altium's workspace frame. Moves checked
  without an outline add the warning `BOARD_OUTLINE_UNAVAILABLE` to the reply (`warnings`, printed first). A read-only PcbDoc
  is refused with `PCBDOC_READ_ONLY` before any Altium write.
  Pours (`Pour(...)` in `Board.pours()`) bind by polygon address, then by name: a missing pour is a create
  (polygon plus `polygon-manager` order), a pour whose net, layer, boundary or settings differ is an update and an
  equal pour drops out. A net or signal layer the pulled board lacks (`POUR_NET_UNKNOWN`, `POUR_LAYER_INVALID`), a
  name held by several polygons (`POUR_AMBIGUOUS`) or a file that is not `org.etch.pcb-pour-plan`
  (`POUR_PLAN_INVALID`) is refused.
  When nothing differs the command prints `placement, rooms and pours already match` and writes nothing. Project
  handling is that of `etch board apply`: a local `.PrjPcb` is staged and pulled back after an apply, a host
  `.PrjPcb` (`C:\...`) is used in place. MCP: `etch_board` `mode=place` with `placement`, `rooms` and `pours`.
  For example `etch board place B1.PrjPcb --placement ir/B1.placement.json --rooms ir/B1.rooms.json --dry-run`.
  Test option (hidden): `--fault-after first-setter|after-repour` passes the Worker's `design.pcb.apply` `fault_after` through (rollback tests only).
  `first-setter` fails after the first native setter; `after-repour` fails after the move/route repour repoured at least one pour, before
  the save (an apply that repoured none fails `PCB_APPLY_FAULT_NOT_REACHED` and rolls back). Any other `fault_after` is refused
  `400 PCB_APPLY_FAULT_INVALID` before the journal or the board is written.
- **`etch state restore <project> [--pcb <name>] [--snapshot <path>]`** recovers the project state file after a failed
  `etch board place` whose PcbDoc rolled back but whose state restore failed (the error then says `pre-apply state kept at ...`).
  That apply keeps the pre-apply bytes as `state.pre-apply.json` and a journal `state.restore-journal.json`
  (org.etch.state-restore-journal: snapshot sha256, rolled-back PcbDoc sha256, error code) beside `.etch/state.json`
  (remote mode: beside its client working copy). The command writes the snapshot back only when its bytes hash to the
  journal's snapshot_sha256 and the PcbDoc still hashes to the journal's pcbdoc_sha256, then removes both files;
  otherwise it refuses and writes nothing: `STATE_RESTORE_NO_JOURNAL`, `STATE_RESTORE_SNAPSHOT_MISSING`,
  `STATE_RESTORE_SNAPSHOT_MISMATCH`, `STATE_RESTORE_PCBDOC_CHANGED` (then re-read the board with `etch board place --dry-run`).
  Project handling is that of `etch board place`. For example `etch state restore B1.PrjPcb`.
  `--status` reads only: whether a journal is kept, the snapshot path with its recorded and actual sha256, the
  journal's PcbDoc sha256 against the current one, and what a restore would do (`would`: `restore`, `refuse` with
  the `refusal` code, or `nothing`). `--discard` lists the journal + snapshot (path, sha256) and removes them only
  with `--yes` (the state file is never touched); with nothing kept it refuses with `STATE_RESTORE_NO_JOURNAL`.
  `--json` for all three. MCP: `etch_state` with `mode=restore|status|discard` (`yes` for discard).
- **`etch mcad export|import`** is the Altium side of the enclosure loop; the mechanical CAD side is a
  separate tool. The contract is [docs/MCAD-EXCHANGE.md](MCAD-EXCHANGE.md): mm from the
  board origin; outline with arcs, board cutouts, holes, component placement/height/footprint
  bounds, keepouts, plus a board STEP with holes (the stock Assembly OutJob's STEP outputer with a
  per-run hole override, `pcb.mcad.export_step`; no OutJob is edited). Import
  writes outline, cutouts, free-pad mounting holes, keepout regions and height zones (room +
  max-height rule) as mcad-owned objects;
  each section in the file replaces only mcad-owned objects, and re-importing is a no-op.
  `etch mcad import` also takes a host `.PrjPcb` (`C:\...`) like `etch board`: used in place, nothing
  staged or pulled back; `--pcb` is project-relative or a host PcbDoc path (without it the one PcbDoc the
  project lists; none or several refuse), e.g.
  `etch mcad import 'C:\Etch\work\B1\B1.PrjPcb' ir/B1.mcad.json --only outline`. `etch mcad export`
  still needs the local project.
- **Multi-board writes: off by default.** Mutating `multiboard.*` actions are refused unless
  `server.json` sets `multiboardWritesEnabled`, and `etch project complete` stops on a multi-board `board.json`.
  Notes: a child connector needs the component parameter `System` = `Connector`; modules match
  child projects by their `SourceId` parameter.

## PCB desired state and automation

The versioned [`pcb-ir.schema.json`](../schemas/pcb-ir.schema.json) covers board
geometry, stackup/materials/impedance/vias, components and placement, rooms and
classes, copper/routing primitives, polygons/planes, differential pairs and
xSignals, rules, overlays, 3D/mechanical constraints, variants and fabrication
objects. The API includes loss-reporting inspection, structured compile
diagnostics, schematic-to-PCB ECO planning/verification, sheet-aware placement,
overlay policy, DXF normalization, advanced stackup validation, construction
planning, focused DRC render requests, and mechanical/fabrication gates. Native
mutation is promoted per family only after staged native read-back. See
[`PCB-AUTOMATION.md`](PCB-AUTOMATION.md).

`design.check` produces the cross-document design status report from native
project compilation, typed PCB geometry plausibility, schematic-to-PCB ECO,
PCB DRC, scoped Messages rows, verified child-board manifests and MbaDoc
collision validation. `etch digest --design`, `etch query --design`, and
`etch review-queue` turn that hash-bound report and native captures into bounded
agent surfaces without requiring Altium or resolving VM-local paths.

Native PCB topology is available through `pcb.routing.topology.*`,
`pcb.planes.*`, `pcb.teardrops.*` and `pcb.testpoints.*`. The implementation
uses hash-bound desired state, durable ownership, rollback and exact
safe-save/close/reopen verification; it never replaces unowned copper. Its
production gate runs on the maintainers' Altium test host.
`pcb.copper.inspect` is the read-only bulk copper view for analysis (EMC, SI,
clearance): every pad, via and the board outline in mm (`frame` board origin
by default, or `absolute` like `pcb.query`), with board layer names, plane and
removed-pad layers, filters (`layers`, `nets`, `designators`, `region_mm`) and a
`limit` + `truncated` flag.
Native drill-pair and backdrill desired state is exposed through
`pcb.drill_pairs.inspect/apply`; a create/no-op/update/delete gate on the
maintainers' Altium test host covers it.

## Rendering

`render.pcblib` accepts one `footprint` or a `footprints` array. `views` accepts
`2d`, `top`, `bottom`, `front`, `back`, `left`, `right` and `isometric`.
`layers` accepts the fourteen released layer names above. A batch is checkpointed
after each component and resumes after a plugin restart if its source hash
and request signature still match. Every job writes PNG QA metadata, a JSON
manifest and an HTML gallery.

`render.compare` requires an identical capture set and checks blank images,
content bounds and perceptual hashes. `render.approve_baseline` copies only
hash-verified native captures and creates an explicit review receipt.

`render.schlib` accepts one `symbol`, a `symbols` array, or no selection to
render the whole library. It reads the native part count and renders every unit
of multipart devices; no part is silently omitted.

The plugin sets camera direction, projection and fit through native editor
APIs and verifies the resulting native state before capture. Rendering never
uses fixed screen coordinates or an unverified click as acceptance evidence.

Single-layer jobs select the layer natively, verify
`IPCB_Board.CurrentLayer` and `LayerIsDisplayed`, capture, and restore all fourteen
released visibility flags in a `finally` path.

## Output jobs and fabrication

`outjob.inspect` normalizes named containers and numbered generators.
Recognized typed families are Gerber, Gerber X2, ODB++, IPC-2581, NC drill,
pick-and-place, test-point, BOM, PCB print and schematic print.

To check a generated fab package against the board it came from, run `etch cam compare PCB --fab DIR`
(netlist compare of the Gerber copper and NC drill against the board's pads; see the `etch pcb` section).

`project.configure_outjob` creates a new `.OutJob`; it never overwrites the
source or destination. A trusted template must already contain every requested
generator because Altium's serialized generator records are version-specific.
The API enables/disables and routes generators, supports per-generator
containers, a project-relative output path and variant, and allowlisted Gerber,
pick-and-place and test-point settings. It parses the written file again and
fails on any enable-state mismatch. See
[`examples/configure-fabrication-outjob.json`](../examples/configure-fabrication-outjob.json).

`outjob.run` focuses and conditionally compiles the exact `.PrjPcb`,
focuses the project-owned OutJob editor, supplies the exact `OutputMedium`, and
uses Altium's documented `WorkspaceManager:Print` or
`WorkspaceManager:GenerateReport` OutputBatch process. The source is not
modified; only fresh generated files are accepted and SHA-256 recorded.

## Project and library compilation

`project.inspect` uses `IWorkspace.DM_OpenProject` and `IProject` document
enumeration. `project.compile` and `library.compile_intlib` call the focused
project's native `IProject.DM_Compile`; no Project-menu automation is involved.
Before compile the worker clears the native output stream. Project compile
requires a positive native return or an already-compiled
`DM_NeedsCompile=false` state, plus no fresh Altium error messages. IntLib
compile additionally requires a new non-empty `.IntLib` and records its SHA-256.

## Transaction planning and publication

The design-state API provides a generic Terraform-style resource graph for
PcbLib, SchLib, SchDoc and PcbDoc work. `design.state.inspect`,
`design.state.diff`, `design.state.plan` and `design.state.apply` implement
ownership, protected deletion, conflict detection, dependency ordering,
property-level diffs, ignored manual properties, capability/completeness-blocked
operations, stale-input hashes and durable apply receipts. The full schematic
IR includes connectivity, hierarchy, buses, harnesses and annotations/graphics;
stable connectivity contracts provide a separate net-membership gate.
See [`DESIRED-STATE.md`](DESIRED-STATE.md). Native mutation remains
promoted per resource family only after staged native save/reopen/read-back.

The same engine supports schematic-level multi-board projects. An `mbsdoc`
graph relates child `.PrjPcb` projects, nested subassemblies, board interfaces,
physical connectors, harness ends/contacts/conductors, bundles, shields,
splices and differential pairs. Cross-board contracts include the connector
BOM identities and physical mating pin maps. PCB layout remains deliberately
outside this IR revision.

`multiboard.materialize_schematics` turns that contract into deterministic
assembly SchDoc IR, per-board endpoint overlay IR, and JSON/CSV harness pin
maps. It preserves explicitly ignored manual geometry across regeneration.
The managed multi-board tests copy their fixtures to local NTFS, compile the
child projects and require zero native schematic or assembly blockers.

The release-scale managed API gate (a maintainer test-host script, not shipped)
covers IR component authoring, native project compile and Difference/Change ECO,
project variables, PCB grids/stackup/rules, DRC, Draftsman PDF, variant OutJob,
native editor views/single-layer captures and typed SchDoc/PcbDoc readback. It
writes one hash-bound aggregate receipt and can reuse an already passing ECO
receipt only during development. Direct CAD capability
discovery is separately rerunnable through `pcb.exchange.discover` without
opening the Importer Manager dialog.

Native SchDoc inspection reads components/pins, wires, junctions, labels,
ports, power ports, no-connect markers and parameters, plus compiled wire/bus
connection arrays. A complete first-level native object-ID census fails closed
when an unpromoted object type is present. Staged SchDoc writer canaries prove
wire, junction, net-label, port, power-port and no-connect round trips without
publishing; productive schematic apply remains blocked for unproven families.

## IBIS file check

`etch ibis-check FILE.ibs [--component NAME] [--pins 1,2,3] [--json]` reads an IBIS file on this machine (no host)
and prints its `[Component]`, `[Model]`/`[Model Selector]` names and `[Pin]` table size. Errors: a pin whose model
has no `[Model]` or `[Model Selector]` (`POWER`, `GND`, `NC` and `CIRCUITCALL` are reserved), a pin named twice, and,
with `--pins`, a symbol pin without an IBIS `[Pin]` row; IBIS pins the symbol lacks are a warning. Exit code 0 when
clean, 1 with errors, 2 when the file cannot be read. Assign the checked model to a placed part with the `si_model`
operation of `schematic.component_links.apply` (see MANAGED-API).

## Symbol style lint

`etch lint LIBRARY.SchLib` pulls Altium's native state of the library and checks every symbol against the
drawing rules in [SYMBOL-STYLE.md](SYMBOL-STYLE.md): grid, pin length and side, pin anchoring, colours and
strokes, pin text, supply/ground placement, group spacing, smallest body, designator and comment anchors and
hidden metadata. `etch lint BUNDLE.json` checks a desired or pulled library bundle offline. Exit 0 is clean,
4 means violations (each with a rule id). The demo and golden symbol generators and the managed SchLib
writer run the same lint and refuse a symbol that fails it.

## Sheet layout lint

`etch lint SHEET.SchDoc --svg SHEET--sch-region-sheet.svg` reads a drawn sheet back through Altium
(`schematic.inspect` with primitives) and checks it against the sheet layout contract: wires at Small width,
everything on the 100 mil grid, net labels horizontal and on a wire, supply ports pointing up and ground ports
pointing down, and, from the SVG Altium's own painter exports for `etch render`, no text of one object over
another object's text or part body, no wire through a designator or comment, and a filled title block. Labels or
ports that are not at a wire end are warnings. Exit 0 is clean, 4 means violations. Without `--svg` the text
checks are skipped.

The same report carries advisory layout rows under `advisory` that never change the status or the exit code:
a designator or comment text over a part body, a pin, a wire or another text (`text-over-body`, `text-over-pin`,
`text-over-wire`, `text-over-text`), two overlapping part bodies (`body-overlap`), and a text whose autoposition
is off (`manual-position`). Each row names the kind, the sheet, the designators, a location in mil and a fix hint
(for example "move part X by >= N mil" on the 100 mil grid, or "drop designator_text offset_internal to let Altium
autoposition"). Pass `--symbols LIB.SchLib.observed.json` (a pulled or desired SchLib bundle) so part bodies and
pins are known; they are placed rotate-then-flip like Altium. Without it only the text-over-wire, text-over-text
and manual-position rows can fire. Text boxes are an approximation (anchor bottom-left, horizontal, 65 mil per
character, height font size pt x 10 mil), not Altium's font metrics; treat the rows as hints.

## Canonical footprint IR

The IR tool (`python -m etch_for_altium.ir_cli`) provides a deterministic, versioned footprint interchange format
using integer nanometres, integer microdegrees, stable primitive IDs, explicit
dimension provenance, content-addressed 3D assets and canonical SHA-256 hashes.
Its dependency-free validator checks references, exact numeric types, pad count,
pin one, body transforms, asset hashes, courtyard enclosure and silkscreen
clearance. Seven rerunnable golden fixtures cover 0201, QFN-68 EP, WLCSP-20,
FCBGA-1088, radial THT, USB-C and DF40 packages.

Footprint IR 0.2 adds exact pad-angle projection, typed fills/region holes and
an Altium-native property envelope on pad stacks, primitives and 3D bodies.
Unknown native properties are preserved in hashes/diffs and fail closed at any
writer that cannot set and read them back exactly.

The IR is an authoring/diff contract, not an alternate visual authority. Native
Altium save/reopen, inspection, editor renders and compilation remain the
release gates. See [docs/ECAD-IR.md](ECAD-IR.md).

The v0.4 library IR extends this to schematic symbols, complete component/BOM
identity and declarative library-release manifests. It encodes the project’s
symbol styling and pin-layout rules, explicit pin-to-pad maps, JLC sourcing and
hashed symbol/footprint relationships. See the "Generator IR" section of
[docs/LIBRARY-IR.md](LIBRARY-IR.md).

The whole-library state provider makes canonical
`org.etch.library-bundle` documents the desired state for any PcbLib or
SchLib ([field reference](LIBRARY-IR.md); `etch pull` writes the short form, the host plans with the full
form, and both carry one content hash). `library.import`, `library.refresh`, `library.state.plan`, `library.state.apply` and
`library.converge` run autonomously inside Altium with fail-closed loss reports,
hash-bound plans, staged PcbLib publication, backup-first SchLib transactions,
rollback, save/reopen re-export and an
empty-second-plan proof. The portable client and MCP server can stage bundles
and content-addressed STEP assets across a local or host-only connection without
changing semantic hashes. State carries a stable lineage and monotonic serial;
native operations are process-locked, identical applies replay from receipts,
and the optional local Git state backend publishes explicit artifacts using an
atomic expected-HEAD compare-and-swap. See [docs/ECAD-IR.md](ECAD-IR.md).

`library.validate_component` compares one manifest with native SchLib/PcbLib
objects. It fails closed on missing pins, geometry/electrical mismatches,
unverified footprint association or absent mapped pads.

The compact production-hardening and memory fixture is the pinned open-source
NodeMCU Altium project under `fixtures/open-source/nodemcu-devkit`. Canaries
verify its upstream hashes, copy it to a disposable allowlisted directory, and
never save into the vendored source. A soak run on the maintainers' test host
checks repeated compile/inspect memory slopes, worker stability, bounded Messages
artifacts, and native document/project cleanup.

## Native project environment and Git

The managed API exposes project-template variables through
`project.parameters.inspect/apply`, filtered native Messages-panel snapshots
through `workspace.messages`, explicit verified cleanup through
`workspace.messages.clear`, and PCB units plus standard, Cartesian and radial
grids through `pcb.grids.inspect/apply`. Every managed job also carries parsed
native message counts and bounded samples so errors remain visible to an agent
even when an action-specific result omits diagnostics; larger captures spill to
a hash-verified JSON artifact. PCB units default to
millimetres. All mutations are exact-path and hash bound and require native
save/readback.

`vcs.initialize`, `vcs.stage`, `vcs.commit`, `vcs.inspect`, `vcs.revert`,
`vcs.update` and `vcs.push` drive Altium's installed Git provider and typed VCS
objects; they never shell out to Git (only the read-only `git_refs` block of
`vcs.inspect` does). Local repository creation, explicit
stage/commit, modified-file detection and revert have a disposable native canary
receipt (under `C:\Etch\evidence` on the host). Update and implicit push fail
immediately with `VCS_REMOTE_REQUIRED` when the project has no upstream.
On Altium 26.12 a local bare repository works as the push upstream (for
example a `.git` folder on the same machine); SSH/HTTPS upstreams are not
live-proven yet.

Branches, tags, fetch and pull: Altium's typed VCS API has no ref operations, so
`vcs.refs.plan` / `vcs.refs.apply` run the installed Git executable (PATH, the Git
for Windows default location, or `ETCH_GIT_EXE`) with a fixed argument list, no
shell, and no prompts (no credential or sign-in window can appear; a remote that
needs credentials fails with a typed error). Remote URLs and Git errors never carry
credentials (`https://***@host/...`). `vcs.inspect` adds a read-only `git_refs`
block: current branch, HEAD, upstream with ahead/behind, branches, tags (annotated
or not) and remotes.

```bash
etch call vcs.refs.plan --params '{"project_path": "C:/work/demo/Demo.PrjPcb", "operation": "branch.create", "name": "rev-b"}'
etch call vcs.refs.apply --params '{"project_path": "C:/work/demo/Demo.PrjPcb", "operation": "branch.create", "name": "rev-b", "expected_plan_hash": "<plan_hash>"}'
```

| `operation` | Fields | Refuses with |
|---|---|---|
| `branch.create` | `name`, optional `start_point` (default HEAD) | `VCS_BRANCH_EXISTS`, `VCS_REF_NAME_INVALID` |
| `branch.switch` | `name` | `VCS_WORKING_TREE_DIRTY`, `VCS_UNSAVED_DOCUMENTS`, `VCS_CHANGES_OPEN_PROJECT_FILE`, `VCS_ALREADY_ON_BRANCH` |
| `branch.delete` | `name` | `VCS_BRANCH_IS_CURRENT`, `VCS_BRANCH_NOT_MERGED` (no force delete) |
| `tag.create` | `name`, `message` (annotated only), optional `target` | `VCS_TAG_EXISTS` (tags are never moved), `VCS_GIT_IDENTITY_REQUIRED` |
| `tag.delete` | `name` | `VCS_TAG_NOT_FOUND` |
| `fetch` | optional `remote` (default: the branch's upstream remote, then `origin`) | `VCS_REMOTE_NOT_FOUND`, `VCS_FETCH_FAILED` |
| `pull` | none (the current branch's upstream) | `VCS_NO_UPSTREAM`, `VCS_PULL_NOT_FAST_FORWARD`, plus the switch refusals |

The plan reports `applicable` and a typed `refusal` instead of failing; apply re-plans
and refuses a changed plan with `VCS_REF_PLAN_STALE`. A switch or pull closes only
the open documents whose files change, runs Git, and reopens them natively (the
result lists each reopened document with its modified flag). Untracked files do not
block a switch. Pull fetches and then only fast-forwards: it never merges, rebases
or pushes, and a diverged branch is refused with nothing in the working copy changed.
`vcs.push` is unchanged and stays on the guarded native route.

