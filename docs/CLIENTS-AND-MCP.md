# MCP server, clients and skills

The Python package contains one authenticated client core. The command-line
interface and MCP server are thin adapters over that core, so they share job
polling, terminal-state handling, HMAC signing, activity observation and
hash-verified artifact downloads. They never reproduce Altium operations.

## Configuration

`etch setup` writes the client configuration (`~/.config/etch/config.json` plus
`token`, `hmac-secret` and `host-ca.pem` beside it). Environment variables win
over that file, for example on a machine connected only to the host's isolated
adapter:

```text
ETCH_URL=https://<host-address>:8766
ETCH_TOKEN=<bearer token>            # or ETCH_TOKEN_FILE=<path>
ETCH_HMAC_SECRET=<request-signing secret>   # or ETCH_HMAC_SECRET_FILE=<path>
ETCH_CA_FILE=<PEM CA of the host certificate, for an https URL>
ETCH_TIMEOUT=240                     # per-request socket timeout in seconds
ETCH_MODE=remote                     # or local (same Windows machine as Altium)
ETCH_INSTANCE=<id>                   # named instance, see below
```

Keep credentials out of command-line arguments and source control. Remote mode
still requires the server's TLS, client-address and filesystem-root policies.

```sh
etch doctor
etch status
```

The Python package (`etch-for-altium`) ships only `etch` and `etch-mcp`. The vision-facing verbs are on `etch`: `plan`, `apply`, `pull`, `adopt`, `import`, `review`, `render`, `check`, `release`. Host-side plan hashing uses the .NET `etch.dll` data-plane CLI, not the HTTP client.

### Named instances

One host can run several Altium processes side by side, each with its own etch
instance. `default` is the normal Altium; a named instance (lowercase slug such
as `bench2`) is selected with `etch --instance bench2 ...` (before or after the
verb) or `ETCH_INSTANCE=bench2`. Each named instance is fully separate and never
falls back to the default profile:

- Client profile `~/.config/etch/instances/<id>/config.json` (URL, token, CA,
  HMAC secret), state under `~/.cache/etch/instances/<id>/`;
- host configuration `C:\ProgramData\Etch\Plugin\instances\<id>\server.json`
  (its own listener prefix such as `https://<host>:8766/instances/<id>/`, token
  and roots), work root `C:\Etch\instances\<id>\work`, Worker
  shadow, lifecycle and watchdog state; X2 started with
  `ETCH_ALTIUM_INSTANCE=<id>`.

The host takes an OS-held owner lock per instance at startup, so a duplicate
process of the same id cannot overwrite its markers. Health, readiness and job
receipts report `instance_id`; the client sends `X-Etch-Instance` and checks the
endpoint's identity (health preflight) before any mutation or upload, so an old
or wrong endpoint fails before a job is submitted. Mutating requests to a named
instance without the selector are refused. Declared documents are locked across
instances by OS file handles (`DOCUMENT_LOCKED`), and each instance has its own
native-writer mutex. All instances share one interactive desktop, so a job that
shows an Altium view takes a desktop-wide foreground lease for the rest of the
job (`FOREGROUND_BUSY` after 120 s); jobs without views run in parallel. `etch dev reload --instance <id>` reloads only that
instance's Worker; `etch dev install` (the host release) is shared and refuses
to run while more than one X2 is running.

`call` waits for a durable terminal receipt and returns the full job, including
Altium message diagnostics. `submit` returns immediately. Canceled and
interrupted jobs are terminal. `replay` is explicit and requires a fresh
idempotency key.

## MCP

Run the newline-delimited stdio server, or let `etch mcp install --client
claude-code|claude-desktop` write the entry (it runs the current interpreter
with `-I`, or `-P` from a source checkout, so no module in the client's working
folder is imported, and it never copies a token or secret into the client
config). `--root <dir>`
(repeatable) writes the folders MCP may use as `ETCH_MCP_ROOTS` in the entry;
re-running merges them. Without `--root` the current folder (or `--project`)
is written when it is a project folder; otherwise none, with a one-line hint.
Claude Desktop starts servers in `/` or the home folder, which never count as
a root, so give it `--root`. `ETCH_CLAUDE_DESKTOP_CONFIG=<file>` points
`--client claude-desktop` and `mcp roots` at another Desktop config file. `etch doctor` lists the effective roots
(`mcp roots`).

```sh
etch-mcp                 # hybrid surface plus etch_code (default profile hybrid+code)
etch-mcp --profile hybrid  # hybrid surface without etch_code (also ETCH_MCP_PROFILE=hybrid)
etch-mcp --all-tools     # the full legacy tool list (also ETCH_MCP_PROFILE=all)
```

