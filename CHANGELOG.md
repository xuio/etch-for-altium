# Changelog

## 1.8.0 (first public release)

First public release of etch for Altium Designer as its own repository.

### Security fixes (S8-D1)

- The plugin refuses a `server.json` that allows a non-loopback client without `requireSignedRequests`, so the
  bearer token alone never authorizes a remote client (`etch setup --allow-remote` already turned signing on;
  this also covers hand-edited files). `etch doctor` fails a `signing` row for such a host, and for an https
  client without a signing secret.
- SECURITY.md has a new Cryptography section: which primitives etch uses and what an RSA/ECC break would affect.

### Command line

- `etch --help` lists the commands in groups, one line each; `--help-all` adds the release, evidence and lab
  commands. Every option has help text and every command's help ends with examples.
- A mistyped command or subcommand gets "Did you mean ...?".
- On a terminal an error is one line (`error CODE: message`) plus a `hint:` line; pipes, agents and the MCP
  server still get the JSON envelope, and `--json` or `ETCH_ERRORS=json` asks for it on a terminal.
- A relative or POSIX input path that does not exist on this machine now fails locally with `PATH_NOT_FOUND`
  instead of being sent to the host (where it failed with `PATH_NOT_ALLOWED`). Host paths stay absolute.
- Colour on terminals (`--color auto|always|never`, `NO_COLOR`, `FORCE_COLOR`), including Windows Terminal and
  the PowerShell console.
- `etch completion zsh|bash|powershell` prints a completion script generated from the CLI.

### Renamed

Old names are gone (no aliases); a mistyped or old name gets the usual "Did you mean ...?". MCP tool names
are unchanged; the `etch_exec` verb names follow the CLI, and the `etch_spatial` query `near` is now `gaps`
and `net-summary` is now `net`.

| Old | New |
|---|---|
| `etch geometry` | `etch pcb geometry` |
| `etch copper-at` | `etch pcb copper-at` |
| `etch under` | `etch pcb under` |
| `etch near` | `etch pcb gaps` |
| `etch net-summary` | `etch pcb net` |
| `etch clearance` | `etch pcb clearance` |
| `etch distance` | `etch pcb distance` |
| `etch pair` | `etch pcb pair` |
| `etch reference` | `etch pcb reference` |
| `etch status --input ...` | `etch drift --input ...` |
| `etch check --report/--index/--contract/--verify/--previous/--design ...` | `etch evidence check ...` |
| `etch plan` | `etch release plan` |
| `etch review`, `etch review-plan` | `etch release review`, `etch release review-plan` |
| `etch approve`, `etch reject` | `etch release approve`, `etch release reject` |
| `etch apply --plan P --approval A --attribution-ledger L` | `etch release apply --plan P --approval A --attribution-ledger L` |
| `etch release compile`, `etch release apply MANIFEST` | `etch release batch compile`, `etch release batch apply MANIFEST` |
| `etch attribution`, `etch verify` | `etch release attribution`, `etch release verify` |
| `etch sync-verify`, `etch sync-replay` | `etch evidence sync-verify`, `etch evidence sync-replay` |

### Security fixes (S8-R7)

- Elevated scripts never write through a junction or symbolic link: receipts and evidence go to the admin-only
  `%ProgramData%\Etch\receipts`, and every elevated write (including the watchdog marker in `C:\Etch`, the
  worker DLLs and `server.json`) refuses a link in the file or any folder above it and creates the file new.
- `install-plugin.ps1`: the plugin config folder refuses entries owned by another account and is locked before
  anything below it is re-owned; `-ProtectConfigOnly` checks `%ProgramData%\Etch` first; links under an
  already-protected `C:\Etch` are refused on every run.
- The plugin refuses design-file names for `bundle_path`, `review_path`, `netlist_path`, the BOM export, the
  sheet-plan pull and bundle writes for every caller. The calibration candidate check is anchored at the work
  root, the legacy `variant.apply` writes only canary seeds, and an approval of a plan with no changes is used up.
- Windows installer: an upgrade that fails puts the previous Python and plugin back; Pillow and resvg-py are
  installed by exact version and sha256; the local etch config goes to the user who started setup
  (`etch setup --user-config-only`), also when another admin account elevates it.
- `etch setup` removes a stale dev source tree in `C:\Etch\incoming\etch-dev\src`, refuses a running Altium
  before a `--from-source` build, and `--allow-remote --dry-run` plans from the certificate receipt it would copy.

- In-process Altium plugin with an authenticated HTTP job service; Altium API work runs on its UI thread.
- `etch` CLI and `etch-mcp` stdio MCP server (Python 3.11+). The wheel on the GitHub release is
  self-contained: it carries the action catalogue, the host scripts and the selftest library, and pulls in
  Pillow and `resvg-py` at install time; nothing is downloaded at run time. The wheel is built from the
  public export tree only (BUILDING.md, "Release wheel"); the sdist is not published.
