# Changelog

All notable changes to etch are listed here. Versions follow the Python package, the plugin and the worker,
which always share one version number.

## Unreleased

- `etch setup` (and so the release installer) no longer skips the plugin when Altium loads another build
  than the one its install receipt names, for example after `etch dev install`. Before, it logged
  "already installed … skipping" and Altium stayed on the dev build until `etch setup --force`. If the
  registry cannot be read, setup trusts the receipt as before and logs why. `etch doctor` on the host has a
  new `plugin` row: ok when Altium loads the installed release, a warning naming the active build when not.
- `work.inventory` no longer lists the slots of the work root's own `_results` twice. `etch clean` showed
  them twice and counted their bytes twice, and so did the `work root` size in `etch doctor`. The client
  now also counts each slot once when an older host sends the doubled list.
- MCP: no tool reply is sent inline above 16 MiB. `etch_export` of a large board, `etch_exec_read` of a big
  inspection or a job result the host wrote to a file now come back as `result_file` (local path, bytes,
  sha256), `result_inline: false` and a short summary; the full reply is in
  `<state dir>/results/mcp/`. If that file cannot be written the tool fails with `RESULT_TOO_LARGE`.
- `etch clean` now also removes job result folders (`<work root>\_results\<job or key>\`) older than
  `--older-than` days (default 14); they were never removed before. Only plain folders directly below
  `_results` qualify; links are refused.
- A job result file over 256 MiB now downloads when the client sets its own `host_work_root`
  (for example `C:\Etch\work\proj`): the host allows 2 GiB for `_results` files under any work root
  inside an allowed root, not only under its own. Before, such a call failed with `ARTIFACT_TOO_LARGE`
  after the job had run. `etch clean` also lists the result folders of a work root inside `C:\Etch\work`.
- `etch upgrade check` from a remote client now stops at once with `UPGRADE_HOST_SSH_MISSING` (and a hint
  naming `ETCH_HOST_SSH`) when no developer ssh target is set or `ssh` is not on PATH. Before, it ran for
  about 7 minutes and then failed in the pose matrix with a raw `ValueError`. Errors that carry their own
  hint now print it.
- A library bundle whose `schema` is a name etch does not know is still refused with
  `LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED`, but the message now names the schema and version found and the
  expected `org.etch.` form, and the error carries a hint (before, the message was only the file path).
  The CLI prints a hint from an error's details.
- MCP `etch_digest` and `etch_query`: a schematic report without `index_path` is now refused with
  `ARGUMENT_REQUIRED` naming `index_path` (before, every such call returned `INVALID_REPORT`, even for a
  missing report file). The index cannot be derived from the report, so the tool descriptions now say that
  `index_path` is needed unless `design` is true.
- Upgrade-gate baseline (`config/upgrade-gate-baseline.json`) refreshed from the 1.8.0 release host (plugin
  zip sha256 72f095dc…): only the host, worker and provider-data hashes changed; the 285 capabilities and
  11 native modules are unchanged.
- `pcb.connectivity.inspect`: when a net's `track_length_mm` is null, `routed_length_reason` points at
  `track_length_reason`.
- New `test` extra: `pip install -e ".[test]"` installs what the test suite needs (pytest, PyYAML).
- Removed an unused SchLib writer helper.

## 1.8.0 (first public release)

First public release of etch for Altium Designer as its own repository.

### Added

- **Plugin** inside Altium Designer with an authenticated HTTP job service; all Altium API work runs on
  Altium's UI thread.
- **Client:** the `etch` CLI and the `etch-mcp` stdio MCP server (Python 3.11+). The wheel on the GitHub
  release is self-contained: it carries the action catalogue, the host scripts and the selftest library, and
  pulls in Pillow and `resvg-py` at install time; nothing is downloaded at run time.
- **Windows installer** (`etch-for-altium-setup-<version>.exe`) with its own Python, the plugin zip, an
  unattended mode, rollback on a failed upgrade, and a choice of agent access mode
  ([docs/INSTALL.md](docs/INSTALL.md)).
- **Local and remote mode:** etch on the Altium PC (`etch setup --plugin-zip`), or on another machine over
  HTTPS with a pinned certificate, a token, signed requests and a client allowlist
  (`etch setup --allow-remote`, `etch setup --connect -`, `--add-root`, `--revoke-remote`).
- **Library workflow:** `etch new` (an empty SchLib, or a PcbLib from a template), IPC footprint generation
  (`etch ipc`), pull, edit and apply of library bundles, native renders, quality checks, and 3D model
  alignment with receipt-bound apply (`etch model inspect|preview|apply`).
- **Design workflow:** compile, ERC and DRC (`etch check`), ECO both ways (`etch eco`), output jobs
  (`etch outputs`), the daily round trip (`etch sync`), design export and compact views (`etch export`,
  `etch view`, `etch trace`, `etch islands`, `etch spice`), semantic diffs between git revisions
  (`etch diff`), board setup as JSON (`etch board`), the MCAD round trip (`etch mcad`), schematic sheet books
  (`etch sheets`), copper queries (`etch pcb gaps|net|clearance|pair|...`) and offline snapshots
  (`etch snapshot`).
- **In-Altium sync:** each save exports the document in the background (on by default, switchable in the
  panel), plus an **etch status** panel and a **Sync to etch** command ([docs/IN-ALTIUM-SYNC.md](docs/IN-ALTIUM-SYNC.md)).
- **MCP server** with a compact default tool list: direct daily tools (`etch_status`, `etch_pull`,
  `etch_apply`, `etch_check`, `etch_render`, `etch_find`, `etch_show`, `etch_plan`, `etch_review`), one
  searchable catalogue over verbs, actions and tools (`etch_search`, `etch_describe`), and `etch_exec_read` /
  `etch_exec` for everything else ([docs/CLIENTS-AND-MCP.md](docs/CLIENTS-AND-MCP.md)).
- **Three agent access modes:** full (default), restricted and read-only (`etch mcp access`,
  `etch mcp install --restricted|--read-only`); `etch doctor` shows the mode.
- **Four agent skills** shipped in the package (etch core, library, 3D model alignment, review), installed by
  `etch mcp install` or `etch skills install --dir`. A Claude Code plugin manifest is included.
- **Release builds and source builds:** the plugin zip on the release page is built with a private overlay
  and applies ECOs headlessly. A plugin built from this source shows and plans ECOs, and you apply them with
  Altium's Design > Update PCB. The other release-only actions are marked in
  [docs/CAPABILITY-MATRIX.md](docs/CAPABILITY-MATRIX.md); in a source build they return 501
  `OPTIONAL_RE_NOT_IN_BUILD`.
- `etch apply --assets` lets Altium normalize each STEP model once (`library.model.normalize`) and sends Altium's
  copy, so a new vendor model converges on its first apply. `etch export` and `etch diff` now include the parameters
  each PCB component holds itself (export 1.3.0, diff 1.4.0, design-state 2.4.0).

### Command line

- `etch --help` lists the commands in groups, one line each; `--help-all` adds the release, evidence and lab
  commands. Every option has help text and every command's help ends with examples.
- A mistyped command or subcommand gets "Did you mean ...?".
- On a terminal an error is one line (`error CODE: message`) plus a `hint:` line. Pipes, agents and the MCP
  server get the JSON envelope; `--json` or `ETCH_ERRORS=json` asks for it on a terminal.
- A relative or POSIX input path that does not exist on this machine fails locally with `PATH_NOT_FOUND`
  instead of being sent to the host. Host paths stay absolute.
- Colour on terminals (`--color auto|always|never`, `NO_COLOR`, `FORCE_COLOR`), including Windows Terminal and
  the PowerShell console.
- `etch completion zsh|bash|powershell` prints a completion script generated from the CLI.

### Changed

Commands were regrouped before the first release. Old names are gone (no aliases); a mistyped or old name gets
the usual "Did you mean ...?". MCP tool names are unchanged; the `etch_exec` verb names follow the CLI, and the
`etch_spatial` query `near` is now `gaps` and `net-summary` is now `net`.

| Old | New |
|---|---|
| `etch geometry`, `copper-at`, `under`, `clearance`, `distance`, `pair`, `reference` | `etch pcb geometry`, `pcb copper-at`, `pcb under`, `pcb clearance`, `pcb distance`, `pcb pair`, `pcb reference` |
| `etch near` | `etch pcb gaps` |
| `etch net-summary` | `etch pcb net` |
| `etch status --input ...` | `etch drift --input ...` |
| `etch check --report/--index/--contract/--verify/--previous/--design ...` | `etch evidence check ...` |
| `etch plan`, `review`, `review-plan`, `approve`, `reject`, `attribution`, `verify` | `etch release plan`, `release review`, `release review-plan`, `release approve`, `release reject`, `release attribution`, `release verify` |
| `etch apply --plan P --approval A --attribution-ledger L` | `etch release apply --plan P --approval A --attribution-ledger L` |
| `etch release compile`, `etch release apply MANIFEST` | `etch release batch compile`, `etch release batch apply MANIFEST` |
| `etch sync-verify`, `etch sync-replay` | `etch evidence sync-verify`, `etch evidence sync-replay` |

Also changed:

- `etch apply` fills missing model hashes (`assets[*].sha256`, `component-body.model_sha256`) from the local
  STEP files before it restamps the bundle, so `--assets` works without hand-typed hashes.
- Every IR file etch writes, including the bundle from `etch pull`, uses one diff-friendly form (sorted keys,
  two-space indent, UTF-8, LF); rewriting an unchanged bundle gives the same bytes.
- Older symbol IR is upgraded on apply (`font_id` 1 to `font_spec`, derived `at_internal` dropped, sorted pin
  maps), with one line per kind of change.
- `etch diff` reports component parameter changes per parameter (added, removed, changed) in text and JSON
  (`design-diff` version 1.3.0).
- `pcb.eco.preview` and `pcb.eco.describe` write their default report to the work root (`_eco-reports\`), so
  they are read actions (allowed in read-only mode without `report_path`).

### Fixed

- The Windows uninstaller removes `Program Files\etch\logs`, the Claude Desktop and Claude Code entries that run
  its own Python, and the unchanged agent skills (new `etch mcp uninstall` and `etch skills uninstall`).
- `etch upgrade check` from an installed etch stops with `UPGRADE_CHECK_NEEDS_SOURCE` and says how to confirm a
  new Altium; from a checkout without the canary inputs it stops with `UPGRADE_CANARY_INPUTS_MISSING` before
  staging anything.
- `etch setup` (and so the installer's setup log) prints the plugin zip's sha256 and the digest it matched, and
  warns when an older etch comes first on PATH; `etch doctor` shows an `etch on PATH` row for an installed etch.
- `etch open --close` and `etch eco --apply` no longer fail with `UNSAVED_DOCUMENT_CHANGES` or a lifecycle
  reconciliation error when Altium marks a project modified while loading it (for example an older project
  that gains an in-memory BOM document). etch clears only a flag that its own load caused, when the project
  file and its contents are unchanged, and never saves the project. A project you already had open is never
  touched.
- `etch fetch` of a library that is not on this machine yet downloads it; `--overwrite-local` is only needed
  to replace a local file that differs from the last sync.
- `etch render <SchLib> --only NAME` renders every part of a multi-part symbol. `options.symbols[].parts` is
  optional in `render.library` and defaults to the symbol's part count (an explicit count still wins).
- The daily `etch apply` plan counts a row held for electrical-risk approval as `electrical-risk`, not
  `blocked`, so `counts.blocked` equals `blocker_count` and no longer contradicts `auto_approved`.
- `etch snapshot` and `etch_snapshot` fetch the design state as a file (as `etch export` does), so a snapshot
  of a large board no longer fails with `RESULT_TOO_LARGE`.
- `etch call design.annotation_swap.inspect` (and the MCP `etch_call` / `etch_exec_read`) fetch the result as a
  file with a sha256 check, so a large board no longer fails with `RESULT_TOO_LARGE`.
- A result file of several hundred MB (a post-ECO `design.annotation_swap.inspect` on a large board) downloads
  instead of failing with `ARTIFACT_TOO_LARGE`: the plugin allows up to 2 GiB for files under
  `<work root>\_results\` (other artifacts keep the 256 MiB limit), and the client streams every artifact
  download to disk while checking its sha256. Over 16 MiB, `etch call` and the MCP `etch_call` print the file
  reference (`result_file.local_path`) instead of the result; `etch call --inline` prints it anyway.
- A job result over the plugin's 16 MiB in-memory limit no longer fails the job: the plugin writes it to
  `<work root>\_results\job-<id>\result.json` and replies with the file reference, and the client downloads it.
  A converge of a large SchLib (about 25 MB of result) used to commit its write but fail with `RESULT_TOO_LARGE`,
  which left the local copy stale and the next `etch apply` stopped with a slot conflict.
- `etch open`, `etch find` and `etch show` (and the MCP `etch_open`, `etch_find`, `etch_show`) stage a local path
  into its host slot, as `etch eco` does, instead of sending it as is (Altium resolved a relative path against its
  own working folder and refused it with `PATH_NOT_ALLOWED`). `etch cross-probe`, `etch upgrade-gate-run`,
  `etch swap-optimize-probe` and `etch pin-swap-option-set` (and their MCP tools), which stage nothing, refuse a path that is not an absolute host path with `HOST_PATH_REQUIRED`.
- The MCP `etch_digest`, `etch_query` and `etch_design_review_queue` refuse a bad input with the usual error
  (`PATH_NOT_FOUND`, `PATH_NOT_READABLE`, `INVALID_REPORT`) instead of a JSON-RPC error with the raw system message.
- `pcb.import` and `pcb.export` check `command_parameters` (no `FileName`, `OutputFile` or other path parameter, no
  `|` or line breaks) before they open the board, create the output folder or look up the exporter, so the check
  also holds on a host without that exporter.
- `pcb.connectivity.inspect`: when Altium reports 0 and a copper primitive on the net could not be read,
  `routed_length_reason` says that no length is available instead of pointing at `track_length_mm` (null on
  that row).
- `etch diff` compares rotations modulo 360 with a 0.001° tolerance: a part Altium saved as 0° instead of 360°
  is no longer reported as "moved 0.0 mm".
- `etch export` (and with it `diff`, `trace` and `view`) works on large boards: the design state comes back as
  a file under the host work root and is downloaded with a hash check, instead of a job reply that failed over
  16 MiB (`RESULT_TOO_LARGE`).
- `etch selftest` and `etch_selftest` declare the no-op `library.converge` they run on their fixture library,
  so restricted mode asks for the user step.
- A library apply whose readback hits the memory ceiling (`MEMORY_BUDGET_EXCEEDED_*`) fails with that error
  instead of falling back to a full readback, which needs more memory.
- After an asynchronous native operation (the IPC footprint wizard), the worker releases all of the
  invocation's state and no longer clears the state of a newer invocation.
- `outjob.inspect` reports `bom_template_resolved` as the resolved path.
- A failed render no longer has its error replaced while the PCB display is restored; every restore step runs
  even when an earlier one fails.
- Results no longer hide unreadable objects: `pcb.connectivity.inspect` gives `track_length_mm: null` with
  `track_length_reason`, `design.pcb.census` counts `owner_unreadable` primitives separately, and
  `design.cross_probe.inspect` reports `pcb_index_skipped_objects`.
- Capture checks record why a check failed (`salient_components_error`, `inspection_error`).
- Diagnostics and job error logs are written atomically and never through a link.
- Input errors have product codes instead of `VALUEERROR`: `TEMPLATE_REQUIRED` (`etch new x.PcbLib` without
  `--template`), `BUNDLE_REQUIRED` (`etch pull` of a host path without `--bundle`), `HOST_COPY_NOT_FOUND`
  (`etch fetch` with no host copy), `PAGES_REQUIRED` (`etch_sheets` keep/restore without pages),
  `LIBRARY_KIND_INVALID`, and `ARGUMENT_REQUIRED` / `ARGUMENT_INVALID` for missing or conflicting options.
- A bundle's `library_kind` is checked on every apply, not only when the bundle has model assets.
- A library apply that rolls back after readback names the inner code and field (for example
  `LIBRARY_COMPONENT_PROPERTY_MISMATCH`, `field: description`), not only the footprint name. The plan now
  blocks a new or changed description that starts or ends with whitespace, which Altium trims on save.
- `USER_STEP` commands are quoted for the client's shell (double quotes on Windows, for cmd.exe and
  PowerShell); the restricted-mode refusal of an upload with `overwrite` and of `etch clean --force` now
  names a command.
- `etch doctor` shows an ok `server proof` row when https with the pinned certificate already proves the
  listener (local mode), instead of leaving the row out.
- `etch new x.SchLib` works on Altium 26: Altium keeps one default symbol (`Component_1`) in a new SchLib.
  etch accepts exactly that symbol, reports it as `placeholder_component`, and the first `etch apply` that
  creates a symbol removes it. SchLib applies now create and update symbols before deleting any.
- A large older SchLib bundle applies into a new SchLib instead of rolling back. The older-IR upgrade now
  removes a repeated designator or Comment that matches the first copy, sets text area colours to Altium's
  default and gives a parameter without a value the empty value: that is all Altium keeps. A SchLib-local
  `font_id` without `font_spec` stops `etch apply` up front with `SCHLIB_FONT_ID_UNRESOLVED`, and two different
  designator or Comment texts in one symbol stop it with `SYMBOL_DUPLICATE_BUILTIN_TEXT` (the host also
  refuses them before any write).

### Security

- **MCP entry:** the entry that `etch mcp install` and the installer write runs `python -I -m
  etch_for_altium.mcp_server` (`-P` from a source checkout), and every `etch` the server starts uses the same
  flag, so a module in the client's project folder (a `json.py`, for example) is never imported.
- **Approvals** are sealed by a host-only plugin key, checked against the pinned assertion on every apply, and
  each works once (plugin-owned ledger). `design.variant.apply`/`delete` and production
  `schematic.sheet_plan.apply` need a sealed, single-use `etch release approve` approval too.
- **Remote clients:** the plugin refuses a `server.json` that allows a non-loopback client without
  `requireSignedRequests`, so the bearer token alone never authorizes a remote client. `etch doctor` fails a
  `signing` row for such a host, and for an https client without a signing secret.
- **MCP:** local paths are confined to the allowed roots and the project folder, a protected-file deny list
  covers etch's own settings, and `etch_exec_read` is truly read-only. Nested `bulk.execute` operations are
  checked like top-level ones.
- **Supply chain:** the wheel embeds the sha256 of the plugin zip of the same version, and `etch setup`
  accepts only that zip (a `.sha256` file next to it only with `--allow-unverified` or `--sha256`). Every
  release asset carries a GitHub artifact attestation (`gh attestation verify`). The installer installs its
  dependencies by exact version and sha256.
- **Evidence replay** runs only config-owned command templates and needs `--execute`, which prints the
  commands first. It runs Python code from the candidate's own repository; use it only on candidates you
  trust.
- **Design files:** native output paths (`plan_path`, `state_path`, `pdf_path`, every prepared output and
  every plugin JSON write) that name an Altium design file are refused (`OUTPUT_IS_DESIGN_FILE`), as are
  design-file names for `bundle_path`, `review_path`, `netlist_path`, the BOM export and bundle writes.
  Candidate checks are anchored at a work root.
- **Windows host:** elevated scripts and the installers protect `%ProgramData%\Etch` and `C:\Etch` before
  writing into them, never write through a junction or symbolic link, unpack and run their scripts only from
  a private, re-hashed copy, and trust the host-only API certificate from the machine store, never from a
  file. `etch setup --from-source` refuses a source tree a non-admin can change.
- The release plugin is built without the test-only approval channel.
- SECURITY.md describes the threat model, what each protection covers, how to verify a release, and the
  cryptography etch uses.