```json
{
  "mcpServers": {
    "etch": {
      "command": "etch-mcp",
      "env": {
        "ETCH_URL": "https://<host-address>:8766",
        "ETCH_TOKEN_FILE": "/secure/path/altium-token.txt",
        "ETCH_HMAC_SECRET_FILE": "/secure/path/hmac-secret",
        "ETCH_CA_FILE": "/secure/path/host-ca.pem"
      }
    }
  }
}
```

Without these variables the server uses the same etch configuration as the CLI
(local mode: the plugin's own `server.json`), for the direct tools and the raw
host tools alike.

The default **hybrid** surface lists 16 tools (about 2.2k tokens of tool
definitions instead of about 16.5k for the full set; `test_mcp_hybrid_surface.py`
keeps these figures within 10 % of the measured size):

- Direct daily tools, each the twin of a CLI verb with a compact JSON result and
  `exit_code`: `etch_status`, `etch_pull`, `etch_apply`, `etch_check`,
  `etch_render` (libraries, and SchDoc/PcbDoc/PrjPcb documents), `etch_find`,
  `etch_show`, `etch_plan`, `etch_review`.
- `etch_summary` (read-only, allowed in read-only mode; call it first for any
  question about a project's design): sheets, counts, part kinds, rails, classes,
  pairs, variants, parameter names, compile state, ERC counts.
- The other compiled-design questions are catalog verbs, not direct tools, to keep
  the default surface small: `etch_exec_read {name: "ask", params: {source, where,
  select, group_by, variant, limit}}` (declarative filters over nets, pins, parts,
  classes, diff pairs, sheets and variants; results are truncated with a refine
  hint) and `etch_exec_read {name: "erc-config", params: {project}}` (ERC levels and
  the connection matrix, no compile). With `--all-tools` they are the direct tools
  `etch_ask` and `etch_erc_config`.
- Long calls: every tool call accepts `wait_seconds` (default 25, `0` = answer at
  once, at most 600). A call still running after that answers
  `{job_id, status: "running", eta_s?, progress?, elapsed_s, next}` and keeps
  running in the server; `job_status: "queued"` says the host has not started it.
  `etch_job {job_id, wait_seconds?}` follows it: once the call has finished it
  returns the call's own reply (the same shape and the same inline cap as a
  synchronous reply), before that the running handle again (`wait_seconds`
  defaults to 0 here: look, do not wait). `job_id` is the host job id when the
  call has submitted one (so `etch job <id> --wait` works from a shell too),
  else the call's own id. `etch_job` also reads any host job (with
  `wait_seconds`, it waits for it). `etch_cancel` (`{job_id}`) cancels a queued job,
  also behind a handle; a running native call is not cancelled (the host fails
  the cancel closed), and a handle without a host job (a client-side step is
  running) refuses with `JOB_NOT_CANCELLABLE`. Writes keep their approvals and
  receipts: the call runs exactly as it would synchronously.
- `etch_search {query, read_only?, kind?, limit?, include_legacy?, include_hidden?}`: one catalog over the client verbs
  (`sync`, `eco`, `islands`, `pcb gaps`, `model preview`, `board pull`, ...), the
  native actions and the raw host tools (health, activity, submit, cancel,
  replay, artifacts, UI captures). Rows are name, kind (`verb`, `action`, `tool`),
  read-only flag, `sig` (name and required params) and a summary of at most 120
  characters; 12 rows unless `limit` says otherwise. A pull/plan/apply set is one
  row with `members` (`pull(path)`, `plan(...)`, `apply(...)`); call
  `<name>.<member>` (verbs `<name> <member>`). Rows not callable here (not
  promoted, or needing the private overlay) and legacy aliases are left out and
  counted per reason in `hidden` (`not_promoted`, `overlay_absent`, `legacy`);
  `include_legacy` shows the legacy aliases, `include_hidden` every row. A legacy
  alias (`outjob.apply`, `variant.apply`, `draftsman.apply`, `library.plan`) still
  runs for one release; its reply starts `warnings` with `{code: ACTION_DEPRECATED,
  replacement, removal, next: {mcp, cli}}` and `etch_describe` shows `deprecated`. Rows beyond the 32 KiB reply cap count in `truncated`.
  Every query word must appear in the name, summary, description or option help,
  or a listed synonym of it (`gerber` also matches `outputs`, `graph` matches
  `netlist`, `place` matches `placement`); rows with the words in their name come
  first. When no row holds every word, the rows holding the most words come back
  with `match: "partial"`; with none at all the reply carries a `hint`.