- Local mode on the Altium PC (`etch setup --plugin-zip`), opt-in remote mode over HTTPS with a pinned
  certificate, token, request signing and a client allowlist (`etch setup --allow-remote` /
  `etch setup --connect -`).
- Library workflow: IPC footprint generation (`etch ipc`), pull/edit/apply of library bundles, native
  renders, 3D model alignment with receipt-bound apply (`etch model`).
- Design workflow: compile/ERC/DRC (`etch check`), ECO both ways, outputs, design export and views,
  board setup and MCAD round trip, semantic diff.
- Release plugin and source builds: the plugin zip on the release is built with a private overlay. The
  release plugin applies ECOs; a plugin built from this source shows and plans them. The other overlay-only
  actions (Draftsman, multi-board model edits, CAM reader, annotation swap, schematic vector export) are
  marked **release only** in [docs/CAPABILITY-MATRIX.md](docs/CAPABILITY-MATRIX.md); in a source build they
  return 501 `OPTIONAL_RE_NOT_IN_BUILD`.
- In-Altium sync: save tracking, an etch status panel and a Sync to etch command.
- Security: approvals are sealed by a host-only plugin key and checked against the pinned assertion on
  every apply, and each approval works once (plugin-owned ledger). **Approvals made by an earlier build
  are refused (`APPROVAL_DECISION_UNSEALED`): re-approve with this version.** `etch evidence replay` runs
  only allowed command templates and needs `--execute` to run anything; locks with a raw argv that matches
  no template are refused. `--execute` runs Python code from the candidate's own repository and says so;
  use it only on candidates you trust. Sync paths are checked against the allowed roots before any file
  access.
- Security: `design.variant.apply`/`delete` and production `schematic.sheet_plan.apply` need a sealed,
  single-use `etch release approve` approval too. **The variant approval ledger alone and the sheet-plan
  `operator_approval` plan hash are refused (`APPROVAL_DECISION_UNSEALED`): re-approve with this
  version.** Variant changes are now two steps: the variant approval ledger rebuilds the approved plan, then
  a person runs `etch release approve` on its approval subject (new `approval_subject_path` on
  `design.variant.plan`/`delete_plan`, or the CLI command `variant-approval-subject`), and apply/delete get
  `approval_path` and `attribution_ledger_path`. **Sheet plans made before this version must be planned
  again** (the native plan now carries `policy_hash` and `provider_fingerprint`, so its hash changed), and a
  production `schematic.sheet_plan.apply` now requires `receipt_path`. The sheet plan's approval tier is
  `low`: the sealed approval is the gate.
- Security: the elevated Windows installers protect `%ProgramData%\Etch` and `C:\Etch` before writing
  into them, unpack and run their scripts only from a private, re-hashed copy, and trust the host-only API
  certificate from the machine store, never from a file. `etch dev install|reload` stages its entry
  script and archive in the ssh user's own profile (or the local user's temp folder), not `C:\Etch\incoming`,
  and the host scripts unpack, build and run only from a private staging folder; `run-managed-plugin-install.ps1` (and `deploy-managed-worker.ps1`
  when elevated) refuse a source folder a non-admin can change unless `-AllowWritableSourceRoot` (dev only,
  loud). `etch setup` makes its unpack folder owner-only with icacls before writing into it, on every
  Python version and also as SYSTEM.
- Security: the installer refuses a `%ProgramData%\Etch` that does not belong to SYSTEM or Administrators,
  or that holds files someone else owns. It never follows a junction or symbolic link while it changes ACLs.
  The `etch dev` host scripts stage in the installing account's own `%TEMP%` under a random name and remove
  the folder afterwards. The source-folder check covers every parent folder and `-BuildOutput`. **`etch
  setup --from-source` refuses a source tree a non-admin can change** (`--allow-writable-source`, dev only).
- Security: candidate checks are anchored at a work root. **A production `schematic.sheet_plan.apply` on
  a release folder named like a candidate (`...\release\candidate_rev2\`) now needs the sealed
  approval.** The sheet plan uses the sheet book's rule (canaries, or the daily work root outside every
  release root). `project.options.apply`, `project.convergence` resources and the pin-swap actions accept
  only `<work root>\canaries\`. Native output paths (`plan_path`, `state_path`, `summary_path`,
  `snapshot_path`, `pdf_path`, `publication_registry_path`, every prepared output and every plugin JSON
  write) that name an Altium design file are refused (`OUTPUT_IS_DESIGN_FILE`).
- Four agent skills shipped in the package (etch core, library, 3D model alignment, review), installed by
  `etch mcp install` or `etch skills install --dir`.