- `etch_describe {name | names, sections?, verbose?}`: parameters (type, required, default, choices) and an
  example call. Verb parameters come from the `etch` argument parser, action
  parameters from the generated action catalogue, tool parameters from the tool
  schema, so they cannot drift. The example names `etch_exec` whenever the
  example call itself writes a file (a required output path). An action's static
  notes (`source`, `guarantees`, `errors`) and full texts come only with `verbose: true`
  (the short form clips descriptions and param help to 120 characters; the shared
  note on how action params are derived is in the MCP instructions). A verbose entry
  over about 4 KB drops its largest sections and names them in `omitted`;
  `sections: [...]` keeps only those keys. `names: [...]` describes several names in
  one reply (`{count, results}`; an unknown name is an error entry), and a set's
  prefix (`design.pcb`) describes its members.
  Actions whose parameters are nested recipes carry a worked `recipe` (for example
  `symbol.placement.apply`, which places a SchLib symbol on a sheet). A direct
  tool (`etch_pull`, `etch_check`, ...) is described too, as `kind: "direct-tool"`.
  `sections: ["stub"]` adds the action's typed Python stub (see "Typed stubs (preview)").
- `etch_exec_read {name, params, fields?, verbose?, wait_seconds?}` (read-only) and `etch_exec {name, params,
  idempotency_key?, fields?, verbose?, wait_seconds?}` (may change documents). Replies are compact by
  default: a native action's job reply leaves out host bookkeeping (`instance_id`,
  `process_id`, start/end times, timings, result size) and lists it in `omitted`; a
  verb's file lists longer than 8 entries become `{count, dir, bytes, first}` and
  live progress lines are dropped. `verbose: true` returns the full reply as before.
  `fields` keeps only the named result keys and lists the rest in `fields_omitted`;
  it never removes outcome, partial-success, approval-prompt (`command`,
  `user_step`, `reason`, `risk*`), receipt, backup or hash keys. Raw host tools run
  through `etch_exec` reply in full and say so in `ignored`. Known host errors carry
  a `hint` (for a stale hash: re-read or re-plan, then pass the new hash; for a
  missing field, the field). A call refused
  because it would write a design file names the user's own command in `command`.
  The server classifies every name:
  `etch_exec_read` refuses a mutating name and points to `etch_exec`. Verbs run
  as the `etch` command in a child process (same configuration, `--json`
  output, stderr lines in `log`); native actions run on the daily client and
  keep the idempotency key; `model preview` returns its contact sheet as image
  content. A verb run is capped at `ETCH_MCP_EXEC_TIMEOUT` seconds (default 3600).
- Large replies: no tool reply is sent inline above 32 KiB (`ETCH_REPLY_INLINE_MAX_BYTES`; a large board's
  `etch_export`, `etch_exec_read` of a big inspection, a job result the host
  wrote to a file). Such a reply is written once to
  `<state dir>/results/mcp/<sha256 prefix>.json` and the tool returns
  `result_file` (`local_path`, `bytes`, `sha256`), `result_inline: false`, a
  short `summary` (item counts per top-level field) and the small outcome
  fields (`exit_code`, `status`, `warnings`, `partial`, `failed_scopes`). Read
  the file for the full reply. If the file cannot be written, the tool fails
  with `RESULT_TOO_LARGE` instead of sending the reply inline. `etch_call`
  results of very large inspections come back the same way
  (`result_file.local_path`). Page through such a file with
  `etch_exec_read name=result` (`path` = `result_file.local_path`, optional
  `key`, `cursor`, `limit`): each page carries `total`, `offset` and
  `next_cursor` (null on the last page; `CURSOR_STALE` once the file changed).
  `path` may only point into the etch results folder (`PATH_NOT_ALLOWED`
  otherwise); that folder is not an MCP root for any other tool.
- Paging and rows: the native reads that page take `limit` and `page` (0-based) and return `paging` (`limit`,
  `page`, `truncated`, `next_page`, `hint`); the old native names stay accepted for one release. The compact reply
  of the largest multi-row reads (`pcb.query`, `sch.query`, `altium.selection.get`, `project.compile`,
  `project.compile_diagnostics`, `pcb.routing.paths.check`) lists rows as `{columns, rows}`, without object
  locators unless `fields` names `locator`; `verbose` keeps the row objects. `etch` verbs print the same capped
  reply as MCP (`etch --inline` prints in full).
- Plan handles: a plan reply (`etch_plan`, `etch release plan`) carries `plan_id` and a compact `plan_summary`; the
  plan files stay on the host. Pass the id alone to apply (`etch_apply` `plan_id`, `etch release apply --plan-id`)
  or review (`etch_review_plan` `plan_id`, `etch release review-plan --plan-id`): no client-side paths. `strict` binds
  to the whole document; otherwise an edit outside the plan's scope rebases it (see MANAGED-API "Plan handles").
- Agent access has three modes. **Full (the default):** an agent may run every
  catalogued action, including `approve`/`reject`, electrical-risk rows,
  `convergence apply`, `release apply`, `model apply`, the raw library converge
  and `etch clean --force`. Approvals then protect against stale or swapped
  plans and mistakes, not against a prompt-injected agent. **Restricted:** the
  user steps below stay yours. **Read-only:** the agent can only read, inspect,
  check, list and render; it cannot change anything. Set the mode with
  `etch mcp access full|restricted|read-only` (written to etch's config file,
  which MCP cannot reach) or `etch mcp install --restricted` / `--read-only`
  (writes `ETCH_MCP_ACCESS` into the entry). Strictness: read-only, then
  restricted, then full; the env can only tighten the config, never loosen it,
  and an unreadable config means restricted. Restricted or read-only mode is
  recommended when agents read untrusted content (vendor libraries, datasheets,
  candidate repositories). `etch doctor` shows the mode in effect. Your MCP
  client's own per-tool permission prompts stay a human gate in every mode.
- In read-only mode only names whose declared effect is `read` or
  `write-artifact` run; everything else (mutating native actions, approve,
  reject and apply steps, uploads to the host, `etch clean`, jobs that change
  documents) returns `READ_ONLY`, and the tools that write are hidden from the
  tool list (`etch_exec` too: use `etch_exec_read` and the read tools). Outputs
  go only into etch's own artifact folder (`<etch cache>/mcp-artifacts`, shown
  by `etch doctor`): `etch_render` without `output_directory` renders there; an
  output, report or download path anywhere else, or any output on the host, is
  refused. Nothing is written on the host or in your folders: native actions
  that write a report, bundle or captures on the host even without a path
  (`schematic.check`, `schematic.refresh`, `schematic.project.refresh`,
  `pcb.drc`), `model preview`, native `write-artifact` jobs (`outjob.run`,
  `release.run`, `si_pi.carriers.capture`), plan or snapshot files, worker
  recycles (`recycle_after`), closing a project (`close_project_after`),
  `overwrite_host` and rendering a project that lives on the host (etch would
  open it in Altium) all return `READ_ONLY`. Staging a copy into etch's own
  work slot on the host, as the read verbs do, still runs.
- In restricted mode user steps are never executed over MCP, by any route
  (verb, native action, raw tool, `etch_submit`/`etch_call`/`etch_replay`,
  inside `bulk.execute` or a change set, with or without `--all-tools`):
  `approve`/`plan.approve`/`etch_approve`, `reject`, `convergence apply`,
  `release apply` (`library.release.publish`, `etch_apply_release`),
  `model apply` (`library.model_transform.apply`), the raw library converge
  (`library.converge`, `etch_converge`), `work.remove`, `etch clean --force`,
  `etch_upload_artifact` / `etch_stage_library_bundle` with `overwrite`, any
  call with `overwrite_host` (it drops host-side edits that were never pulled),
  `system.upgrade_gate.accept_canary` and `schematic.sheet_book.accept`.
  They return `USER_STEP` with the `etch` command for the user to run.
- In restricted mode daily `etch_apply` (and the `apply` verb) always runs with
  `require_risk_approval`: a plan with electrical-risk rows returns
  `status: blocked`, `exit_code: 3`, the risk table and `command` (the
  `etch apply <library> <desired>` line for the user). Nothing is converged or
  written back. `options` with `approvals`, `approvals_path` or
  `approve_electrical_risks` are refused with `USER_STEP`. A dry run still plans.
- In restricted mode `etch clean` without `--force` is not a user step: an agent
  may run it, and nobody confirms it. It removes only work slots unused for
  `--older-than` days (default 14), with no document open in Altium and every
  design document pulled back to this client (plus job result folders of that
  age), so nothing that exists only on the host is lost. `etch clean --force`,
  which also removes slots with edits that were never pulled, stays yours. In
  read-only mode `etch clean` is refused entirely.
- In every mode: native actions outside the generated catalogue, unpromoted
  actions (`canary-required`, `seed-only`, e.g. `variant.apply`: `NOT_PROMOTED`),
  `test.host.*` actions and test-only parameters are refused, and each
  operation inside `bulk.execute` or a change set gets the same checks as a
  top-level action.
- Design files: an `output-path` parameter (output, destination, report,
  upload `native_path`, ...) or any path given to a `destructive` name that
  names an Altium design file (`.SchDoc`, `.PcbDoc`, `.SchLib`, `.PcbLib`,
  `.IntLib`, `.PrjPcb`, `.PrjMbd`, `.OutJob`, `.LibPkg`, `.DbLib`, any case) is
  refused with `DESIGN_FILE` on every route, in every mode. Every path parameter
  of a changing native action is declared an output unless it names the
  document the action works on (`design-doc`: `path`, `project_path`,
  `template_path`, ...); `overwrite=true` on a native action, design-file assets
  in `etch_stage_library_bundle` and `board pull file=<design file>` are refused.
- `etch_exec_read` and the read-only tools write no file you name: a verb that
  writes a plan, review, report or export (`plan`, `review`, `board pull`,
  `mcad export`, `import`, ...) needs `etch_exec`, and so does any output,
  report or artifact parameter. A read-only tool takes only its listed
  arguments.
- Local paths: every MCP argument that names a local file or folder must be
  inside the folder the server runs in, the plugin's `allowedRoots` (local
  mode) or `ETCH_MCP_ROOTS` (path-list; set it in the MCP client config).
  Symlinks are resolved first; UNC paths (mixed `\\` and `/` too), device names
  and `..` escapes are refused with `PATH_OUTSIDE_ROOTS`; the check runs with
  and without Windows' trailing dots and spaces per folder name. Paths inside
  JSON `options` / `options_file` (the file itself is checked before it is
  read), `board.json` (project, templates), release drafts, the IBIS registry,
  library bundle assets, the offline `etch_status` input (resource, sync, cache
  and calibration paths), schematic indexes (`digest`/`query` bundle paths),
  design review render results (capture paths), a design-check report under
  `verify_native`/`verify_bundles` and `model apply` plans (local receipts) are
  checked the same way. The server's folder is not a root when it
  is a filesystem or drive root, the home folder itself, or a folder holding
  etch's settings (`%ProgramData%\Etch`, the etch config folder, `~/.ssh`,
  `~/.config`, Windows); then set `ETCH_MCP_ROOTS`. Those protected folders are
  refused even inside `allowedRoots` or `ETCH_MCP_ROOTS`. Path parameters
  include every verb option typed as a path, the islands `rules` file,
  `etch_project_complete board` and `etch_board` `placement`/`rooms`
  (`mode=place`, the MCP twin of `etch board place`).
- Only the listed tools can be called directly; in the hybrid profile every
  other name goes through `etch_exec`, with the same checks.

### Action and param names

Native actions have one canonical name each. A canonical name ends with one of the verbs `inspect`, `pull`, `plan`,
`apply`, `check`, `run`, `export`, `import` or `query`, and uses one word per domain (`schematic`, not `sch`;
`render`, not `visual`; `multiboard`, not `mba`; `room`, not `rooms`). Path params use `path`, `project`, `out_dir`
and `if_hash`; any other `<role>_directory` becomes `<role>_dir`. The rules and the full table live in
`src/etch_for_altium/etch_naming.py`; `generated/action-aliases.json` is generated from it
(`scripts/generate_api_surface.py --check` fails when the table is stale or a new name breaks the rules).

Search and describe show the canonical names. The old names stay as aliases until the next minor release. They are
hidden in search like other legacy aliases (`include_legacy` shows them), and they keep working on every call path
(`etch_exec`, `etch_exec_read`, `etch_call` and `etch call`):

| Old name | Canonical name |
| --- | --- |
| `altium.selection.get` / `.validate` | `altium.selection.inspect` / `.check` |
| `bom.validate`, `outjob.validate`, `library.template.validate` | `bom.check`, `outjob.check`, `library.template.check` |
| `multiboard.assembly.validate`, `pcb.mechanical.validate`, `pcb.testpoints.validate` | `...check` |
| `schematic.sheet_plan.validate`, `pcb.room.verify`, `state.moves.verify` | `...check` |
| `bulk.execute` | `bulk.run` |
| `design.mba.pull` | `design.multiboard.pull` |
| `design.pcb.census`, `work.inventory` | `design.pcb.inspect`, `work.inspect` |
| `pcb.eco.describe`, `pcb.exchange.discover` | `pcb.eco.inspect`, `pcb.exchange.inspect` |
| `system.native_bindings.status`, `system.upgrade_gate.status`, `system.worker.status` | `...inspect` |
| `draftsman.export_pdf`, `pcb.mcad.export_step` | `draftsman.pdf.export`, `pcb.mcad.step.export` |
| `pcb.drc` | `pcb.drc.check` |
| `sch.query`, `visual.inspect` | `schematic.query`, `render.inspect` |

| Old param | Canonical param |
| --- | --- |
| `project_path` | `project` |
| `pcb_path`, `board_path`, `document_path` | `path` |
| `output_directory` | `out_dir` |
| `expected_plan_hash` | `if_hash` (`plan_hash` is its own param where an action declares it, no alias) |
| `<role>_directory` (for example `scratch_directory`) | `<role>_dir` |

A call by an old action name runs and its reply starts `warnings` with `{code: ACTION_DEPRECATED, replacement,
removal}`. A call with an old param name runs and carries `{code: PARAM_DEPRECATED, param, replacement, removal}`.
`etch call` also prints both warnings on stderr. Passing a param under both its old and canonical names is
refused (`INVALID_PARAMS` on `etch_exec` and `etch_exec_read`, `INVALID` on `etch_call`, `ARGUMENT_INVALID`
on the CLI). `etch_describe` of an action lists its params under the
canonical names and names the old spellings in `aliases` (`name`, `params`). Names that are off the rules but have
no rename yet are listed in `pending_actions` / `pending_params` of the generated table and keep their names.

### How the checks are declared

Every name MCP can reach declares its capabilities in one table,
`src/etch_for_altium/etch_mcp_capabilities.py` (native actions are copied into
`generated/actions.json`, so the plugin and docs see them too):

- **effect**: `read`, `write-artifact` (only etch's own outputs: renders,
  screenshots, downloaded job artifacts), `write-design` (design, project or
  library documents, or files in your folders), `write-host` (host, editor or
  config state), `approve` (approve, reject or another sealed decision) or
  `destructive` (remove or clean);
- a **role per parameter**: `input-path`, `output-path`, `design-doc`,
  `host-path`, `host-output-path`, `handle`, `value`, `path-or-value`,
  `nested-actions` (rows of `{action, params}`), `nested-action` /
  `action-params` (what `etch_submit`/`etch_call` carry), `embedded-paths` (a
  JSON file whose contents name more paths, with the JSON pointers to them),
  `options` (a JSON object, string or file walked with the same roles),
  `restricted-flag` (a flag that makes the call a user step; it may name its
  own step), `replace-flag`, `write-flag` (a side effect such as a worker
  recycle or closing a project) or `test-only` (fault injection). Any path role
  may carry JSON pointers when the file it names holds more paths;
- **restricted**: the user step it is in restricted mode (with a
  `restricted-flag` parameter, only when that flag is set).

A `read` entry writes nothing unless the caller sets an output parameter or a
write flag. An action that writes on the host by default, or always, is
`write-host`, never `read`.

One function, `authorize(call, mode)`, checks every call on every route,
nested rows included (two levels at most), in this order: `test.host.*`, the
declaration (the name and every parameter), maturity, test-only parameters,
the mode rules, the `etch_exec_read` no-write promise, replace flags, the
design-file guard, read-only outputs, the path rules by role, then options,
embedded paths and nested rows. **A name or parameter without a declaration is
refused in every mode (`UNDECLARED`).**

Every refusal has the same shape on every route:
`{"error": {"code": "<CODE>", "message": "..."}, "exit_code": 2}` (a
`USER_STEP` exits 3 and adds `command`). The code is only in `code`; `retryable` and `next` (the follow-up
call as MCP and CLI, see [ERROR-CODES.md](ERROR-CODES.md)) are added to every error object. Codes:
`UNDECLARED`, `INVALID`, `TEST_ONLY`, `NOT_PROMOTED`, `READ_ONLY`,
`NOT_READ_ONLY`, `USER_STEP`, `DESIGN_FILE`, `PATH_OUTSIDE_ROOTS`. The `command` of a
`USER_STEP` is quoted for the shell of the machine that runs etch-mcp (double quotes on Windows, which
cmd.exe and PowerShell both read; single quotes elsewhere). An input error in a tool's arguments uses the
same shape with the CLI's input codes (`ARGUMENT_REQUIRED`, `ARGUMENT_INVALID`, `PAGES_REQUIRED`,
`LIBRARY_KIND_INVALID`, `WARNING_NOT_FOUND`, ...; see [CLI-REFERENCE.md](CLI-REFERENCE.md)).

To add a native action:

1. Add it to the plugin's `CapabilityCatalog.cs` (with its handler); the
   generator reads the action list from there.
2. Add its row to `ACTIONS` in `etch_mcp_capabilities.py`: the effect, every
   parameter's role and `restricted` if it is a person-only step.
3. Run `scripts/generate_api_surface.py`.

New verbs go into `VERBS`, new MCP tools into `TOOLS`; tool hints
(`readOnlyHint`) are derived from the declaration in every profile.
`tests/test_mcp_capabilities.py` fails until every action, verb, tool and
parameter has a declaration, and its messages name the file and step to fix;
`tests/test_security_review_fixes_2.py` fails when a role does not fit the name (`*_path` needs a
path role, `fault_*`/`test_*` needs `test-only`).

Results are one compact JSON text block per call (no duplicate
`structuredContent`). Long warnings come back once in full, then as a short
code (`etch_exec_read` name `describe-warning`). The plugin remains the
security and capability authority; MCP exposes no shell or filesystem bypass.
Agents should read before they write, keep idempotency keys for mutations, and
inspect job messages and artifacts before accepting a result.

### Typed stubs (preview)

`generated/etch_api/<family>.pyi` holds one typed, keyword-only Python function
per catalogue action, grouped by family (`pcb.pyi`, `library_state.pyi`, ...).
Action `design.pcb.pull` becomes `design_pcb_pull(...)`; the comment above each
function names the action and its effect. Param types, defaults and choices come
from the same handler-derived hints as `etch_describe`; results are
`dict[str, Any]` until actions carry result schemas. Legacy aliases and
test-only params are left out. The files are generated with the catalogue
(`scripts/generate_api_surface.py`, `--check` fails on drift).

- One stub: `etch_describe {name, sections: ["stub"]}`, or `etch describe <name> --stub`
  (text; add `--json` for the MCP reply).
- All stubs: `etch api stubs --out <dir>` writes `<dir>/etch_api/`.

The stubs describe the API only: there is no script runner yet, and calls still go
through `etch_exec` / `etch call`. Load the stub of the names you need, not the whole package.

### Code mode

The default profile `hybrid+code` lists one tool in addition to every hybrid tool: `etch_code {script, max_calls?, session?, fingerprint?}` (CLI twin:
`etch run <script|-> [--max-calls N] [--json]`). The script is Python run in Pyodide on Deno with no network, file,
process or environment access; `etch_api` is pre-bound (no import needed) and
`etch_api.<family>.<function>(**params)` (the names of the typed stubs, canonical param names accepted) runs one
read-only catalogue action and returns its compact reply in full: a large reply is never replaced by a
`result_file` inside the sandbox; only the script's own reply follows the normal inline cap. A refused or failed
call raises `etch_api.EtchCallError` with the etch code. Set `result` to answer. Write effects are refused (`CODE_WRITE_REFUSED`); writes stay direct
plan/apply calls. Caps: `max_calls` (default 64, max 200), 120 s wall clock, 64 KB script and output. The reply is
`{ok, result, stdout, error, calls, trace, safety?}`.

Finding actions inside the script (no extra tool call): `etch_api.search(query, family=None, limit=5,
detail="desc")` matches the words against action names, descriptions and parameter names and returns up to `limit`
rows (max 50): `detail="name"` gives `{name, kind}`, `"desc"` adds `summary`, `"full"` adds `signature` and
`returns`. `etch_api.help(name)` (a `<family>.<function>` path, the catalogue name or the function itself) returns
the full doc: signature, kind (`read`, `plan`, `apply`, `write`; code mode calls only `read` and `plan`), return
format and description. Both are local lookups: no host call, not counted against `max_calls`. Every function
also carries `__signature__` and `__doc__`. All of it is generated from the action catalogue and the
handler-derived parameter hints (the same rules as the typed stubs); return formats come from the action result
schemas where an action has one, otherwise the doc says there is none yet. An unknown function names the three
closest actions; a bad-argument error (`UNKNOWN_FIELD`, `FIELD_REQUIRED`, `INVALID_PARAMS`, `INVALID_FIELD_TYPE`)
adds the expected signature and the closest parameter names.

When to use which: use `etch_code` for three or more etch calls, for filtering or aggregating large replies and for
loops; use a normal tool for a single lookup or a single change (writes always go through the normal plan/apply
tools). `etch-mcp --profile hybrid` (or `ETCH_MCP_PROFILE=hybrid`) lists the plain hybrid set without `etch_code`.

The runtime is optional and not part of the package: install Deno (PATH or `ETCH_DENO`) and point `ETCH_PYODIDE_DIR`
at a Pyodide 0.28 dist folder (`pyodide.mjs`, `pyodide.asm.js`, `pyodide.asm.wasm`, `python_stdlib.zip`,
`pyodide-lock.json`, `package.json`; about 12 MB). Without it `etch_code` answers `CODE_RUNTIME_MISSING`.

Start-up: the first run makes a Pyodide memory snapshot (about 2 s once, 21 MB in `~/.cache/etch/code-sandbox/`,
taken before any user code); every runner then starts from it. The MCP server also keeps one pre-started,
never-used runner after its first `etch_code` call. Runners stay one-use. `ETCH_CODE_SNAPSHOT=0` turns the snapshot
off. The envelope's `runner` says `warm` or `cold`.

REPL sessions: over MCP every `etch_code` run is a step of a session (`session`, default `"default"`). The MCP
server process keeps the variables, top-level `def`/`class`/`import` statements and read data of the run
(pickled inside the sandbox, opaque to the host) and restores them into the next run's fresh runner. Names that
cannot be pickled are listed in `session.skipped`; `result` is never kept. The state is cleared on every etch job
whose declared effect is not `read` (any route of this server), when the `workspace.inspect` fingerprint of the open
projects and documents changed, after 30 min idle, by LRU above 8 sessions, and not kept above 8 MB. The envelope's
`session` block ({name, run, kept, skipped, bytes, cleared, note}) says when and why the state was cleared
(`write`, `fingerprint`, `idle`, `evicted`, `reset`, `too_large`). In a script, `etch_api.session.reset()` clears it
now and `etch_api.session.info()` returns the block plus the limits. Limit: a write by another client that keeps
the workspace counts unchanged is not seen. The CLI twin is `etch run SCRIPT --session NAME`
(name: letters, digits, `.`, `_`, `-`): the same rules, kept in files under the etch cache (`code-sessions/`) so
that separate `etch` processes share them; every `etch` client on the machine (CLI and MCP host) clears them on a
non-read job. `etch run --session NAME --info` prints the block's counters and limits, `--reset` forgets the
session (alone, or before a run).

Fingerprint mode: `fingerprint` (MCP) / `--fingerprint` (CLI) is `"workspace"` by default (read `workspace.inspect`
before each session run, as above). `"off"` never reads it, for an instance with a project the caller did not open:
the state is then not cleared on a change of the open documents, but still on every etch write, idle and eviction.

Saved skills: `etch_api.skills.save(name, code, doc)` stores a snippet on the host (`code-skills/<name>.py` under the
etch cache, first line `# skill: <doc>`; one store per machine user, shared by MCP and `etch run`). Name: a Python
identifier of at most 64 characters; code at most 16 KB, syntax-checked with `compile()` and never run on save; doc
one line of at most 200 characters; at most 200 skills. `etch_api.skills.run(name, **values)` runs it inside the
current script (same call cap, read-only rule and timeout; a fresh namespace with `etch_api` and `values`) and
returns its `result`; `load(name)` -> {name, doc, code}, `list()` -> [{name, doc, bytes}], `delete(name)`.
`etch_api.search()` and `help()` list saved skills under the family `skills` (kind `skill`, summary = the doc line).
Skill operations are answered by the host store, never sent to Altium, and do not count against `max_calls`.
Each `save` and `delete` (a host-store write) appears in the run's `trace` as a host event
`{host: "skills.save"|"skills.delete", skill, bytes, sha256, after}` (`sha256` of the code, never the code body;
`after` = etch calls made before it; a `delete` of a missing skill has `deleted: false` and no hash). The calls a
skill makes through `run` are traced like any other etch call. Host events do not count in `calls`.
Errors: `CODE_SKILL_NAME`, `CODE_SKILL_BAD`, `CODE_SKILL_TOO_LARGE`, `CODE_SKILL_SYNTAX`, `CODE_SKILL_LIMIT`,
`CODE_SKILL_UNKNOWN`, `CODE_SKILL_IO`.

## Agent skills

The package ships four skills (`src/etch_for_altium/skills/<name>/SKILL.md`): **etch-core** (daily use,
`etch status`, saves and Sync), **etch-library** (datasheet to footprint, symbol and 3D model),
**etch-model-alignment** (placer/verifier loop for STEP poses) and **etch-review** (read-only design
review). `etch mcp install --client claude-code` copies them to `<project>/.claude/skills/` next to the
`.mcp.json` it writes (skipped with `--no-skills`, or when you decline the config write). Other clients:
`etch skills install --dir <path>` copies them to any folder; existing identical files are left alone.
