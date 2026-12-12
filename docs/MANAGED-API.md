# Plugin API (in-process)

The plugin hosts an authenticated HTTP service inside `X2.exe`.
HTTP work runs on background threads; every Altium API call is serialized onto
UI thread 1 by a WPF dispatcher timer. The service is intentionally typed and
does not expose reflection, shell execution, arbitrary process names, or raw
Altium methods.

Commands written `ProviderDataCli <verb>` below belong to the standalone .NET tool in
`native/managed-plugin/tools/ProviderDataCli` (build it as in [BUILDING.md](../BUILDING.md), then run
`dotnet <build output>/etch.dll <verb>`); they are not `etch` CLI verbs.

## Routes

- `GET /v1/health` is an unauthenticated process liveness probe. Its redacted
  lifecycle section reports configured memory/open-document/reload budgets,
  restart need, startup interruption/stale-lock recovery, watchdog policy and
  the latest lifecycle health event.
- `GET /v1/ready` verifies that the UI dispatcher is configured and includes
  the same redacted lifecycle state.
- `GET /v1/dialog-policy` is authenticated and returns the full governed
  blocking-dialog status, exact registry hash, counters and latest incident
  receipt path. Health, ready and activity expose the redacted form.
- Profiling (off by default, [PROFILING.md](PROFILING.md)): `POST /v1/profile/start`
  (`{"scope": "all" | [actions], "max_events", "include_details"}`), `POST /v1/profile/stop`, `GET /v1/profile`
  (`?top=1..500&job=id,id`: status, top spans by self time, per-action breakdown, overhead estimate),
  `GET /v1/profile/trace` (Chrome trace-event JSON) and `DELETE /v1/profile` (stop and clear). These routes are
  authenticated. Start, stop and DELETE are route-signed (`DELETE` uses the route form like every changing POST).
  The etch pause never refuses them, they never touch documents, and they are served even on an incompatible
  Altium.
- `GET /v1/access-log?limit=1..1000&since=<ISO time>` is authenticated and read-only: the plugin's access log,
  newest first (`rows[]` with `time_utc`, `client`, `client_label`, `mcp_access`, `action`, `kind`
  (`read`/`change`), `targets` (file paths only), `result` (`ok` or the error code), `http_status`,
  `duration_ms`, `job_id`, `remote`: the client's IP address), plus `paused`. No route writes or clears it. Clients name themselves with the
  optional `X-Etch-Client` header (`cli`, `mcp; mode=<full|restricted|read-only>`, `; label=<text>`).
  See [ETCH-PANEL.md](ETCH-PANEL.md).
- 409 `ETCH_PAUSED`: the user turned on **Pause changes by agents** in Altium's etch panel. Mutating jobs,
  self-test jobs and changing routes (`POST /v1/artifacts/content`, `/v1/artifacts/batch/write`, `/v1/altium-compat/records`,
  `/v1/upgrade-check/cleanup`, `/v1/dialog-policy/dismiss`, `/v1/etch/sync`, `/v1/etch/user-save`) are
  refused; reads, job cancel and the dialog-latch clear still work, and a running job finishes. The message
  is the hint "etch changes are paused by the user in Altium's etch panel; reads still work". Only the panel
  can turn it off (no route); `GET /v1/health` reports it as `etch_pause`.
- `GET /v1/openapi.json` describes routes and typed action maturity.
- `GET /v1/capabilities` reports `available`, `canary-required`, or `blocked`.
  `docs/CAPABILITY-MATRIX.md` is generated from the same worker registry and
  CI rejects a stale checked-in matrix.
  A `canary-required` action remains rejected unless its exact action name is
  also present in the local `server.json` `canaryActionAllowlist`. This
  operator-controlled allowlist permits candidate-only validation without
  lying about catalog maturity; it does not bypass the action's own path,
  hash, transaction, or production-scope guards. Unknown and blocked actions
  cannot be enabled by this mechanism.
- `POST /v1/jobs` submits a typed job. The response includes the precomputed
  resource budget before a large job can start: expected document count,
  memory ceiling, render count and estimated native passes.
  Body: `{"action", "params"}` plus, only for the writes of `etch upgrade check`,
  `"self_test": {"work_dir": "C:\\Etch\\canaries\\...\\upgrade-check-<stamp>", "run": "<stamp>"}`.
  The flag lets a write through while its family is still unqualified for the
  running Altium build, and only when every target path of the job is inside
  `work_dir`; everything else stays blocked. `work_dir` must be
  `C:\Etch\canaries\upgrade-check-<stamp>` (named instance:
  `C:\Etch\canaries\instances\<id>\upgrade-check-<stamp>`); every absolute path among the
  params (at any depth, at least one) must lie inside it; `..`, UNC and device paths never
  qualify. The version-2 job signature covers this field (see [Request signatures](#request-signatures)).
- `GET /v1/altium-compat` returns the Altium surface probe of the running build
  (schema `org.etch.altium-probe`, version 1): `altium_version`, `modules_sha256`
  (the Altium modules etch compiles against, hashed on this machine), `surface_sha256`
  (SHA-256 of the active worker's surface manifest JSON), `probed_utc`, `duration_ms`,
  `host {state, reasons}`, `actions {<action>: {state, reasons[{k, type, name, why}], unverified}}`,
  `families {<family>: {qualification: maintainer|selftest|manual|unqualified, record_at}}`,
  `counts {compatible, incompatible, unverified}`, `records_path`, `records_error`.
- `POST /v1/altium-compat/records` (route-signed) appends a qualification record for the
  running build: `{"op": "append", "record": {"kind", "families", "by", "reason", "evidence"}}`.
  The plugin fills in `altium_version`, `modules_sha256`, `at` and writes the file atomically;
  `manual` needs a `reason`. `maintainer` needs `"list": {"data_base64", "signature_base64"}`
  (`etch-altium-compat.json` and its `.sig`): the plugin verifies the Ed25519 signature with the
  update key it ships, refuses a serial lower than the last one it accepted
  (`ALTIUM_COMPAT_SERIAL_ROLLBACK`) and takes the families from the entries for its own etch
  version, surface and exactly this Altium build (`ALTIUM_COMPAT_NO_ENTRY` when none).
  `{"op": "revoke-manual", "record": {"by"}}` removes that user's manual records for the build.
- `POST /v1/upgrade-check/cleanup` (route-signed) `{"work_dir"}` deletes one finished
  self-test work dir (only the `upgrade-check-<stamp>` folder of this instance; never a link).
- `GET /v1/jobs/{id}` reads immutable outcome, diagnostics, lifecycle
  preflight and the terminal portable lifecycle report. While the job is queued or running it also carries
  `progress` (also with `?compact=true`; `null` once it has finished), updated at most ~4 times a second:

  | field | meaning |
  | --- | --- |
  | `label` | what the job is doing now (phase or item); `queued (n ahead)` while queued |
  | `done` | items done; `null` for a step without a count (opening, compiling, capturing) |
  | `total` | items in the step; `null` when unknown |
  | `rate` | smoothed items per second (exponential, 8 s time constant) |
  | `eta_s` | seconds left; `null` until there are 3 samples over 2 s, with an unknown total, or while stalled |
  | `elapsed_s` | seconds since the job started |
  | `stalled` | `true` when the count has not moved for 5 predicted item times (at least 10 s) |
  | `queue_ahead` | queued jobs that run before this one (queued jobs only) |

  Actions report through `JobProgress.Report(done, total, label)` / `JobProgress.Phase(label)` (and every worker
  activity report); a report never throws into the action. `bulk.execute` and `change_set.apply` count their own
  steps and show the nested action's progress as the label's detail.
- Lifecycle memory: the report's ceiling is C = min(K, max(cfg, open baseline + action headroom)) with cfg
  `lifecycleMemoryCeilingBytes` and the hard cap K `lifecycleMemoryHardCapBytes`. A live private-memory sample over
  K during `design.annotation_swap.apply` aborts the apply at its next native-pass boundary with 507
  `MEMORY_BUDGET_EXCEEDED_DURING_APPLY` after a byte-exact rollback (the report gets that finding, status
  `failed`). At job end `restart_policy` carries `end_private_memory_bytes` (private memory after the closes),
  `memory_restart_required` (advisory: end over cfg; no forced restart) and `memory_restart_armed` (end over K):
  only an armed job sets `restart_required`, and every later lifecycle preflight in that Altium process refuses
  with `MEMORY_RESTART_REQUIRED` until the instance is restarted.
- A post-job check failure never hides what a writing action did. The document lifecycle reconciliation
  (`DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED`, e.g. `BLOCKING_MODAL_INCIDENT_DURING_JOB`) and the native Messages
  check (`NATIVE_MESSAGES_ERROR`) run after the action has returned, so they cannot undo its write. When one of them
  fails after a writing action (or one whose capability is unknown) returned, the job stays `failed` (never
  success) and `error.details` keeps the check's own fields plus:

  | field | meaning |
  | --- | --- |
  | `action_outcome` | `committed_unverified`: the action returned success and may have written; a later check failed |
  | `action_ran` | `true` |
  | `result_preserved` / `action_result` | the action's own result (receipt, journal, verification), unchanged |
  | `result_spilled` | `true` when the result was over the in-memory job limit; `action_result` is then the job result file reference |
  | `evidence_paths` | `{field, path}` of every `*_path` result field (top level and one level down) naming a receipt, journal, backup, rollback, ledger, approval, manifest or verification file |
  | `declared_files` | each declared target file: `path`, `change` (`changed`, `unchanged`, `created`, `deleted`, `absent`; length and write time against the job start) and its current `sha256`; every file a named journal backs up (`resources[]`) is listed too, the ones the params did not declare with `source: journal` and `change` by SHA-256 against the backup (`unknown` without both hashes) |
  | `rollback` | `automatic: false` (etch rolls back only inside an action, before it returns), `journal_available`, `journals`, `next_step` |

  If these details cannot be built, the error still carries `action_outcome: committed_unverified` with
  `result_preserved: false` and `result_preservation_error`. Read-only actions keep the plain error. Check the
  `declared_files` in Altium; to undo, close the documents and restore the named journal's backups (each
  `resources[]` entry: copy `backup` over `path`, then check the copy against its `sha256`), or revert through
  version control. There is no rollback action to call.
- Every accepted job is atomically journaled before execution, again at native
  start, and at its terminal outcome. On extension startup, leftover queued or
  running journals become `interrupted`—never silently successful—and stale
  per-document mutation leases are recovered. `GET /v1/recovery` exposes that
  startup report. A job restarted mid-write is rolled back from its byte backups where
  that is safe; `GET /v1/recovery` lists each such job's `restart_rollback` {job_id, status,
  reason, restored_paths}, and `GET /v1/jobs/{id}` of that job carries the same
  `restart_rollback` {status, reason, restored_paths} (`etch job <id>`, `etch recovery`). `POST /v1/jobs/{id}/replay` hash-verifies the exact stored
  action/params and requires a fresh idempotency key (and normal request
  signature when enabled) before enqueuing a linked replay job.
  The Altium recovery canary proves terminal replay, tamper rejection, queued-job
  interruption after a forced host restart, stale document-lease removal, and
  explicitly linked replay of the interrupted request.
- Every job, including read-only inspection, takes deterministic document
  leases and runs a native complete-server-module document census. Preflight
  fails before dispatch on stale file-backed documents, conflicting leases,
  governed modal hard stop, configured memory excess, or exhausted worker
  generations. Postflight classifies every document by ownership, closes clean
  job-owned documents after their final consumer, preserves modified documents,
  restores a requested operator-visible document, and compares actual resource
  use with the announced budget. Canonical lifecycle hashes exclude advisory
  paths, timestamps, process/session identifiers and other machine-local
  metadata. `ProviderDataCli verify-document-lifecycle --input REPORT` verifies them
  without Altium.
- `POST /v1/jobs/{id}/cancel` cancels only work that has not entered Altium.
- `GET /v1/jobs/{id}/stream` pushes one job's state as server-sent events (`text/event-stream`) instead of the
  client polling: `progress` (the compact job, as `?compact=true`) on every status or progress change, a comment
  heartbeat every 2 s, and `done` with the finished job (full, or compact with `?compact=true`), after which the
  stream ends. A stream lasts at most 10 minutes (`timeout` event; reconnect). A finished or archived job answers
  `done` at once. A job reply offers it as `stream` while the job is not finished; the CLI and MCP use it and fall
  back to polling when it is missing (older plugin) or breaks.
  The long poll stays: `GET /v1/jobs/{id}?wait_ms=N` (at most 25 s) answers when the job finishes, and with
  `&progress_after=V` also as soon as its change version passes `V` (the `X-Etch-Change-Version` response header).
- **Coalescing and batching.** Identical read jobs that are queued at the same time run once: same action, same
  parameters (member order does not matter), same caller kind and MCP access mode, and no write queued and no Altium
  document change (modified, saved, opened, closed) in between.
  Each caller still gets its own job id, idempotency key, progress, result and access-log row; the reply names the
  shared run as `coalesced_with`. Writes, self-test jobs and UI or plugin actions (`system.`, `show.`,
  `selection.`, `ui.`, `workspace.`, `document.`, …) always run on their own. One visit to Altium's UI thread runs
  several small queued reads in a row while it stays within about 50 ms (at most 16 jobs); a write always runs
  alone, `outjob.run`, `release.run` and `library.package.compile` (judged by their Messages errors) never share a
  visit, a long job ends the visit, and the UI state is checked again before every job, so Altium stays responsive. Every job keeps its own pause check, Altium
  compatibility preflight, document lease, dialog check and lifecycle report.
- **Pipelining.** Altium's UI thread does only Altium work: a finished job's result serialization (and the result
  file for a result over 16 MiB), its terminal journal record, event and access-log row are written on a background
  lane while the next job already runs. Render actions write their PNG and sidecar files the same way while Altium
  renders the next item; any later read of such a file waits for that file, and a job answers only after all its
  files are on disk. The bytes written are the same as before.
- **Quiet Altium during batch writes.** `bulk.execute`, `change_set.apply` and `*.apply` / `*.converge` jobs that
  contain no render, capture, preview or show step run inside Altium's own batch brackets
  (`IProcessControl.PreProcess`/`PostProcess` and the Messages panel's `BeginUpdate`/`EndUpdate`), so Altium does not
  repaint after every change. They are always restored when the job ends, also when it fails, and earlier the
  moment the job captures the screen or reaches a step that may show a dialog (a capture never sees a frozen
  canvas). `server.json`
  `"quietBatchWrites": false` turns this off.
- **Engine warm-up.** At least 2 minutes after Altium started (its own start-up must be over first) and once it has
  been idle for 3 s, the plugin starts the PCB, schematic and 3D engines (no document is opened), one engine per 3 s
  idle window so a job that arrives in between runs first, and the first job of the day does not pay for them.
  `/v1/health` reports it as `warm_up` (`status`, and per engine `started`, `already-running`, `not-installed` or
  `failed`); `server.json` `"warmUpAtStart": false` turns it off.
- `GET /v1/events?after=N` reads ordered lifecycle events.
- `GET /v1/ipc-sessions/{id}` reads IPC queue progress without blocking the
  UI-thread dispatcher.
- `POST /v1/etch/user-save?path=...` represents an already-completed native
  save edge. It classifies and enqueues only: it never opens, focuses, resaves
  or pulls a document inline. It and `POST /v1/etch/sync?path=...` refuse a
  path outside `allowedRoots` (403 `PATH_NOT_ALLOWED`) before any file access,
  so a network path is never opened. Native notification callbacks retain their
  debounce; this explicit settled-edge test route queues immediately. The
  runtime save pipeline covers SchLib, PcbLib, SchDoc, PcbDoc and PrjPcb. It
  publishes freshness only when the source hash still matches the event hash,
  records failures without opening a dialog, and runs Altium object-model work
  serially. Background SchDoc refresh disables optional native captures so
  visible/focused editor state is never a mirror precondition.

All routes except health and ready require a bearer token. The plugin also
canonicalizes every supplied path against its own `allowedRoots`; security does
not depend on the calling controller.

### Governed unsolicited blocking dialogs

Before any policy lookup (after the hard deny), the host monitor recognises a pure progress window
(`DialogStructuralIdentity.ProgressWindow`): a WinForms window titled `Draftsman` with exactly one progress bar,
text labels and no button, edit, list or menu. It is waited for, never pressed or closed: the incident is
`waiting-progress-window` / `DIALOG_PROGRESS_WAIT` (not blocking, so the job's lifecycle check does not fail),
the window is skipped while other dialogs are searched, its structure is re-checked every 2 s (a changed window
is classified again from scratch) and a window still open after 10 minutes latches `DIALOG_PROGRESS_TIMEOUT`.
Denied sign-in/account/365 windows are classified with CamelCase form classes too (`TEnterpriseSignInForm`,
`TA365LoginDlg`) and fail with `ALTIUM_SIGN_IN_REQUIRED` (OWNER H240): the window is closed by WM_CLOSE with no
input (at most its exact Cancel is pressed), the incident is recorded (`blocked-sign-in`, `denied-cancelled`, or
`denied-closed` when the parent of an after-child chain turns into one), and the job fails with the hint to sign in
to Altium yourself, then retry. There is no advisory pass and the bridge never resubmits.

The stable host loads `config/dialog-policy-registry.json` from its immutable
extension release. Policies are matched by **structural identity**
(`DialogStructuralIdentity`, shared by host and Worker): form class, title
(exact, or a per-dialog fully anchored pattern) and the control skeleton —
control classes, class ancestry, stable control IDs and Delphi component names,
and button captions. Displayed text, edit values, selection, enabled/checked
state, styles, geometry and virtual tree/list rows are audit content only, so a
dialog keeps its identity as its contents change. The audited profiles live in
`config/dialog-structural-identities.json` (embedded in both assemblies; the
content-hash aliases recorded when each dialog was first proven map onto them)
and are never learned from a live window. The raw class/title hard deny-list
(license, sign-in, account, Altium 365, Workspace login) is checked before any
normalization, match or lease; a denied dialog is cancelled or closed (retried
at most every 2 s until it is gone), the item stops and the incident is
receipted. Entries require an operator approval record, candidate-only discard
proof, production `stop` behavior, a bounded action and a daily escalation
threshold. The installer fails when the registry is absent; the host fails
readiness when it is invalid.

The monitor runs inside the Altium process on a dedicated background thread.
It only enumerates process-owned HWNDs and uses timeout-bounded `BM_CLICK` plus
the declared `WM_CLOSE` fallback; it does not touch the Altium object model,
global input, coordinates, pixels, clipboard, focus or foreground state.
Unknown fingerprints and any policy/precondition mismatch remain open, write a
structure-only receipt, fail queued jobs and enter a dispatcher hard stop.
Fleet and the review inbox retain that incident even while `/v1/ready` returns
503. Every approved action writes a BOM-free incident receipt and health event.

**Window text stays in the process.** Errors, incident receipts, health events and
results describe a window by structure only (`DialogPrivacy`): form class, title
(paths and file names replaced by `<redacted>`), the structural identity (skeleton,
button captions and stable names; marked `redacted` when a caption had to be
redacted), the button set and control counts, plus the content hash. Displayed
text, edit values, tree/list rows (a Windows file dialog's folder list) and paths
are never reported; text rules read the native text in process and the receipt
keeps only its element count and hash. An `ACTION_DIALOG_UNKNOWN` error's
`structural_identity` is the entry a new profile in
`config/dialog-structural-identities.json` needs (its `fingerprint_sha256` is the
alias); a `redacted` one has to be captured on the host.

**Invoked control.** A handled declared dialog records the control the action
driver pressed as `invoked_control` (on the driver's dialog event, and in action
journals/receipts that list `governed_dialogs`): `name` (the control's own label;
always equal to the declared control text, a differing live label is never
recorded), `automation_id` (UI Automation id, or the Win32 control id; null when
empty), `control_type` (UI Automation control type; null for Win32 children),
`control_class`, `matched_by` (`uia-name` or `window-text`) and `activation` (the
declared `ControlActivation`). A `delegated-active-action` incident written by the
dialog monitor carries `invoked_control` with `matched_by` `declared-allow-list`:
the single control the matched per-action allow-list declares, which the action
driver owns (null when the matched entries declare more than one control). The
incident is written at delegation time, before the press; the driver's own record
is the proof that the press happened. No other window text is recorded.

An action that deliberately opens a native dialog declares it up front with
`ActionDialogPolicy.Start(action, allowList, timeout)`. Each entry names one
audited structural identity and one control by exact class and caption (unique
in the dialog), how that control is pressed (`ButtonMessage` = `BM_CLICK`;
`ExactControlMouse` = client-centre mouse messages to the same control, only for
controls proven to ignore `BM_CLICK`; `UiaInvoke` = UI Automation Invoke on the
one button element with that class and name, for WPF dialogs whose buttons are
not child windows; exactly one route per control), an optional named preparation
step and an optional follow-up control pressed after a child modal closes. The
driver writes an expectation file; the monitor independently confirms each
episode (same process, process start time, session, window and structure) by a
delegation acknowledgement before anything is pressed. Unknown dialogs are
closed without pressing a control and fail the action; a lease on a matched
window survives content changes but never a class/title change. WPF host windows
(`HwndWrapper[<domain>;;<guid>]`, a new GUID per Altium process) are matched by
their canonical class `HwndWrapper[<domain>;;*]` and a skeleton of WPF
automation ids and button captions. Altium popup menus (`TdxBarSubMenuControl`,
for example the Rules Editor tree's context menu) have no child windows: their
identity is the complete set of entries (class and caption), so any added,
removed or renamed entry fails closed, and a declared `UiaInvoke` control there
is the one menu item with that caption. Only the entry etch presses is checked
against the hard text denylist (the monitor never acknowledges a denylisted
entry, and the menu then blocks as an unknown dialog); the other entries are
part of the identity. Dialogs opened by the entry are handled as usual: declared
ones by their own identity, unknown ones by the denylist and fail-closed path.
A window hidden after its control was pressed counts as closed. The menu's
drop-shadow windows (`TdxBarShadowPart`: layered, untitled, no child windows) are
recorded as decoration only while a popup menu of the process is visible.
Altium's heads-up info overlay (`TForm_HeadsUpInfoTranslucent` with no child
windows and no UI Automation elements, seen over the PCB editor while a board
saves) is recorded as passive (grant H88-B14C): it is neither clicked nor closed
and the action continues; any variant with controls fails closed as usual.
The multi-board assembly editor's menus (`TxpBarSubMenuControl`) are popup menus
too. Some menu items accept UI Automation Invoke without running their command
(the Rules Editor tree's *Import Rules...*); for those, `MenuItemMouse` posts
left-button down/up messages to the popup window at the centre of the one item
with that caption, taken from its UI Automation bounds. The centre must lie in
exactly that item and in the window's client area; no cursor or global input is
used. A declaration may also name audited `Variants` of the same dialog (same
class and title) captured at another moment: Windows file dialogs add address
bar rows shortly after they open, so the Import File dialog is declared with
both structures. The expectation lists them as `structural_identity_variants`,
and the acknowledgement names the one that matched. A dialog can also be
captured before it has finished drawing (a test machine, about 1 in 9 Import File
openings: a 50-row structure before the address band). Drawing-race settle: a
window whose class and normalized title EXACTLY equal a profile (or variant)
declared by the CURRENT action, but whose structure is not a declared one yet,
is re-captured every 100 ms for at most 1.5 s (`DialogDeclaredSettle`) — by
the host monitor after its first delegation attempt failed (only for armed
expectations of the running action, never with a registry policy) and by the
driver beyond its generic 1.5 s classification wait. Nothing is pressed, closed
or sent during the settle; a hard-denied title still wins at once. On a match
the dialog is handled normally and the event records `settleMs` (driver),
`monitorSettleMs` (from the acknowledgement's `settle_ms`) and
`transientStructureSha256`; without a match it fails closed exactly as before
(`DIALOG_POLICY_UNKNOWN`, the receipt reason names the transient structures).
Undeclared classes/titles and windows outside an action never settle. The
monitor half lives in the host and goes live only with a host install. The driver never presses a
control of a dialog that is disabled because its own modal child is open (for
example a selector or confirmation it opened); it waits, bounded by the session
deadline, and fails with `ACTION_DIALOG_PARENT_BUSY` if the child stays open.
A declaration may name a `Then` control: a follow-up on the same dialog after a
primary control that does not close it (for example "Save All" in Altium's
Unsaved Changes dialog, followed by OK). After the primary press the dialog must
still be open, no child modal may have appeared, and the structure must still
match; then the declared named `Verify` check runs (for C5: the listed documents
are exactly the action's own and every row shows the expected choice), the
structure and control are checked again, and the follow-up is pressed once. Any
mismatch presses nothing more except an independently declared Cancel on the same
structure, and fails with `ACTION_DIALOG_THEN_CHECK_FAILED`. `Then` excludes
`AfterChild`, needs a named `Verify`, and never uses `MenuItemMouse`. Popup menus of non-modal
editors (the multi-board assembly editor) leave their owner enabled, so the
monitor's blocking-dialog scan does not see them; while an action runs, the
monitor also offers each visible popup menu to the same exact delegation check.
Only a declared structure and control is acknowledged; any other popup is left
alone there (the action's driver closes undeclared windows during a job).
The monitor sends its acknowledgement before
it collects the slower advisory text evidence, and the driver waits up to 30 s
for it. Both capture UI Automation with the same walker, which skips single
unreadable elements instead of losing the whole tree.

Every newly encountered dialog must also be visually inspected before a policy
is authored. The screenshot is evidence of the controls, defaults, grouping and
operator-visible intent that accessibility metadata alone cannot establish; the
native HWND/UIA fingerprint remains the machine gate. A policy must configure
and read back the complete declared option set rather than accepting unexplored
defaults. The visual artifact and native incident fingerprint are both cited by
the policy-change receipt.

The seed crash-recovery acknowledgement is additionally gated by process age,
dispatcher idle state, one-button cardinality and exact watchdog
`unexpected-exit` → current-process `launched` lineage. This context is
required because the installed VCL provider paints the message body without
exposing it through HWND text, UIA TextPattern or MSAA; a generic Information
shape alone is never sufficient. A fixed startup canary is available only via
the explicit candidate-root `dialog-policy-observation-canary.requested`
marker and is receipted with context mode `fixed-canary`. On a candidate host,
new entries may be added and are listed for review; production dialogs always
stop.

## Typed action schemas

`generated/action-schemas.json` holds a JSON Schema (draft 2020-12) of the params of every managed action whose
handler params can be read from the source (all but the two worker-control actions), plus result schemas for a
growing read set (`etch_ask`, `etch_summary`, `outjob.inspect`, `pcb.query`, `sch.query`). Params come from one source,
`generated/action-params.json` (types, `required`, defaults, `enum` where the handler checks allowed values;
`additionalProperties: false` where the handler has an `UNKNOWN_FIELD` check; the shared paging names `limit`/`page`
appear as aliases of the native param). Result schemas describe the compact reply (`paging`: limit, page, truncated,
next_page; multi-row reads as columnar `{columns, rows}`, or row objects with `verbose`) and stay open objects, so a
new key is not a break. Client verbs (`pull`, `status`, ...) get param schemas under `verbs`, generated from the
same argparse rows `etch describe` lists: closed (unknown keys fail like `etch_exec`), long-flag spellings as aliases,
required mutually exclusive options as `oneOf`. `counts.results_need_capture` lists read-set names whose reply has
no recorded public sample yet (their result schema waits for a VM capture). `scripts/generate_action_schemas.py`
writes the file (`--check` in CI), reading the params from the handler source with the same reader that writes
`generated/action-params.json` and the results from the recorded replies with the same reader that writes
`generated/reply-schemas.json` (never from those files, so generator order does not matter);
`fixtures/action-schemas/` holds one example params object per action and a recorded reply per result schema,
validated by `tests/test_action_schemas.py`. Read one name with `etch describe <name> --schema` or MCP
`etch_describe {"name": ..., "sections": ["schema"]}`.

## Request signatures

When `server.json` sets `requireSignedRequests` (always on for remote clients), every authenticated
state-changing request and the two raw-data reads (`GET /v1/artifacts/content`, `GET /v1/ui/snapshot.png`)
carry `X-Etch-Timestamp` (Unix seconds, inside the replay window), `X-Etch-Nonce` (single use, at most 128
characters) and `X-Etch-Signature` (lowercase hex HMAC-SHA256 under `ETCH_HMAC_SECRET`) over a canonical string
(`RequestSignatureCore`; fields joined with `\n`):

- Job form, version 2 (`POST /v1/jobs`, `POST /v1/jobs/{id}/replay`, `POST /v1/dialog-policy/dismiss`):
  `etch-job-v2`, timestamp, nonce, action, `Idempotency-Key` (empty when absent), the raw JSON text of `params`
  and the raw JSON text of the top-level `self_test` value (empty when absent), each value exactly as sent in the
  body. This covers every top-level field of a job request. From 1.8.1 the etch client signs a request that
  carries `self_test` (the writes of `etch upgrade check`) with this form; such a request needs a 1.8.1 or newer
  plugin, and the client names that upgrade when an older plugin answers `REQUEST_SIGNATURE_INVALID`.
- Job form, version 1: timestamp, nonce, action, `Idempotency-Key`, raw `params`. The client signs every job
  request without `self_test` with this form, so it works with every 1.8.x plugin. The plugin accepts it only for a
  request without `self_test`; a version-1 request that carries `self_test` is refused with 401
  `REQUEST_SIGNATURE_REQUIRED` (the message names the client upgrade).
- Route form (every other authenticated POST and DELETE, and the two raw-data reads): `etch-route-v1`,
  timestamp, nonce, the `X-Etch-Instance` header as sent (empty when absent), method, route-relative path, raw
  query string, body SHA-256 (an upload's declared `sha256`).

The forms start differently (`etch-job-v2`, digits, `etch-route-v1`), so a signature for one never verifies as
another. A wrong signature is 401 `REQUEST_SIGNATURE_INVALID`, missing headers 401 `REQUEST_SIGNATURE_REQUIRED`,
a reused nonce 409 `REQUEST_REPLAYED`. Headers outside the signature (`X-Etch-Client`, and `X-Etch-Instance` on the
job form) only label the access log or make the plugin refuse a request aimed at another instance; they never
widen what a request may do.

## Promoted Altium operations

- `system.ping`: verified on UI thread 1.
- `system.servers`: verifies the six required installed Altium server modules,
  including CAMtastic,
  from the active X2 installation directory. This is an intentional narrow
  non-native fallback: both exhaustive registry enumeration and targeted native
  lookup reproducibly terminated the host with an access violation during cold
  boot, before managed exception handling could run. Detailed commands remain
  available through the explicit native `system.server_commands` action after
  the selected server is initialized. A requested name with no known module
  file is not checked: it is listed in `not_probed` with a
  `not_probed_reason`, not in `unavailable`; `unavailable` means a known
  module file is missing.

- `cam.verify.inspect` is the promoted, fail-closed CAM verification gate. It
  opens an allowlisted generated CAM source and returns a source/hash-bound
  native layer inventory, aperture/tool summary, primitive counts and extents
  through an exact CAM module-hash binding (private overlay). `cam.verify.capture` returns the
  same authoritative inspection plus optional visual evidence status.
- A narrow exception permits only process-owned,
  in-process, exact class/title/control-layout handling of CAMtastic's Export
  Bitmap and Save As dialogs. It forbids global input, screen coordinates,
  pixels, clipboard and OS foreground manipulation; mismatch/timeout requires
  guaranteed `WM_CLOSE` dismissal. On the currently bound build, the command's
  pre-dialog selection requires screen-coordinate state and no compliant
  document-coordinate entry point exists. Capture therefore reports
  `CAM_BITMAP_SELECTION_REQUIRES_COORDINATE_INPUT`, generates no image and
  leaves the typed gate passed. This is explicit evidence degradation, not a
  bitmap success claim or a weaker gate. See
  `etch-operations-m17-native-cam-verification.json`.
- `cam.verify.dialog_probe` takes `command` (default `FileSaveBitmap`). The
  closed allow-list adds the five CAMtastic export commands `GerberWrite`,
  `DrillSave`, `FileExportODB`, `FileExportIPCD356A` and `FileExportNetList`
  (dialog census, main grant H88); any other value is refused with 400
  `CAM_DIALOG_COMMAND_NOT_ALLOWED` before a document is opened. A census call
  opens the CAM copy, runs the one command and, inside the same job,
  fingerprints every new visible captioned process-owned window (class, title,
  controls; non-button text withheld; at most 4 fingerprints, `dialog_count`
  counts all) and closes it with `WM_CLOSE`, the Cancel equivalent. OK/Save is
  never pressed. The reply carries `status` (`observed-and-dismissed`,
  `no-dialog-observed` or `dismissal-incomplete`), `dialogs`, `dialog_count`,
  `sign_in_observed`, `remained_open`, `deadline_reached` and `dismissal`. At
  `timeout_ms` every new visible window is closed (fail closed). Run it on a
  copy only: a command that writes without a dialog is not detected.
- `system.worker.status` / `system.worker.reload`: inspect and atomically
  activate a hash-bound action DLL without changing the X2 PID. Reload refuses
  while an asynchronous native operation owns Altium. Altium pins assemblies
  that resolve its SDK types, so status exposes `retired_context_count`,
  `reloads_remaining`, and `restart_required`; a reload past `workerReloadBudget`
  (server.json, default 16, 1..32) or, with any generation retained, over the
  lifecycle memory ceiling (`lifecycleMemoryCeilingBytes`) is refused with
  `WORKER_RESTART_REQUIRED` (`details.reason`: `reload-budget` or
  `memory-ceiling`). The hard limit of 32 sits well below a live run of
  46 retained generations with a full job mix and no fault. On a dev
  install (`developmentWorkerReload: true`), `etch dev reload` then recycles
  that instance's Altium through its watchdog (a planned recycle once Altium
  is idle, not counted as an unexpected exit), waits until the new X2 reports
  the staged worker hash, and writes an `org.etch.worker-auto-recycle`
  receipt; the command prints `status: recycled`. Release installs never
  auto-recycle. Hot reload is a dev-host feature: unless
  `server.json` sets `developmentWorkerReload: true`, a reload with an active
  worker is refused with `WORKER_RELOAD_DISABLED` (release installs update by
  reinstalling and restarting Altium); status reports `reload_enabled`. The standalone unload probe verifies
  that non-SDK contexts remain genuinely collectible. The worker and shared
  provider data-plane DLL are copied and SHA-256-verified together, and the
  protocol probe dereferences the provider codec so a missing dependency fails
  during reload rather than on the next action.
- `system.occ_probe`: non-mutating, diagnostic-only access to the installed
  OCC-family interfaces. Each invocation
  runs one allowlisted probe and records raw native statuses, elapsed native
  time, process identity, installed module hashes and the hash-bound
  `installed-native-default` healing profile. A governed campaign starts a
  distinct interactive Altium process per probe, waits for the native activity
  signal to become idle, and enforces a 15-second external deadline; a hung
  process is killed and fails the campaign. `etch occ-probe-verify` verifies the <!-- etch-cli:skip (internal lab verb, not in the public CLI) -->
  complete matrix without Altium, including unique process IDs, common build
  fingerprint, AP214 labels, measured bbox padding, shell-only input,
  exploration, face classification, transforms, minimum distance, deterministic
  independent loads and mesh iteration. The installed `IOCCDocument` ABI has no
  color getter, so color survival is explicitly unobservable and forbidden as
  placement evidence. The wrapper transfer/export route is likewise excluded from
  geometry authority because its output re-imported as a void shape. No UI
  focus, visible document or design renderer is used by the probe action.
- `sync.document.contract`: returns the shared save-event catalog and optional
  path classification used by the plugin and standalone .NET CLI. Stable
  identity is typed canonical path state; the debounce fingerprint additionally
  binds the current native SHA-256. Unsupported or presently lossy document
  kinds carry explicit blocker codes and no pull action.
- `sync.self_write_guard.probe`: candidate-only diagnostic proving that the
  cross-assembly self-save lease and exact file-hash note suppress re-entrant
  pulls without changing document bytes.
- `sync.mutation_guard.probe`: candidate-only diagnostic executed by the stable
  host dispatcher. It proves every successful mutating action runs inside the
  central save-hook suppression lease; exact file-hash notes are published only
  after message-error policy still considers the action successful.
- `workspace.inspect` / `project.inspect`: typed project, document, variant,
  hierarchy and harness-count inspection. A document of an open harness
  project (`.PrjHar`) reports `primary_implementation` and
  `harness_connector_count` as null in `workspace.inspect` (Altium's harness
  document adapter does not implement them); the rest of the inventory is
  unchanged.
- `workspace.close_documents`: closes explicit paths plus optionally focused and
  loaded project documents through the native client. With `paths`, only those
  paths close unless `include_loaded_project_documents` / `include_focused_document`
  are set; a call without `paths` closes every loaded project document and the
  focused document. Modified documents are
  preserved unless `force_modified` is explicitly set (a SchDoc is reloaded from
  its file before the discarding close, since Altium keeps project documents
  loaded after a close; one that stays modified stays open and is listed in
  `discard_warnings`); batch canaries use this
  action in `finally` blocks to keep long-lived VM memory bounded.
- `workspace.close_project`: closes an explicit project (`project`, like
  `workspace.open_project` and the `project.*` actions; `project_path` stays a
  deprecated alias; or `project_handle` from `workspace.inspect`; neither is
  `PROJECT_PATH_REQUIRED`; `project_handle` applies only for a project outside the
  work root: `workspace.inspect` lists no handle for a project inside it, which
  is closed by `project`, its path, and an unknown handle is
  `PROJECT_HANDLE_NOT_FOUND`) through the typed
  workspace API after its documents are closed and verifies that it disappeared
  from the native project inventory. Repeated project canaries use it to avoid
  retaining a new project object graph after every test run.
- OutJob operator visibility is project-context-sensitive. Opening an OutJob as
  a Free Document before loading its owning project gives the transient native
  model `ProjectPath=Free Documents` and `IsMissingFiles=true`, even when its
  persisted bytes are correct. Visual-review harnesses must load the project
  first; if the OutJob is already open in free-document context, close the
  unmodified instance and reopen it, then require `outjob.validate` to report a
  valid project binding and every enabled source/container binding as `bound`.
  A red connection is an Altium error indicator, commonly caused by page setup
  that the selected container does not support. Validation reads the native
  `IWSM_PageOptions` state and fails closed with
  `PAGE_SETUP_CONTAINER_MISMATCH`; pixels are corroboration, never authority.
  This follows Altium's official [Output Jobs documentation](https://www.altium.com/documentation/altium-designer/preparing-for-manufacture/output-jobs#why-is-my-output-to-container-link-red),
  which says the enabled link is green when valid and red when the generator's
  Page Setup is unsupported by the selected medium, and its
  [Printed Data documentation](https://www.altium.com/documentation/altium-designer/preparing-for-manufacture/output-jobs/printed-data#indication-of-unsupported-paper-size-in-target),
  which states that generation/preview/printing is blocked until the paper size
  or target medium is corrected.
- `project.compile` / `project.compile_diagnostics`: native `DM_Compile`, typed
  violations and native compiler messages with bounded pages and optional
  atomic JSON artifacts. Candidate `load_mode: "shown_loaded"` opens the
  declared project and explicitly loads its schematic sources;
  `require_nonvacuous: true` checks the source and flattened part/net census
  in that same invocation. Opt-in `include_connectivity: true` requires both
  settings and reads the compiled netlist from that exact `IProject` object,
  avoiding a second path resolution that could return an empty hidden project.
  This additive path is source-built but not yet behaviorally promoted on the
  isolated host; an exhausted worker hot-reload budget requires a coordinated
  graceful Altium restart before its native canary.
  `include_harness_definitions: true` has the same preconditions and captures
  native harness definitions from that same compiled project object. The
  candidate-only `schematic.sheet_book.apply` uses both captures for its
  project-level netlist and Harness gates. Its first-book and existing-book
  update paths are source-built, with exact directory-snapshot rollback for
  updates, but remain canary-required and unpromoted until native apply,
  empty-second-plan and forced-failure rollback proofs pass.
  Sheet book rules (`schematic.sheet_book.plan|apply`, `etch sheets`):
  - `template_path` resolves like a `project.scaffold` template: a full path stays as given, a relative name (such as
    `blank.SchDoc`) resolves under etch's template root `C:\Etch\templates` and may not leave it, and a path outside
    the allowed roots is refused at plan with `SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS`.
  - The sheet template is copied into every new page, so it must be blank: a template with design objects (parts,
    sheet symbols, sheet entries, ports, wires, buses, bus entries, net labels, power objects, junctions, harness
    objects, blankets, directives, No ERC markers) is refused in the plan with `TEMPLATE_NOT_BLANK`, which names
    each kind and count. Title-block graphics (lines, text, rectangles, images) and sheet parameters are allowed.
  - Altium's Automatic net identifier scope compiles a project hierarchically only when some sheet symbol has a
    sheet entry; otherwise it compiles flat and child-sheet parts lose their sheet path. A new book whose sheet
    symbols have no entries is therefore created with the Hierarchical scope (`eFlatten_Hierarchical_GlobalPorts`:
    sheet entry to port, power ports global); the receipt records it under `net_identifier_scope`, read back
    after the cold reopen. An existing project in another scope is refused in the plan with
    `BOOK_HIERARCHY_COMPILES_FLAT`; add a sheet entry or set the scope with `project.options.apply`.
  - `expected_netlist` lists pins as `sheet:<PAGE>::<designator>.<pin>`. A multi-part pin may use the component
    designator without the part suffix (`U1.B1` for `U1A.B1`) when the suffixed form is not listed. An
    unconnected pin compiles as a one-pin net with an Altium auto name; it need not be listed: a one-pin net
    whose member and net name the plan never mentions is reported in `unlisted_single_pin_nets`, not as a
    mismatch. A pin Altium lists twice under the same net name counts once.
  - `allowed_compile_warnings` (apply; CLI `etch sheets apply --allow-warning KIND`, repeatable) names Altium
    compile WARNING kinds (TErrorKind names, for example `eError_NetsWithNoDrivingSource`) this book accepts.
    Errors are never allowed. `PROJECT_COMPILE_DIAGNOSTICS` names the blocking kinds in `blocking_kinds`; each
    compile violation row carries `error_kind_name`. The receipt records the list and the matched warnings.
  - A rolled-back apply writes its journal to `*.rolled-back-<UTC>.json`, never to the receipt path, so a retry
    into the same folder is not blocked by `BOOK_RECEIPT_EXISTS`.
- `project.compile.explain`: runs the hash-aware native incremental compiler
  and records changed/removed documents, the reason for document-local versus
  full compilation, dependency scope, and optional full-compile semantic
  equivalence.
  The `skipped` and `native-document-incremental` modes are live only on a
  project the user already has open in Altium: etch closes the sheets it opened
  after every action, so each call on a project that is not open loads it fresh
  and compiles in full (mode `full-native-sources-not-loaded`).
- `design.state.inspect` / `design.state.diff` / `design.state.plan` /
  `design.state.apply`: version 2.1 desired-state orchestration over selectable
  project, schematic-connectivity, PCB geometry/placement,
  stackup/drill/impedance, rules/classes/xSignals, library, BOM/variant,
  OutJob, and MbsDoc/MbaDoc scopes. Each native scope is independently
  content-addressed. Semantic desired values exclude observed timestamps,
  source hashes and diagnostic state; separate observation hashes retain that
  evidence without making post-mutation convergence impossible. Plans are
  side-effect-free and require explicit promoted
  native change-set operations for drift; apply uses all-resource backup and
  rollback, then reinspects and rejects any remaining drift. Unowned routing,
  primitives, graphics, parts, and mates are preserved. The established
  `project.snapshot` 1.1 contract remains supported unchanged.
  Project-owned SchLib/PcbLib/MbsDoc/MbaDoc documents are discovered from the
  native project automatically; external documents can be supplied explicitly.
  OutJob state records every medium, enabled generator, variant, print order
  and persisted output path for deterministic round trips.
- `bom.inspect` / `bom.diff` / `bom.plan` / `bom.apply` / `bom.export`:
  canonical component and grouped BOMs come from Altium's compiled parts,
  source/library identities, native component parameters, variants and
  alternates. Quantity, designator lists and group identities are derived and
  immutable. Apply only edits explicitly identified source SchDoc parameters
  and project variants, with project/document hash guards, backup, safe-save,
  reopen, compile and native readback. Export supports canonical JSON/CSV,
  JLC-compatible CSV, and delegates XLS/XLSX/PDF to an authored,
  variant-specific native OutJob and its correct folder/PDF container.
  Live JLC/Mouser/DigiKey sourcing remains outside the isolated VM.
  `bom.plan` diffs every update against the saved source component: the plan
  lists the parameters it would set or remove (`changes`, `change_count`), a
  second plan of an applied state has `change_count` 0, and `bom.apply` of
  such a plan returns `status: "unchanged"` without opening, saving or
  compiling anything. Only sheets with a change are saved.
  `bom.plan` / `bom.apply` also take `bulk` rules (the Parameter Manager
  equivalent): each rule matches components by library reference, designator
  or sheet (glob patterns, `|` for alternatives) and sets, removes or renames
  one parameter on every match across all project sheets, in one plan with one
  hash. Rows list the changed parameters only (`full` lists every row); a
  parameter present with empty text reads `""`, an absent one `null`. CLI twin:
  `etch call bom.plan` / `etch call bom.apply`.
  `bom.apply` is `available` for source parameter updates. Its
  `variant_updates` route is the legacy seed-only variant writer: outside a
  `canaries` folder it is refused before any sheet is written
  (`BOM_VARIANT_UPDATES_CANARY_ONLY`); managed variant edits use
  `design.variant.plan/apply`.
- `bom.activebom.inspect` / `bom.activebom.plan` / `bom.activebom.apply`:
  BomDoc (ActiveBOM) document data through the typed SDK BOM manager
  (`IBomManagerFactory.GetManagerForDocument`, `IActiveBomManager`). Inspect
  reads every BOM line (designators, quantity, line number, comment,
  description, custom column values, part choices, all name/value
  parameters), the custom columns, the report column order and the ActiveBOM
  options, under the read-only guard (a fresh open stays unmodified); with
  `export_csv_path` it also writes the document's own native CSV export
  (`IBomManager.ExportSchema`, exporter `CSV`), with the custom columns added
  to that export only. The desired state is
  `{"custom_columns": [...], "lines": [{"designators": [...], "line_number": "...", "values": {"<custom column>": "..." | null}}]}`:
  `custom_columns` is the exact ordered list, a line is named by its full
  designator set (order and case do not matter), and `values` may only name
  custom columns (`null` clears a cell). The plan is bound to the BomDoc
  bytes (`expected_bom_sha256`) and the canonical desired state; apply
  re-plans, refuses a changed plan (`ACTIVEBOM_PLAN_STALE`), returns
  `unchanged` for an empty plan, and otherwise backs up the BomDoc, writes the
  custom columns (`IActiveBomManagerOptions.SetCustomColumns`), line numbers
  and cell values (`IActiveBomCatalogItem`), saves, closes, reopens and reads
  back; any difference rolls the BomDoc back (`ACTIVEBOM_APPLY_ROLLED_BACK`).
  Supplier data is never requested (`IBomManager.Update(false, false)`).
  Limits on Altium 26.12: part choices are read-only here (the only public
  part-choice writer is the managed workspace route); offline manufacturer and
  part number values go on the source components as `Manufacturer 1` /
  `Manufacturer Part Number 1` through `bom.plan`/`bom.apply` and show in the
  BOM's manufacturer columns. The ActiveBOM column visibility has no public
  setter, and the report column order set through `IBomManagerOptions` is not
  saved with the BomDoc, so the plan does not manage visibility.
- `project.reconcile_bom_placements` compares canonical BOM v2 against a fresh
  native Altium pick-and-place export and fails on missing fitted parts,
  unexpected or duplicated designators, DNP placements and footprint drift.
- `project.validate_outjob_corpus` and `project.audit_manufacturing` gate the
  complete generator/container matrix and aggregate native DRC, 3D, fiducial,
  polarity, paste, testpoint, BOM/CPL and fabrication evidence.
- `library.component_report` (probe-only): library component report info (.SchLib/.PcbLib/.LibPkg candidate copy;
  .IntLib refused with LIB_REPORT_INTLIB_NEEDS_SOURCE before any Altium call, it prompts Extract/Install) via the
  typed SDK SCH.IGetLibraryReportInfo under a refuse-any-window ActionDialogPolicy; probe reads title, component count
  and list, source hash unchanged. `run` returns 501 LIB_REPORT_GENERATE_UNAVAILABLE right after the if_hash check,
  before any Altium call, with the 10 tested target <- argument pairs: no reachable object implements the dispatch
  interface SCH.IGenerateReport (each pair answered "Interface not supported", live par6 L05 CODE4).
- `library.inspect`: bounded SchLib/PcbLib summaries and primitive-level typed
  dimensions for one named resource. Detailed extraction without a component
  selector is rejected to prevent unbounded COM traversal and response growth.
  PcbLib replies add a `<base>_nm` integer next to every `<base>_internal` Altium
  coordinate (nested contour arrays too) and `internal_unit: "altium_coord"`
  (H170, U7A); the `*_internal` fields are unchanged. SchLib replies are unchanged.
- `library.model.normalize`: let Altium import a STEP into a detached component
  body and write it back out (`SaveModelToFile`) until its STEP identity stops
  changing (at most 3 rounds, else `MODEL_NORMALIZE_NOT_STABLE`). Returns
  Altium's file as `<identity>.step` in `output_directory` with
  `semantic_sha256`, `changed` and `rounds`; a note per source hash makes a
  repeat call a cache hit. No document is opened or changed.
- `library.initialize`: atomically create an empty PcbLib from an allowlisted
  native template, or an empty SchLib (from a SchLib template, or without one
  through Altium's `OpenNewDocument`), clear it through the typed API and prove
  save/close/reopen typed readback. Altium 26 never keeps a SchLib without
  symbols: it reopens a cleared one with a default `Component_1` (one part, no
  pins or graphics, only its designator and Comment). The readback accepts
  exactly that state and names it in `placeholder_component`; the first
  library-state apply that creates a symbol deletes it (plan reason "Altium's
  default symbol in a new SchLib", no `allow_delete` needed for that row only).
- `library.plan` / `library.apply`: hash-bound PcbLib/SchLib create, update and
  explicitly confirmed delete, with backup, native safe save, close/reopen
  read-back and verified rollback. PcbLib applies through a staged file and
  atomic publication. SchLib applies through a backup-first, hash-bound
  in-place transaction because the schematic server aliases staged copies by
  document identity; every failure restores and byte-verifies the backup.
  The PcbLib state path is view-independent: it loads through the PCB server,
  writes with native `SaveToPCBLibraryFile`, reloads through the PCB server and
  never shows or focuses an editor document. Transaction errors include the
  exact native mutation phase. This prevents hidden, disabled, or absent Altium
  editor windows from becoming a mid-transaction dependency.
  Footprint IR uses exact integer-nanometre to AD-coordinate conversion,
  zero-based `TV6_Layer` identifiers, microdegree rotations and explicit
  host-to-native asset path mapping. Pad mask values are written through the
  serializer-owned `V7_PadCache` before registration, then modes and the paste
  enable state are verified after registration and save/reopen. Nonzero manual
  paste/solder expansion is seed-free. AD does not expose a working factory-pad
  setter for the production `UsePaste=false`, manual-zero/rule-zero state. The
  worker therefore embeds one Altium-authored, SHA-256-pinned native seed and
  replicates it through `IPCB_Primitive`; empty libraries have no external seed
  dependency. The tiny seed library remains loaded for the Altium session
  because replicated pad templates retain lazy native references until
  registration. Other unsampled no-mask combinations still require an exact
  native seed and fail closed with `PCBLIB_PAD_STATE_SEED_REQUIRED`; no mask
  property is approximated or dropped. A save/reopen-verified PcbLib may be
  handed directly to the next refresh only while its exact native SHA-256
  matches; otherwise the normal cold release/load path is mandatory. Component
  body transforms use canonical `model_rotation[0..2]`; nonzero
  `model_planar_rotation` is rejected because Altium folds it into model Z and
  cannot round-trip the decomposition independently. This general desired-state writer is not an IPC footprint generator
  and must not substitute for an unsupported wizard family. SchLib apply supports multipart symbols,
  uppercase pins, electrical/length/orientation state, body rectangles, lines,
  arcs, polygons/polylines, text and hidden parameters. Canonical Symbol IR is
  converted by `managed_symbol.py`, including exact BGR color conversion and
  hidden `PIN_<designator>_ORIGINAL_NAME` parameters. Altium regenerates pin
  UniqueIDs when attaching pins to a component, so pin reconciliation uses a
  semantic multiset keyed by persisted electrical and graphical state. Native
  save invariants for the Altium-owned Designator and Comment objects are
  canonicalized explicitly. Identity-only implementation maps are derived from
  the current symbol pins; explicit non-identity maps remain authored state.
- `library.refresh` / `library.state.plan` / `library.state.apply` /
  `library.converge`: whole-library provider cycle using stable
  content-occurrence primitive IDs. Desired bundles may retain explicit
  `moved` address declarations permanently: the native planner performs the
  rename exactly once and produces an empty plan after convergence. Ambiguous
  moves, collisions, missing sources and kind mismatches are blockers. Apply
  reconstructs the renamed native component inside the same backup-first
  transaction and proves save/reopen/re-export equality before state advances.
  Resource lifecycle supports default-on `prevent_destroy` and JSON-Pointer
  `ignore_changes`. Plan/apply/converge accept an `approvals` array whose rows
  bind `address`, `risk`, `before_hash` and `after_hash`. Pin numbers, pad
  designators, pin/pad maps, drills, plating and layer roles are blocked until
  the exact emitted approval is resubmitted; stale hashes never authorize a
  changed operation. Ignored properties are copied from observed state into
  the mutation request, not merely hidden from the diff.
  The untouched-resource proof is semantic, not byte-level: Altium rewrites
  every 3D body's model ID and checksum on each whole-library save, so the
  guard compares canonical resource hashes and refuses with
  `LIBRARY_COLLATERAL_CHANGE` when an untouched footprint or symbol reads back
  differently.
  Rotation angles (`rotation_deg`, `hole_rotation_deg`, 3D model rotations)
  compare modulo 360 in plan, drift and collateral checks: Altium reads a
  primitive stored at 360 degrees back as 0, and -90 equals 270. Pull still
  writes what Altium reports, so bundle content hashes do not change; arc
  start/end angles are compared as they are. For a pad layer whose shape is
  `customshape`, the x/y size fields (`x_size_internal`, `y_size_internal`,
  `mid_*`, `bottom_*`) are left out of those checks: Altium resets them on a
  later library save, and the `custom_shapes` outline is what is compared.
  In symbol `implementations` rows, `integrated_model` and `database_model`
  are left out of those checks too: Altium resets these provenance flags on
  save of a SchLib (written true, read back false); model name, type, pin
  map, datafile links and the other flags still compare.
  These two flags are not persisted, not compared: plan `property_changes`
  does not list them for an `implementations` row either (a row added or
  removed whole is still listed whole).
- Custom pad shapes: pull writes `custom_shapes` on a pad that has a custom
  shape (absent on ordinary pads), one row per pad layer: `layer`
  (`top`, `mid`, `bottom`), `shape_kind` (0 = free polygon),
  `main_contour_internal` and optional `holes_internal` (integer point rings,
  pad-local frame, not rotated). Converge accepts pad `shape` `customshape` with
  `custom_shapes` and writes free polygons after the pad exists; the readback
  after save compares every point. Errors: `PAD_CUSTOM_SHAPES_INVALID` (not an
  array), `PAD_CUSTOM_SHAPE_LAYER_INVALID`, `PAD_CUSTOM_SHAPE_KIND_UNSUPPORTED`
  (parametric kinds are read but not written), `PAD_CUSTOM_SHAPE_UNAVAILABLE`
  (the Altium build has no custom pad shape API), `PAD_CUSTOM_SHAPE_NOT_APPLIED`
  (the pad did not keep the shape); a point mismatch after save rolls the apply
  back like any other readback mismatch.
- Pad stacks: pull writes `pad_mode` (0 simple, 1 top-mid-bottom, 2 full stack) and, for a full stack,
  `stack_layers` rows (`MidLayer2`..`MidLayer30`: size and shape) only where an inner layer differs from the mid
  summary; `MidLayer1` is the mid summary itself (`PAD_STACK_MID_LAYER1_IS_SUMMARY` refuses a different row).
  Offsets follow what Altium saves: ONE offset from the hole per pad in every pad mode (`offset_x_internal`,
  `offset_y_internal`). A differing `mid_offset_*`/`bottom_offset_*` or a `stack_layers` row offset would reopen
  as the last value written, so converge refuses it with `PAD_OFFSET_ONE_PER_PAD` and rolls back. Like every
  length, offsets and `solder_mask_bottom_expansion` also take the short form with units (`offset_x: "0.5mm"`).
- Pad masks: pull writes `solder_mask_bottom_expansion_internal` only when a pad keeps separate top and bottom
  solder mask expansions, and `paste_mask_percent` only when paste is sized by percent (pads only). Converge
  treats an absent field as off, so a seeded copy never keeps a seed's value, and reads both back at once
  (`PCBLIB_PROPERTY_WRITE_MISMATCH` rolls back). With a percent, Altium derives `paste_mask_expansion_internal`;
  plan, drift and content hashes ignore that derived expansion.
- Fill and region masks: solder and paste mask modes and manual expansions converge on fills and regions like on
  pads. `paste_mask_percent` is pad-only: on any other primitive Altium does not keep it, so plan refuses it with
  `LIBRARY_PASTE_PERCENT_PAD_ONLY` (422).
- Unnamed regions: a region's `name` is required but may be `""` (Altium regions are normally unnamed); pull writes
  `""` for an unnamed region (Altium returns no name), and unnamed regions are matched by `unique_id` with the
  content fallback.
- Numbers in desired bundles: an integral number (`60.0`) hashes like the integer (`60`) on the host and in
  Python, so such a bundle is not `LIBRARY_BUNDLE_HASH_STALE`.
- For repeated multi-library work, submit ordered `library.converge` operations
  through one `bulk.execute` job (the Python convenience method is
  `converge_library_states`). Planning, mutation, save/reopen, re-export and the
  empty-second-plan proof all stay inside the plugin; the host only transports
  the ordered parameter objects. Altium access remains one strictly serial
  main-thread queue. Each library retains its own backup-first transaction and
  durable receipt, so a stopped batch resumes safely: an exact desired/native/
  state receipt match replays without entering the Altium object model or
  advancing the state serial. Use the multi-library release graph when final
  publication must be atomic across libraries; bulk convergence itself is
  deliberately per-library transactional.
- Provider state has a stable lineage UUID and monotonic serial. Import creates
  serial 0; every retained apply or explicit state move advances the serial and
  records the prior canonical state hash. Apply receipts bind the desired,
  reviewed plan, observed before/after, native file before/after, resulting
  state hash, lineage and serial. Repeating an apply with the same receipt,
  desired/plan hashes and native file hash is an idempotent replay that does not
  enter the Altium object model. Every state-critical library action holds a
  process-independent exclusive file handle in a ProgramData lock namespace
  keyed by normalized library path; read-only library directories are never
  modified. `library.state.lock.inspect` distinguishes durable owner metadata
  from a currently active lock. Release operations acquire all target locks in
  deterministic path order.
- `python -m etch_for_altium.ir_cli commit-library-state` is the optional local Git backend for the
  provider state directory. It stages only explicitly named artifacts in a
  private index and publishes the new state commit with an atomic expected-HEAD
  `update-ref`. A stale writer fails rather than merging or overwriting state.
  It is separate from Altium project VCS actions and never contacts a remote.
- `library.release.prepare` / `library.release.publish`: native file transaction
  used by the host-side `org.etch.library-release` graph. The graph
  resolves SchLib footprint models to PcbLib resources, validates explicit
  pin↔pad maps and orders dependencies. Every library converges on a staging copy
  before targets are touched; final publication is hash-bound, backup-first,
  all-or-rollback and idempotently replayable from its durable phase journal.
  `library.package.compile` binds every IntLib receipt to the exact SHA-256 of
  its native SchLib/PcbLib project documents so a clean compile of another pair
  cannot satisfy a release gate.
- `library.state.review`: recompute a saved plan against the current native file
  and reject it as stale before opening the renderer. A valid plan renders only
  `summary.render_targets.before` resources that actually exist in the current
  library, using `render.library`; create-only targets are listed as
  unavailable rather than substituted. The review artifact binds plan,
  desired, observed and native-file hashes, native PNG/vector results, exact
  property deltas and risk counts. It proves the native file SHA-256 is
  unchanged. `python -m etch_for_altium.ir_cli review-library-plan` produces an offline, filterable
  HTML review from the immutable plan and optional native review artifact.
- `library.import`: perform a fresh native whole-library census, extract every
  embedded asset, and publish desired/state/adoption documents with default and
  per-resource ownership. It compares the native library SHA-256 before and
  after the operation and reports zero native mutations. Any loss blocker
  prevents desired/state publication; only the blocked adoption report is
  retained. `imported` and `observe` resources are plan-visible but never
  created, updated, moved or deleted until explicitly promoted to `managed`.
- `library.transfer.plan` / `library.transfer.apply`: selective native
  copy/paste between two same-kind libraries. A request names 1–256 complete
  symbols or footprints, may rename each target, and chooses `fail` or
  `replace` collision handling. Both source and destination are bound to exact
  SHA-256 values. Apply clones the complete Altium-owned component—not a
  reconstructed subset—then safe-saves, closes and reopens the destination.
  SchLib verification covers primitive count (with per-kind `by_kind` rows
  `[kind, source, copy]` on a mismatch), graphical hash, multipart/display
  metadata and description. If the native component copy drops ordinary
  symbol children (pins, lines, polygons), apply copies the missing children
  natively before saving and reports `rehydrated_children: true`. PcbLib verification fingerprints every exported
  primitive property, including pad rotation and embedded STEP metadata; only
  selection and Altium's recomputed connection-cache fields are excluded.
  Unselected destination components are preserved, the source file is never
  saved, and any failed postcondition restores a byte-verified backup.

  ```json
  {
    "action": "library.transfer.apply",
    "params": {
      "source_path": "C:\\Libraries\\Source.SchLib",
      "destination_path": "C:\\Libraries\\Project.SchLib",
      "expected_source_sha256": "<64 lowercase hex characters>",
      "expected_destination_sha256": "<64 lowercase hex characters>",
      "collision_policy": "fail",
      "components": [
        {"source_name": "ADC_REFERENCE", "target_name": "ADC_REFERENCE"},
        {"source_name": "FILTER_2P", "target_name": "FILTER_AUDIO_2P", "on_conflict": "replace"}
      ]
    }
  }
  ```
- `library.cmplib.create.apply`: `canary-required`; refuses every request before any
  native save with `LIBRARY_CMPLIB_SAVE_UNAVAILABLE` (422): no CmpLib save route
  works without the Workspace connection (detached `SaveToFile` returns false, the
  manager-made document save faults, and a client-registered CmpLib document opens
  the Workspace "Connection" window, which etch never triggers). The request is
  still validated first: `out_dir` (allowed path), `name` (plain file name ending
  in `.CmpLib`), optional `if_absent` (only `true`), optional `components`
  [{`id`, `parameters`}] (at most 100, 200 parameters each); Workspace/vault
  targets are `LIBRARY_CMPLIB_VAULT_REFUSED`. The refusal's details are the plan:
  `reason` (`workspace_connection_required`) and `plan` {`out_dir`,
  `out_dir_exists`, `name`, `target`, `target_exists`, `components` [{`id`,
  `parameters` (count)}]}; nothing is written. Use it to create the library by
  hand in Altium; `library.cmplib.inspect` reads the result.
- `library.model_transform.inspect`: inspect
  every embedded PcbLib body through typed `IPCB_Model` state, export the exact
  STEP payload, and expose its complete stored transform. The legacy Python
  planner is retired for this path; the permanent
  `model_placement_checker.py` referee independently reads STEP text and the
  proposed transform, checks seat, pad registration and centering without OCC
  or native scores, and returns review whenever topology cannot prove a
  pose. Ambiguous rotations are preserved. Use `plan-model-alignment` only for
  the legacy read-only diagnostic report, or
  `scripts/build_model_alignment_report.py` for an already downloaded native
  inspection artifact. When Altium supplies no primitive unique ID, inspection
  uses `model:<filename-slug>:<same-file-occurrence>` as the stable managed
  identity and reports the legacy volatile body name separately.
- `library.model_transform.preview` and `library.model_transform.apply`: the
  LLM-in-the-loop placement flow behind `etch model inspect|preview|apply`
  `preview` takes `path`, `expected_sha256`, `component`, optional
  `body_unique_id`, 1..24 `transforms` (`{id, transform}`), a fresh
  `output_directory` and optional `views` (`top`, `front`, `right`, `2d`) and
  size. It writes each candidate onto a disposable copy of the PcbLib, renders
  it with Altium's own native views, adds advisory body-vs-pad/courtyard
  measurements, verifies the source bytes are unchanged, and stamps a preview
  receipt. Optional `seat` (`none` default, `center`, `center-bottom`) first
  moves each candidate's body bounding-box centre onto the pad-field centre
  and, for `center-bottom`, its lowest point onto the board (top height minus
  the thickness along the vertical axis, from the model extents measured
  natively with two reference poses); convention-free, but only a starting
  point for edge-overhanging and through-hole parts. Each capture carries its
  camera (`look_at`, `zoom`, rotation) and the receipt the library board origin
  and pads, so `etch model` draws registered mm grids (plan views: x/y, pad-field
  and body centres, pad 1; side views: height with the board line) and zoomed
  pad-field end crops; registration checked to within 1 px on all 104 connector
  pads. `--coarse` previews the 24 axis-aligned orientations seated
  `center-bottom` as contact sheets. The caller (an LLM or operator) judges
  the renders; nothing is auto-accepted. `apply` takes `path`, `expected_sha256`,
  `preview_receipt_path` and `preview_id` and accepts only a stamped receipt
  rendered on the exact current source bytes (otherwise `PREVIEW_SOURCE_STALE`:
  preview again). It then performs the backup-first typed `IPCB_Model` write,
  synchronizes body cache and standoff, safe-saves, reopens and requires exact
  readback, restoring the byte-verified backup on any failure.
- `library.model_transform.export_probe`: canary-only native diagnostic for the
  M9 transform identity gate. `direct` calls `IPCB_Model.ExportToStep`; `add-to`
  adds the model to a fresh OCC document through an identity transform and
  exports that document. The action preserves the source PcbLib hash and emits
  `pose_authority=false` / `placement_semantics_claimed=false`. On the M9
  candidate, both routes plus `IPCB_ComponentBody.SaveModelToFile` exported the
  model's local B-Rep without its stored component-body placement. Therefore
  these exports are payload/geometry probes only and must never be treated as
  transform or seating authority without independent measurement.
- `library.model_transform.board_export_probe`: `canary-required`
  model-transform calibration instrument. It accepts only hash-bound paths under an
  `etch-operations-ma1` or `etch-operations-ma2` candidate root, replicates the
  exact source-library primitives without relying on ambient library
  registration, stages the embedded model in an empty scratch PcbDoc, and then
  calls the registered `ExportSTEP` and optional `IPC2581` outputers through
  `IWSM_OutputJobDocumentHelper.CreateOutputer` and
  `IWSM_Outputer.DM_Generate_OutputFilesTo`. The source PcbLib and scratch
  OutJob must remain byte-identical, and the scratch PcbDoc is restored and
  reopened. The action reports `pose_authority=false`; only the independent
  STEP placement/centroid verifier can turn its artifact into calibration
  evidence. The board-STEP verifier requires an exact 18-case matrix, source-B-Rep
  inclusion, 24 lead centroids and seat extents per case, and rejects
  non-discriminating composition claims. It records that board STEP omits
  planar component rotation while IPC-2581 carries component placement. The
  action is not a substitute for the ordinary OutJob release surface.
- `library.template.validate` / `library.template.plan` /
  `library.template.apply`: resolve local, versioned component templates into
  canonical Component IR. Template inheritance is relative and pinned to the
  exact raw SHA-256 of every parent. Deep-merged defaults, required and locked
  dotted fields, name policies, and typed/enum/range/regex parameter rules are
  fail-closed. Plan returns `create`, `update`, or `no-op`; apply requires that
  exact plan hash, guards any existing destination hash, publishes atomically,
  reopens and validates the component, and restores a verified backup on any
  failure. Templates own component metadata only: native symbol and footprint
  geometry continues through `library.plan` / `library.apply`, preventing a
  metadata policy from silently rebuilding reviewed lands or graphics.
- `library.schema.plan` / `library.schema.apply`: provider-owned, ordered,
  lossless migration chains for symbol, component and release IR plus library
  bundles and provider state. `plan` is an explicit dry run: it resolves the
  complete registered chain, validates the target schema, emits a registry
  fingerprint and proves the projected source and target payload have identical
  canonical hashes and leaf counts. It can save a hash-guarded plan without
  touching the source. `apply` requires that exact plan and source hash, never
  overwrites its source, atomically publishes the destination and a BOM-free
  durable receipt, and rolls both back if either write/readback fails. Replacing
  a saved plan, receipt, or destination requires its current SHA-256. Current
  documents plan as an idempotent no-op. Missing/ambiguous chains, stale hashes,
  unknown target fields, ambiguous old/new aliases, or any dropped payload are
  hard errors. Registered edges are component/symbol/release 0.0.1 → 0.1.0 and
  library-bundle/library-state 0.9.0 → 1.0.0; future edges extend the registry,
  not caller-side rewrite logic.
- `multiboard.assembly.initialize`, `multiboard.assembly.mating_candidates`,
  `multiboard.assembly.plan` and `multiboard.assembly.apply` use typed
  `IMBA2_SDK_Document` APIs, stable ray-resolved face identities and the native
  serializer. A mate item's `ray_origin` is `{x, y, z}` unit strings (`"12.5mm"`, as the candidates
  reply gives it; a bare number is `BARE_LENGTH`), `ray_radius` a unit string; `ray_direction`
  stays a unitless vector. A lightweight two-board canary verifies initialization and mate
  create/update/remove using forced close/reopen readback. Apply remains
  hash-bound, preserves unowned items and restores its byte-exact backup on any
  native mismatch. The readback compares every mate by content (type,
  orientation, settings, both faces/components/parts; not the native mate ID,
  which Altium renumbers on reopen) with the intended result captured before
  the save, so a mate lost by `UpdateAllParts` after a part transform fails the
  apply (`MBA_MATE_READBACK_MISMATCH`) instead of being saved, and a valid
  partial removal is no longer rejected because the survivor was renumbered.
- `multiboard.assembly.waivers.apply` and
  `multiboard.assembly.validate`: collision waivers are versioned project-local
  sidecars bound to the exact MbaDoc hash and stable collision ID, with
  reviewer, reason, optional expiry and threshold. Validation reports every
  disposition and passes only when there are zero unwaived or expired
  collisions.
- `pcb.board_shape.apply`: set the board outline, bound to `expected_native_hash`,
  with backup, safe save, close/reopen read-back and rollback. Send either
  `vertices_nm` (a closed polygon of straight edges) or `segments_nm`, an ordered
  list of outline segments in the native poly-segment form:
  `{"kind": "line", "vertex_nm": [x, y]}` or `{"kind": "arc", "vertex_nm": [x, y],
  "center_nm": [x, y], "radius_nm": r, "start_angle_udeg": a1, "end_angle_udeg": a2}`.
  Each segment starts at its vertex and ends at the next segment's vertex; both
  ends of an arc must lie on its circle (1 um). Read-back must match exactly
  (coordinates exact, arc angles within 2 micro-degrees), otherwise the file is
  restored. An outline equal to the current one (any start segment) returns
  `status: "unchanged"` and writes nothing, with `warnings` (for example
  `BOARD_OUTLINE_SELF_TOUCHING` naming a vertex the outline visits twice). Shape
  checks (simple polygon, size) guard writes only, so a round trip of a real
  outline with a spike or a 1-unit arc end gap stays a no-op; a write of such an
  outline is still refused. The reply carries `segments_nm` in the same form.
  `pcb.inspect` returns `board_outline_segments_nm` (Altium's own segment order,
  as read, outside `native_state_hash`) and `board_outline_warnings`;
  `etch_for_altium.board_outline.outline_segments(inspection)` uses it, and
  falls back to `segments_from_readback` (chains the separate track/arc lists,
  raises `OutlineChainError` when they do not chain). So an outline can be
  pulled, edited (for example one corner chamfered) and applied with its
  fillets kept.
- `pcb.initialize`: create a clean PcbDoc from a native Altium template, remove
  inherited placed/routed geometry, and install a hash-bound board outline
  (`vertices_nm` is required; a missing outline is refused before any file is
  created).
  Initialization is transactional and requires native close/reopen physical
  plausibility. Copying a populated PcbDoc and only replacing its outline is
  rejected when inherited content falls outside the requested board. Pass
  `allow_content_outside_board: true` only for reviewed fixtures (for example an
  enclosure-clearance board) to waive exactly the `BOARD_CONTENT_OUTSIDE_OUTLINE`
  warning; every other plausibility warning still fails.
- `design.pcb.census`: read-only IR-v2 coverage discovery for arbitrary
  PcbDocs. One serial board-iterator pass records native object families,
  bounded typed samples, inherited parameterless SDK getters, identity and
  layer evidence, and route ownership. The native file hash and document
  modified flag must remain unchanged. Tracks/arcs/vias and component XY are
  explicitly observed-only. Native violation markers are derived check state;
  mechanical/documentation layer roles require an explicit layer profile.
  Unknown families remain loss blockers. The action uses native document show
  only to keep the inspected candidate visible; no result depends on focus or
  pixels.
- `design.pcb.pull`: promoted read-only state projection for a saved PcbDoc.
  `output_directory` is replaced on publish, so `design.pcb.pull`, `design.mba.pull`
  and `design.variant.pull` check it first (shared `MirrorBundleTarget`) and refuse
  with 409 `BUNDLE_OUTPUT_UNSAFE` (details `reason` = `output-holds-source`,
  `output-not-a-bundle` or `output-other-bundle-kind`, plus `fix`) a folder that is
  or contains the source document's folder, or a non-empty folder without a
  manifest.json of the same `document_kind`; nothing is moved or deleted.
  It performs one serial native walk, emits a verified IR-v2 Merkle bundle,
  and records stable component/net correlation, connection topology, route
  geometry, layer/outline/rule/class/polygon resources, and addressed loss.
  A matching native file hash reuses the cached observed bundle without
  opening Altium. Forced refresh reports dirty/reused resource addresses and
  byte-verifies that the PcbDoc did not change. Route geometry and component
  XY remain observe-only; incomplete endpoints and identity ambiguity block
  management. The operator form is `etch pull Board.PcbDoc --bundle DIR`.
  Optional `select` (`["pcb.copper"]` or `pcb.copper.net["<net>"]` addresses)
  adds `copper_routes` (the selected nets' observed route rows, read back from
  the verified bundle, also on a cache hit) and `copper_missing`; see "Copper
  desired state (preview)".
- `pcb.components.inspect`: read-only exact component-placement inspection.
- `pcb.jumpers.inspect` (`path` of a PcbDoc, optional `artifact_path`): read-only net-jumper census.
  `jumper_components` (component kind `jumper`: designator, pad counts); `jumpers`, one
  row per (designator, `jumper_id`) over every placed pad with a non-zero JumperID: `pads`, the distinct `nets`
  it joins, `unconnected_pads`, `bridges_nets`; `nets` with `jumpers_visible` and
  `subnet_group_primitive_count` (null when Altium has no subnet group for the net). Subnet jumpers are a
  documented limit: their flag exists only on the track save/load parameters, not on placed tracks.
- `pcb.jumpers.apply` (write-design): sets pad JumperIDs on one placed component, optionally its kind.
  Params: `path` (PcbDoc), `designator`, `assignments` (`[{pad, jumper_id}]`, `jumper_id` 0..32767, 0 clears,
  each pad once), optional `set_kind` (`"jumper"` only; then `assignments` must name every pad of the
  component exactly once), `if_hash` (sha256 of the file), `out_dir`, test-only `fault_after` (`"save"`).
  Native path: hash guard, backup, `PreProcess`, component kind setter and `IPCB_Pad.SetState_JumperID`
  inside `BeginModify`/`EndModify`, `PostProcess`, save, close, reopen, readback through the inspect core.
  Any failure after the backup restores the file byte-exact (`restored_sha256`, `byte_exact`). Codes:
  `PCB_JUMPERS_APPLY_STALE` (`if_hash` differs), `PCB_JUMPERS_COMPONENT_NOT_FOUND`,
  `PCB_JUMPERS_PAD_NOT_FOUND`, `PCB_JUMPERS_ASSIGNMENTS_INVALID`, `PCB_JUMPERS_SET_KIND_INVALID`,
  `PCB_JUMPERS_SET_KIND_PADS_MISMATCH`, `PCB_JUMPERS_FAULT_INVALID`, `PCB_JUMPER_COMPONENT_KIND`,
  `PCB_JUMPERS_READBACK_MISMATCH`, `PCB_JUMPERS_APPLY_ROLLED_BACK`.
- `pcb.groups.derive`: read-only component pre-grouping. Params: `path`, optional `connectors` (designator
  prefixes; default J, P, CN, USB, CON; `X` counts as a connector unless its comment names a frequency),
  `power_nets` / `ground_nets` (extra names; rails are also recognised by name and by three or more capacitors to
  ground), `courtyard_layers`, `courtyard_margin_mm`, `artifact_path`. Returns `groups` (`name`, `anchor`,
  `anchor_kind`, `block` = the anchor's first non-built-in component class, `members` with `role`, `serves`
  `{designator, pin}` and `reason`), `unassigned` (with reasons), `nets` (ground/power) and a compact `table`.
  Rule order: regulator, crystal, connector protection/filter (connector-local nets only; parts on a net that runs
  straight to an IC pin go to the IC), LED + resistor, decoupling (bulk >= 1 uF at the smallest IC on the rail),
  pull/series/filter at an IC pin. Cross-block parts with ICs of several other blocks stay unassigned.
- `pcb.groups.plan`: read-only, hash-bound. Params: `path`, `groups` (derive's groups, edited freely),
  `rectangle_nm` `[x1, y1, x2, y2]` (drop area; groups fill it in rows from the top-left corner; off-board is
  allowed), `gap_mm` (0.2), `group_gap_mm` (2), `grid_mm` (0.05), `allow_locked` (false), `component_class`,
  `room` (false; a room implies a class). Each satellite goes beside the pin it serves on the nearest edge of its
  target's courtyard, a two-pin part turned so its pad on the shared net faces the pin, then slides along the edge
  and outward until its courtyard clears the group; members without a target go in a row under the group. Returns
  `moves` (`from`/`to` pose per component), `groups` (`box_nm`), `overflow` (groups that did not fit the
  rectangle), `native_sha256` and `plan_hash`. Errors: `GROUPS_COMPONENT_LOCKED`, `GROUPS_COMPONENT_IN_TWO_GROUPS`,
  `GROUPS_COMPONENT_NOT_FOUND`, `GROUPS_SERVES_CYCLE`.
- `pcb.groups.apply`: `path`, `plan` (the plan object, unedited), `expected_sha256` (the plan's native hash
  without `sha256:`), `drc` (default true). Checks the plan hash and every component's `from` pose, writes the
  poses (and the optional classes/rooms) in one transaction, safe-saves, reopens, reads every pose back exactly and
  reports native DRC (with the component-clearance pass) before and after, counted by rule and object kinds. Any
  failure restores the original file (`PCB_GROUPS_APPLY_ROLLED_BACK`). No unions, no locks.
- `pcb.groups.move`: `path`, `expected_sha256`, `designators`, `delta_nm` `[dx, dy]`, `allow_locked`, `drc`: a rigid move of the
  named components (the user's "select the group and move it"), with readback, DRC delta and rollback.
- `pcb.components.rotation.plan` (Optimize Selected Rotations; code done, live proof pending): `path`, exactly one of
  `designators` or `selection: true` (the parts selected in the PCB editor), `steps` (90 default, or 45), `objective`
  (`ratsnest_length`, the only one). Read-only. Each part tries current + k * steps (counter-clockwise about its
  origin, location and side unchanged) and keeps the rotation with the smallest ratsnest length: the sum over its
  netted pins of the distance to the nearest same-net pin on another part. Ties keep the current rotation; parts are
  revisited until a pass changes nothing (`passes`, `converged`), so a re-plan after apply has no moves. Returns
  `parts` (rotation and length before/after), `moves` (`from`/`to` pose), totals, `native_sha256` and `plan_hash`.
  Errors: `ROT_COMPONENT_LOCKED` (409), `ROT_COMPONENT_NOT_FOUND` (404), `ROT_DESIGNATOR_DUPLICATE`,
  `ROT_DESIGNATORS_REQUIRED`, `ROT_STEP_INVALID`, `ROT_OBJECTIVE_UNSUPPORTED`, `ROT_TARGET_REQUIRED`.
- `pcb.components.rotation.apply` (code done, live proof pending): `path`, `plan` (unedited), `expected_sha256` (the
  plan's native hash without `sha256:`), `drc` (default true), `fault_after` (`save`; or env
  `ETCH_FAULT_ROT_AFTER_SAVE=1`). Checks plan and file hashes, refuses locked parts, sets every planned rotation in
  one transaction, safe-saves, reopens, reads every pose back exactly and returns a before/after receipt with DRC
  before and after. Any failure restores the original file byte for byte (`PCB_COMPONENTS_ROTATION_ROLLED_BACK`).
- `pcb.room.plan`: read-only room edits computed from the board, written only through `design.pcb.apply`. `path`,
  `op` `wrap`, `slice` or `arrange`. `wrap`: `room` (an existing room refits to its component-class members) or `component_class`
  (a new room for an existing class; with `designators` a new class is planned from those parts), optional `name`,
  `layer` (`top`/`bottom`), `shape` `rectangle` (default) or `hull`, `margin_mm` (default 0.5). `slice`: `room`,
  `line_nm` (two points), `new_room`, `new_component_class`, `empty_class` (`remove` default, or `keep`): the members
  right of the line leave the old class (`update` with `add`/`remove` deltas) for the new class and room, the old room
  keeps the left part. An old class left empty is removed with its room (`remove`; a class still bound to a room
  cannot be deleted) or kept empty (`keep`); `emptied_component_class` reports it. A re-plan of an applied slice (new
  room bound to the new class, old room left of the line or removed) is `no-change` (`already_sliced`) or only the
  class edits still missing. The old room's cut edge counts as on the line within one 2.54 nm coordinate step (an
  off-lattice line is snapped on apply). `already_sliced`: `room-left-of-line` (plan, class repairs only),
  `old-class-empty` (`empty_class: "keep"` left the old class empty: no-change) or `room-removed` (the old room is gone
  while the new room is bound to the new class: no-change; the reply names `room`, `new_room`,
  `new_component_class` and a `note`, so a mistyped room name is visible). An unknown room with no applied slice is
  `ROOM_NOT_FOUND` (404) naming the room. Vertices are snapped to Altium's coordinate lattice; an existing room
  that already fits gives `status: "no-change"`. Output (`org.etch.pcb-room-plan`): `status`, `rooms` (`action`
  `create`/`update`, `boundary_nm`, `shape_kind`, `rectangle_nm`, layer, `confinement_style`, `lock_components`,
  `enabled`; slice `remove`), `component_classes` (`create`/`update`/`remove` with `members`), `members_not_on_board` (stale class members, skipped;
  `ROOM_COMPONENT_CLASS_NO_BOARD_MEMBERS` when none is on the board) and `next`. Apply: write the plan into a
  `design.pcb.pull` bundle with `etch_for_altium.room_edits.apply_room_plan`, then `design.pcb.plan`/`design.pcb.apply`.
  A new room gets priority 1 and every existing room moves down one place, which is how Altium numbers a newly added
  room rule; the applier checks all room priorities after the last room write (`ROOM_PRIORITY_UNACHIEVABLE` rolls back).
  A replan after the apply is `no-change` and a fresh `design.pcb.plan` is empty. Errors: `ROOM_PLAN_OP_INVALID`,
  `ROOM_WRAP_TARGET_REQUIRED`, `ROOM_NOT_FOUND`, `ROOM_AMBIGUOUS`, `ROOM_NAME_TAKEN`, `ROOM_NAME_BOUND_TO_OTHER_CLASS`,
  `ROOM_COMPONENT_CLASS_NOT_FOUND`, `ROOM_COMPONENT_CLASS_AMBIGUOUS`, `ROOM_COMPONENT_CLASS_MEMBERS_DIFFER`,
  `ROOM_EMPTY_CLASS_INVALID`, `ROOM_SLICE_SAME_CLASS`,
  `ROOM_SCOPE_NOT_COMPONENT_CLASS`, `ROOM_SLICE_ARC_UNSUPPORTED`, `ROOM_LAYER_INVALID`.
  `arrange` (Design > Rooms > Arrange Rooms; typed geometry, no `ArrangeComponents` process call; live proof
  pending): `rooms` (names; default every room bound to a component class), `region_nm` `[[x1,y1],[x2,y2]]` (else a
  grid right of the board outline), `spacing_mm` (default 1), `layout` `grid` (default) or `row`. Each room and its
  class members move as one rigid block (tracks/vias are not moved); rooms not selected are obstacles. Deltas are
  multiples of 2540 nm (Altium lattice), so a re-plan is `no-change`. Output adds `arranged` (per room `delta_nm`,
  `to_box_nm`, `members`), `moves` (`designator`, `from`/`to` `at_nm` + `rotation_udeg`), `target`, `board_box_nm`;
  `apply_room_plan` writes the moves (refusing a member moved since the plan). `design.pcb.apply` with
  `ETCH_FAULT_ARRANGE_AFTER_SAVE=1` fails an arrange after its save (byte-exact rollback proof). Errors:
  `ROOM_ARRANGE_TARGET_REQUIRED`, `ROOM_ARRANGE_REGION_INVALID`, `ROOM_ARRANGE_REGION_TOO_SMALL`, `ROOM_ARRANGE_OVERLAP`,
  `ROOM_ARRANGE_LAYOUT_INVALID`, `ROOM_ARRANGE_SPACING_INVALID`, `ROOM_ARRANGE_MEMBER_SHARED`,
  `ROOM_ARRANGE_MEMBER_LOCKED`, `ROOM_ARRANGE_DUPLICATE_ROOM`.
- `pcb.placement.plan`: read-only, deterministic placement proposal. Region: `room` (name; its component-class
  members are the default selection; the room layer picks the side) or `rectangle_nm` `[x1, y1, x2, y2]`; optional
  `designators`, `grid_mm` (default 0.5, relative to the board origin), `gap_mm` (default 0, courtyard to courtyard),
  `courtyard_layers` (default `["Mechanical 15"]`, the profile's `footprint.layers.courtyard`),
  `courtyard_margin_mm` (default 0.25: the fallback courtyard is the pads and 3D bodies grown by it),
  `rotations` (`any` = 0/90/180/270, bottom side current and +180; `keep`), `mode` (`planner` default, `native`),
  `connectors` (designators; default = designators with the profile's connector prefixes J, P, CN followed by a
  digit), `connector_placement` (`edge` default, `free`) and `connector_edge_offset_mm` (default 0: flush).
  Connector opening: the side where the connector's 3D body (else its courtyard) reaches at least 0.5 mm further past
  its pin field than on any other side (USB, RJ45, right-angle headers and jacks: the mouth ahead of the pads); none
  when no side wins (vertical headers). With `edge`, a connector with an opening is placed first, on a straight board
  outline edge that the region reaches (within 0.05 mm), turned so the opening faces out of the board, its body front
  `connector_edge_offset_mm` inside the edge line (negative = overhang) and on the grid along the edge; its courtyard
  beyond the edge does not count for the region and outline checks (draw the room to the board edge or past it).
  When the region reaches no board edge the plan is `infeasible` with `reasons` `{"J1": "connector_not_on_edge"}`
  (`connector_edge_blocked` when the edge is full); lock the connector, name other `connectors` or use `free`.
  Connectors without an opening, and all connectors with `free`, are pulled to the region edge like before.
  The planner then places greedily in connectivity order (largest, most connected parts first; a two-pin capacitor
  between a ground net and an IC supply net follows its IC and is pulled to that pin), then swaps pairs (never an edge
  connector) while the Manhattan ratsnest drops. Hard constraints: no courtyard overlap (gap), inside
  the region and the board outline, off board keepouts; locked, unselected and other-side parts stay put and are
  obstacles. An already legal placement that the plan does not beat by more than 1 % is kept, so a replan of an
  applied plan is `no-change`. Output (`org.etch.pcb-placement-plan`): `status` (`planned`, `no-change`,
  `infeasible` with `unplaced` and `reasons`), `connectors` (`opening` in the footprint frame, `placement` `edge`,
  `free`, `opening-unknown` or `not-moved`, and the `edge_normal`/`edge_line_nm` it sits on), `moves` (`designator`, `address`, `from`, `to` on Altium's coordinate lattice),
  `decoupling`, `locked_not_moved`, `courtyards` (layer or fallback per part), the board's component clearance rules
  and `score` (`ratsnest_before_mm`, `ratsnest_after_mm`, `overlaps_before/after`, `outside_region_after`, `swaps`).
  Apply: write the moves into a `design.pcb.pull` bundle (`etch_for_altium.placement_moves.apply_placement_moves`,
  which refuses stale `from` poses; positions within the planner's 1 nm `HALF_NATIVE_UNIT_NM`) and run `design.pcb.plan`/`design.pcb.apply`. `mode: "native"` copies the board
  to a scratch PcbDoc beside it, runs `IPCB_ConfinementConstraint.ArrangeComponents` there, closes and deletes the
  copy, and scores Altium's result the same way (`native_arranged`); the target is never written.
  It returns integer-nanometre XY, normalized microdegree rotation, side,
  primitive lock, source-correlation identity and containing-room addresses
  from typed native component classes. Optional designator selection is exact;
  missing targets fail closed. A native-file hash guard proves the inspector
  neither saves nor mutates the PcbDoc, and no result depends on view focus.
- `design.sync.check`: inspect-only native schematic-to-PCB synchronization.
  It compiles the project, invokes `ProjectHelper.DoCompare` in
  `eCompareOnly` mode, and projects typed `IDifference`/`IDifference2`
  descriptors with stable semantic IDs. Its `org.etch.design-sync-result`
  artifact hashes only the ordered semantic differences, exact project/PcbDoc/
  SchDoc source hashes, comparison policy, and provider fingerprint. Native
  object addresses, report paths, and other session-local diagnostics live in
  the explicitly unhashed `advisory` envelope. The action creates and performs
  no ECO, opens no modal, requires no focus, writes a durable artifact, and
  byte-proves every bound source document unchanged. Altium remains the
  comparator authority; etch does not infer connectivity differences.
  Optional `cache_directory` enables an exact-input, file-only result cache.
  Its key binds the complete project source state, PCB hash, comparison policy
  and provider fingerprint. A verified hit is returned before project
  resolution, compilation or any Altium object-model access; invalidation is
  input-hash-only. On a miss the worker registers every project-discovered
  SchDoc with the stable document-lifecycle host before native comparison.
- `ProviderDataCli sync-cache-store ...` and `ProviderDataCli sync-cache-replay ...`: standalone
  shared-.NET cache population and replay. Replay re-hashes the project, PCB,
  every SchDoc and the native report before returning the portable sync
  artifact; an input mismatch is a typed miss, never stale data.
- `ProviderDataCli verify-sync-result --input ARTIFACT` and `ProviderDataCli replay-sync-result
  --input ARTIFACT [--output RESULT]`: standalone .NET verification and replay
  using the same canonical core as the plugin, without Altium. The independent
  Python cross-check is `etch evidence sync-verify ARTIFACT` / `etch evidence
  sync-replay ARTIFACT`; it deliberately does not share the .NET implementation.
- `ProviderDataCli benchmark-project-review ...`: Windows-host-only benchmark referee that
  rebuilds a disposable real-project candidate, executes the declared seven-
  restart protocol, leaves the densest SchDoc visible, and writes the strict
  `org.etch.project-review-benchmark` receipt. `etch
  verify-project-review-benchmark --input RECEIPT` is the Altium-free verifier;
  it checks boundaries, host classification, process/memory evidence, semantic
  sync equality, exact cache split, ranked tracks, phase attribution, and all
  eight evidence-bound optimization verdicts before verifying the canonical
  receipt hash.
- `project.review`: promoted read-only single-snapshot review pipeline. It
  resolves one native project context, opens the target PcbDoc no more than
  once, invokes the native project compiler exactly once, then gives that same
  compiled context and snapshot to Messages collection, schematic/PCB synchronization,
  native PCB DRC, six-view visual inspection, and review-queue generation.
  The report binds each component gate by hash, records actual open/compile
  counts and fully attributed timings, proves all project/PcbDoc/SchDoc bytes
  unchanged, rejects a snapshot invalidated during review, and never converts
  native findings into a clean result. `retain_document_path` is shown only
  after every state gate completes. Standalone actions remain available.
  Optional `artifact_store_directory` writes every native report, semantic
  collection, review artifact and capture into an immutable raw-SHA-256 store.
  Its path-free artifact set is part of the primary report's canonical hash and
  records both within-set uniqueness and new-versus-reused object bytes.
  `ProviderDataCli verify-project-review --input REPORT` verifies the compact primary
  report and its one-resolution/one-compile/shared-snapshot contract without
  Altium; adding `--store DIR` also resolves and hash/size-verifies every
  referenced object. Advisory paths and timestamps are not part of the
  canonical hash.
- `ProviderDataCli artifact-store-put|build-set|verify|verify-set`: standalone .NET CAS
  operations. Objects live at `objects/sha256/<prefix>/<raw-hash>`, are created
  atomically and immutable, and are keyed only by their raw bytes. Reference
  documents contain schema/version, qualified hash, byte length, media type
  and logical kind—never checkout paths. The compatibility resolver also reads
  older path-based `{path, bytes, sha256}` references. There is no time-based expiry;
  missing or changed content returns a typed error and never a partial result.
- `etch drift --input PROJECT_STATUS_INPUT [--output REPORT] [--cached-only]`:
  compose `org.etch.project-status/0.1.0` through the shared .NET core. Resource
  rows report native/mirror freshness, existing semantic-plan drift and compact
  last apply/approval lineage; sync rows verify the native comparator artifact;
  cache and calibration rows report invalidation. All row identities, ordering,
  summaries and the path-free canonical hash are rechecked by `etch
  status-verify --input REPORT`. MCP `etch_status` and the Operations Status tab
  invoke/display the same core; MCP status remains available on an Altium-free
  machine without a native API token (native MCP tools still fail authentication).
  `--cached-only` performs zero native-file and
  zero Altium reads; without it, only explicit file SHA-256 reads are added.
- `project.convergence.plan/apply` and `etch convergence plan|apply`: compose
  existing managed state surfaces into one whole-project transaction graph.
  The request schema is `org.etch.project-convergence-request` version
  `0.1.0-experimental`; every member declares its exact plan/apply pair,
  stage, dependencies, plan output, parameters and rollback resource set.
  The shared .NET core accepts only promoted pairs and requires each later
  stage to depend transitively on every earlier-stage member, so
  library → schematic → board → output order is data rather than orchestration
  convention. Planning invokes members serially, verifies every member plan
  document/hash, records no-op members separately, and binds active member
  hashes, parameters, aggregate summary, blockers and tier escalation into one
  composite hash. `ProviderDataCli convergence-verify --input PLAN` performs the same
  verification without Altium.

  Apply requires one exact Part-B approval at ELEVATED minimum; a TOP member
  raises the complete plan to TOP. The plugin verifies the composite decision
  once and delegates it in-process only to the enumerated member hashes.
  Existing member receipts carry the composite member attribution, while the
  decision is consumed once at the composite receipt. Existing gated member
  applies still own native semantics and one transaction each. Execution stops
  at the first failure and records precisely which prior members landed; no
  dependent member runs. A full rollback is available only when every landed
  member returned a complete journal and all explicitly declared candidate
  resources have byte-exact file/directory backups. Unknown action pairs,
  production paths, stale plans, incomplete journals and undeclared stage
  ordering fail closed. MCP exposes `etch_convergence_plan` and
  `etch_convergence_apply`; generic `etch_call` remains equivalent.
- `etch placement-group --observed OBSERVED --intent INTENT --desired DESIRED <!-- etch-cli:skip (internal lab verb, not in the public CLI) -->
  --report REPORT`: Altium-free compiler for explicit component grouping and
  optional deterministic courtyard row packing. It emits ordinary IR-v2 class,
  room and explicitly declared component resources for the existing
  `design.pcb.plan/apply` path. Packing uses only declared per-designator
  courtyard bounds, designator-ordinal order and the 2540 nm lattice. Room
  priority shifts induced by Altium registration must be listed in
  `room.priority_adjustments`; no optimizer, inferred legality or routing
  semantics exist.
- `design.pcb.plan/apply`: hash-bound IR-v2 desired state for promoted board
  setup resources. Plan is Altium-free and binds desired/observed
  roots, native hash, policy, provider and migration fingerprints plus exact
  TOP-tier approval tuples. A corrupt or unreadable approval ledger, or one
  that fails the ledger contract, refuses as 409 `APPROVAL_INPUT_INVALID`
  (see "Approval-input refusals"). Candidate targets apply without an
  approval: a PcbDoc under `<work root>\canaries\`, or under the daily work
  root outside every release root (the sheet book's rule), needs no
  `approval_ledger_path`, `approval_path` or `attribution_ledger_path`. Without
  a ledger, the plan of a candidate target counts its own approval tuples as
  granted; the plan result and the apply receipt say
  `approval: "candidate-target"`. A release-root target, a path that only looks
  like a work root (`..`, a sibling that shares the prefix, a stream or device
  form), an apply that supplies `approval_path` and a composite member keep the
  ledger and the sealed approval. So does a target where the target itself or
  any existing folder from the drive root down to it is a reparse point
  (junction, symlink, mount point), or where reading those attributes fails.
  Apply preflights an unmodified candidate, writes a
  durable backup/journal before the first setter, executes one serial
  PCBServer transaction, safe-saves, closes/reopens, forces a native pull and
  requires an empty unapproved second plan with zero unrelated resource
  changes. Promoted families cover copper/dielectric stack topology,
  internal-plane net assignment by stable net address, durable typed PCB rules,
  explicit net/component/differential-pair classes whose members are stable
  IR addresses, native confinement rooms bound to explicit component classes,
  internal named via templates with exact layer spans, and
  master-stack controlled-impedance profile intent. A layer-count change edits
  the `layers` of `pcb/layer-stack/physical`: rows keep Top Layer first and
  Bottom Layer last, `index` runs 0..n-1, an internal plane takes a
  `layer_id` of `eV6_InternalPlane1..16`, `role: "internal-plane"` and a
  `plane_net_address` (the address of a net resource, or null), every other
  copper layer `role: "signal"`, and each row carries `copper_thickness_nm` and
  a `dielectric` (or null). For example, two planes between Top and Bottom:
  `{"index": 1, "layer_id": <eV6_InternalPlane1>, "name": "GND", "role": "internal-plane", "copper_thickness_nm": 17780, "dielectric": {...}, "plane_net_address": "<address of the GND net resource>"}`.
  A wrong role is `LAYER_ROLE_MISMATCH` (the details name `expected_role`); an
  internal plane whose net has no address makes the re-export lossy
  (`POST_APPLY_OBSERVATION_LOSSY` with a `hint`). A dielectric's `loss_tangent_ppb` cannot be
  written through Altium's API (the setter leaves the old value): a desired
  value that differs from the observed one (0 for a new layer) is a plan
  blocker, and the writer checks the value in memory before any save
  (`LOSS_TANGENT_NOT_WRITABLE`). Set loss tangents in Altium's Layer Stack
  Manager. Polygon resources manage
  the complete boundary segment list (including arcs), net and copper layer,
  enable/lock state and per-polygon pour settings. Cross-polygon precedence and
  shelving live in the document-scoped `pcb/polygon-manager/main` resource.
  Its order must be a bijection over all polygon addresses; apply writes native
  `PourIndex` values from that sequence, applies `IPCB_Polygon2` shelving, and
  invokes exactly one `RepourAllPolygons` per serial transaction. A shelved
  polygon's net is read from native `RestoreNetName`, because its active net
  pointer is intentionally null. Altium alone performs repour;
  poured area/validity/status are integer-canonical derived evidence under an
  ignored property path and never desired geometry. Calculated impedance is
  observed under the Altium property envelope and never authored as desired
  state; via dimensions are canonicalized to the native coordinate lattice
  before approval. Compiler-generated classes and non-durable calculated rule
  fields remain observed-only. Altium-derived split-plane segmentation is
  explicit reviewed observe-only state until polygon intent is promoted.
  Room geometry is authored as a confinement-rule polygon; room membership is
  authored only through `InComponentClass(...)`. Geometry is exact on Altium's
  native 0.0001 mil / 2540 nm coordinate lattice. Provider-created rooms and
  explicit classes carry `etch:<address>` native identities, allowing exact
  update and deletion while imported/native resources remain observe-only.
  Room deletion precedes class deletion and a still-referenced class fails
  closed. Component transforms are written only for exact, explicitly declared
  managed component resources with hash-bound approval; an undeclared or merely
  room-associated component is never moved. Route geometry is never written.
  Unrelated-retention hashes remove every declared `ignore_changes` JSON
  pointer before comparison, matching plan semantics for derived room
  membership and native identity fields. Document-resource state additionally
  covers units/origins, exact visible-layer IDs, standard grids, named
  Cartesian and polar grids, all-layer horizontal/vertical/
  plus-or-minus-45-degree and point guides, and named layer sets. These
  resources are low approval tier. Active
  layer-set identity is asserted only for a unique physical-membership match;
  ambiguous equivalent presets are left inactive. A desired state may mark at
  most one layer set active; with none active, apply leaves the current set
  alone (a set made current reads back inactive after save/reopen unless it is
  the unique match). Native layer-set deletion
  is unavailable and fails before mutation. Application-global hotspot,
  snap-to-object, axis/angular and per-object-class preferences, plus guide
  names/locks/arbitrary angles, are not represented as PcbDoc fields. The
  `keepouts` collection covers native track, arc, fill and region exclusion
  geometry; once any keepout is managed, board keepouts missing from the
  desired state are planned deletes. The writer rewrites managed keepouts and
  removes planned deletes only: board keepouts the desired state observes and
  a footprint's own keepouts stay untouched. It preserves exact layer
  identity, locked state, typed geometry (including region hole contours),
  distinguishes canonical Keep-Out-layer primitives from off-layer
  `IsKeepout` primitives, and records routing versus placement class. A
  reserved provider `UnionIndex` namespace makes created resource addresses
  self-describing after native save/reopen (they read back `managed`; an
  adopted pulled keepout keeps its address); unmanaged imports retain semantic
  identities until explicit adoption. Identical keepouts (same row, no native
  UniqueID, or a copied provider keepout) each get their own address: later
  occurrences carry a deterministic occurrence suffix in canonical row order,
  are observed (never a second managed owner) and are listed in
  `reviewed_observe_only` as `KEEPOUT_DUPLICATE_DISAMBIGUATED`; a re-pull of an
  unchanged board gives the same addresses. Dimensions (`d-`), guides (`g-`) and polygons use the same rule and report
  `DIMENSION_DUPLICATE_DISAMBIGUATED`, `GUIDE_DUPLICATE_DISAMBIGUATED` or `POLYGON_DUPLICATE_DISAMBIGUATED`. A keepout's `altium.properties`
  (identity provenance) are provider-owned and never a plan change. Keepout rule effects and violation
  evaluation remain Altium-owned derived state. The `dimensions` collection
  (resource type `dimension`) covers native dimension objects of every kind
  (`linear`, `angular`, `radial`, `leader`, `datum`, `baseline`, `center`,
  `linear-diameter`, `radial-diameter`): layer, lock, reference points, text
  position, height, width, gap, precision, prefix/suffix, unit, style and arrow
  and extension settings (angular dimensions also `radius_nm` and `sector`: four
  references, two per measured line, the arc drawn at `radius_nm` around their
  intersection; without a radius the arc collapses), with the same identity rules as keepouts (own reserved
  `UnionIndex` namespace; a pulled dimension stays observed until adopted; a
  footprint's own dimensions are never deleted). Dimensions are low approval tier.
  A fresh pull without `identity_seed_bundle_path` addresses etch-written dimensions as `pcb/dimension/u-<UnionIndex>`;
  pull with the last desired bundle as the seed to keep the desired addresses (re-plan is then empty).
  References are free points: the public API exposes a reference's primitive anchor only as a native handle it cannot
  resolve or set, so a radial or diameter dimension written by etch measures 0 until it is re-attached in Altium.
  `pcb.primitives.inspect` with `kinds: ["dimension"]` lists board dimensions compactly (kind, layer, references,
  measured `value` in the dimension unit and `value_nm` for lengths, angles in degrees, `text`, `unit`, `unit_style`,
  `locked`, `owned`); `full=true` returns the same snapshot `design.pcb.pull` reads.
  The `texts`, `fills` and `regions` collections (resource types `text`, `fill`, `region`) cover free board
  primitives: not inside a component, polygon or dimension, and not a keepout (keepouts stay in `keepouts`).
  The spec is `layer_name`, `locked` and `geometry` (text: `at_nm`, `text`, `text_height_nm`, `stroke_width_nm`,
  `rotation_udeg`; fill: `at_nm`, `width_nm`, `height_nm`, `rotation_udeg`; region: `contours` with one outer
  contour and optional `hole` contours). The net name is read back in `altium.properties` only and is never a plan
  change. Identity follows the keepout rule with its own reserved `UnionIndex` namespaces (addresses
  `pcb/<type>/u-<UnionIndex>` for etch-written ones, else the native UniqueID, else minted `t-`/`f-`/`r-`;
  identical rows report `FREE_PRIMITIVE_DUPLICATE_DISAMBIGUATED`). A pulled primitive stays observed until adopted;
  only managed ones are written and only planned deletes of managed ones are removed (an observed primitive
  missing from desired is never deleted). Apply updates an existing primitive in place, so its UniqueID, font,
  mirror, justification and net are kept; a new address is created. A primitive in a union etch does not own (a
  user union or another etch feature) is refused with `FREE_PRIMITIVE_UNION_FOREIGN` before any change. Text
  is low approval tier; fills and regions are copper-capable and planned with electrical risk.
  Mechanical bodies and
  back-drill definitions remain reviewable observe-only resources. The common
  `etch release plan`
  and `etch release apply` CLI/MCP verbs dispatch `.PcbDoc` paths to this state engine.

  Managed polygon intent is exact membership: polygons absent from desired are
  deleted only when the polygon-manager resource owns the complete collection;
  an empty managed collection converges to an empty virtual manager instead of
  leaving a perpetual synthetic resource. Board-outline apply also rebuilds
  Altium's native outline cache and removes only anonymous unattached cutout
  regions plus redundant stack regions on non-rigid-flex boards. These are
  derived-cache repairs, not authored copper deletion.
- `design.mba.pull`: promoted read-only state projection for a saved MbaDoc.
  `bindings_path` names an `org.etch.mba-child-bindings` document whose board
  manifests and project connector contracts are hash-verified before native
  inspection. One typed IMBA2 pass emits board-instance, transform,
  connector-instance, mated-pair and native-validation resources. Missing or
  ambiguous child/connector/mate identity blocks only the affected subtree.
  Native-file plus binding-policy cache hits do not touch Altium. No MbaDoc or
  child-board writer is used.
- `design.check`: read-only, hash-bound design status. One native job
  compiles the project, projects typed PCB outline/content plausibility in
  integer coordinates, previews schematic-to-PCB ECO differences, runs native
  PCB DRC, scopes Messages rows to the exact project/PcbDoc/MbaDoc set,
  verifies child IR-v2 PcbDoc manifests against the MbaDoc mirror, and runs
  typed IMBA collision validation. It emits capture requests bound to the
  PcbDoc SHA-256; semantic results never depend on focus or pixels. Host-only
  `etch digest --design`, `etch query --design`, and `etch review-queue`
  verify and project that report. Review queues re-hash capture bytes and reject
  stale source/capture hashes. Windows bundle paths need not resolve during
  offline replay because the native report carries hash-matched verification
  attestations; explicit deep verification still reopens accessible bundles.
  Reports include integer-millisecond attribution for compile/snapshot, PCB
  inspection, native ECO comparison, DRC, cross-document validation, Messages
  collection, report assembly, and total wall time. Integer storage preserves
  IR-v2's no-floating-point canonical hash contract.
- `bulk.execute`: one bounded ordered envelope for up to 256 promoted managed
  operations, with per-item timings, fail-fast default and optional
  `continue_on_error`. Nested batches and gated actions are rejected. Native
  inspection actions inside a bulk require a unique allowlisted
  `artifact_path`; their primitive payload is written atomically and only the
  compact artifact receipt is retained in the bulk result.
- `ipc_footprint.discover`: typed readback of Altium's installed
  `FootprintWizard` server and its `PCBLibCreate` / `BatchPCBLibCreate`
  commands. `ipc_footprint.options` embeds the complete field/legend schema
  from all 38 installed Altium templates. Productive `ipc_footprint.batch` uses
  Altium's registered native batch process as the primary path for 36 families.
  `Chip Array` uses a managed queue around Altium's built-in single-footprint
  wizard because Altium rejects its installed batch token. Altium also rejects its
  exact installed SOF workbook and has no SOF node in the single wizard; SOF
  therefore fails closed with no output. No custom footprint generator exists.
  Every family, fallback, and limitation remains visible in options metadata.
  Density values follow the installed templates exactly: `M` = Most / Level A,
  `N` = Nominal / Level B, and `L` = Least / Level C. `N` (Nominal, the
  general-purpose land pattern) is the default that `ipc_footprint.options`
  reports and agents should use. Ask for `L` (compact) or `M` (robust) only when
  the design needs it. Every nonblank package
  field must match the installed template and either reach a visible named
  wizard control with immediate readback or pass an explicit native-derived or
  tied-field invariant. Two independent fields may never overwrite the same
  control. Package selection uses the built-in wizard's stable tree identities
  and deterministic logical navigation; it never relies on virtual-node screen
  coordinates. Unknown headers, missing required fields, invalid numeric or enum
  formats, unsupported density tokens, field collisions, and unconsumed controls
  fail the item instead of being ignored. `FootprintDescription` is applied to
  the generated component and verified after native reload.
  Altium's native batch **Produce STEP model** and single-wizard **Generate STEP
  Model Preview** controls are enabled and read back by default. Failure to set
  the applicable control aborts the footprint. The only opt-out is
  `no_3d_model=true`; the old
  `produce_step_model` name is rejected.
  Every output is reloaded through `IPCB_Library` for typed component,
  primitive, and body read-back. Seven legacy THT families create embedded
  component bodies but do not emit separate STEP files; options reports native
  body and STEP capabilities independently.
  The all-families acceptance run (maintainer test host) checkpoints after
  every family and resumes an interrupted run only when the requested family
  set, strategy, and 3D policy match the checkpoint. Native report errors terminate
  immediately. `/v1/ipc-sessions/{id}/cancel` remains directly available while
  the wizard owns the dispatcher. `ipc_footprint.control_profile` reports the
  control profile that is validated and hot-reloaded for every batch session.
- `render.library`: batch PcbLib and multipart SchLib rendering. Selection is
  typed and all library images are painted by Altium's native APIs at the exact
  requested dimensions. PcbLib uses an exact-size temporary graphical viewport
  plus `IPCB_GraphicalView.RenderToDC`; SchLib uses
  `ISch_ServerInterface.PaintLoadedComponentThumbnail` directly, without
  opening, fitting, cropping, or sampling the editor canvas. Two identical
  consecutive native frames are required. Cache
  keys bind source hash, component/part, view/layer, dimensions and extension
  version. PcbLib layer captures enter Altium's configured native Single-Layer
  Mode, verify the selected `TV6` layer through the board API, gate the relevant
  layer visibility objects, and restore prior view/options in `finally`.
  PcbLib captures create an Altium-native temporary viewport at the exact
  requested resolution, render directly through `IPCB_GraphicalView.RenderToDC`,
  and close that viewport afterward. No screenshot scaling, cropping, or
  letterboxing is used. The 3D top view reuses the validated 2D look-at and
  zoom exactly; angled orthographic views use Altium primitive and component-
  body XY/Z bounds and never zoom closer than that 2D frame. Cache keys include
  the executing module identity, so a rebuilt renderer cannot reuse stale
  evidence.
  PcbLib/PcbDoc capture uses a scoped display profile: every native placement
  grid and mutable annotation is disabled, and nothing is recoloured. Colours
  (2D layer and workspace colours; 3D background, board, copper, solder mask
  and silkscreen) are Altium's current view configuration, so a capture looks
  like the Altium view; 3D camera results carry `altium_colors`, the values read
  back from `IPCBGraphicalViewConfiguration1` (e.g. `copper_3d`). 3D views are
  orthographic unless the request sets `projection: "perspective"` (Altium's own
  `IsPerspective`, read back and reported as `camera.projection`; also part of
  the cache key). A changed Altium colour scheme needs `force`. The scope snapshots global
  system options, grid enablement/sizes/colors, layer visibility, and both view
  configurations. It restores the operator's original 2D/3D configuration last
  and turns any failed restoration into a job error rather than silently
  leaving Altium modified.
  SchLib selection is resolved by library path and part index, so batch output
  is independent of the focused editor and docked-panel layout.
  SchLib vector rendering uses Altium's native
  `IComponentMetafilePainter.DrawToMetafile` output as its source of truth.
  The portable Python controller accepts `formats=["png", "svg"]`, downloads
  each hash-bound EMF artifact, and converts it with `emf2svg-conv`. Set
  `ALTIUM_EMF2SVG` when the converter is not on `PATH`, and provide the local
  `svg_output_directory` because the Altium output directory is a Windows path
  in the isolated-VM deployment. SVG text mode is `text` by default and is
  currently the only supported mode: pin names, pin designators, comments, and
  designators remain searchable `<text>` nodes. The controller cross-checks
  Altium's parameter and pin identities before removing component-only fields;
  both stored and rendered overbar pin-name forms are protected. It also writes
  an explicit `viewBox` and `preserveAspectRatio` so consumers cannot stretch
  text independently of symbol geometry. The controller rejects invalid XML,
  missing text, invalid bounds, and degenerate all-zero geometry. It retains the
  native EMF beside the SVG for provenance and pixel/vector comparison.
  PcbLib vector rendering deliberately follows a different path. Altium's
  PcbLib `RenderToDC` flattens an EMF recording target to one embedded bitmap,
  so it is rejected as a false vector artifact. For `formats=["png", "svg"]`,
  the worker captures every footprint primitive, layer, painting bound, pad
  shape/rotation/hole, track, arc, fill, text and region contour through typed
  `IPCB_LibComponent` APIs. The controller converts that hash-bound native IR
  to SVG with real geometry and searchable text. Each SVG group carries its
  Altium primitive index, kind and layer; the companion JSON retains exact
  internal-unit and metric dimensions. The exact-resolution native PNG remains
  the pixel-authoritative visual referee, while SVG/JSON are the
  dimension-authoritative inspection artifacts. The controller rejects bitmap
  elements, incomplete primitive manifests, identity/hash mismatches,
  degenerate painting bounds, unrepresentable primitives without native
  bounds, and native-PNG/SVG viewport mismatches. Optional
  `svg_rasterizer="rsvg-convert"` writes a local raster sanity preview without
  making that preview authoritative. Single-layer SVG requests preserve
  Multi-Layer pads and holes, matching Altium's layer semantics.
  Altium may display inactive context as gray/monochrome when those modes are
  enabled in user preferences; configure only **Hide Other Layers** when fully
  blank inactive layers are required.
- `render.document`: native PcbDoc and SchDoc rendering. PcbDoc accepts the
  same orthographic views and verified Single-Layer Mode captures as PcbLib.
  PcbDoc also uses the exact-resolution temporary viewport and direct
  `RenderToDC` backend. Layer changes call Altium's native forced graphical
  rebuild before capture; state is read back and restored afterward.
  PcbDoc 3D views enter 3D through the typed graphical interface, set
  `IPCBGraphicalViewConfiguration1.IsPerspective` (false unless
  `projection: "perspective"`), execute Altium's
  installed `PCB:ResetCamera To=...` commands, and return camera quaternion,
  up-vector and projection read-back with every capture. The renderer hides
  Messages panels during capture and restores them afterward.
  Both document types accept native primitive UniqueIDs; schematic targets are
  selected through `ISch_GraphicalObject` and framed through the typed native
  `ISchDocument.Zoom_Selected` operation. Visible/focused editor panels are
  hidden first through `IGUIManager`; Altium floating `SCH List`/`PCB List` tool
  windows that are not registered there are hidden by exact process-owned HWND
  and restored at scope exit, without simulated input. The render receipt
  reports both suppression paths. Previous selection and view state are
  restored in `finally`.
  Full-board 3D framing enumerates component-owned bodies as well as top-level
  bodies. Side views start from the typed board/body fit rather than the much
  smaller isolated-footprint seed. Because the native camera can publish
  before Altium rebuilds its RenderToDC display list, only an exact empty
  foreground is retried under a bounded in-process wait. When side-on
  `PCBLocationToClient` collapses XY probes, scale is derived from Altium's
  typed 3D bounds and native rendered pixel bounds; the final pixel safety
  margin remains mandatory and fail-closed.
  For changed-resource review, `resource_type`, `resource_id` and qualified
  `resource_sha256` must be supplied together; `selected_unique_ids` binds the
  exact native selection. Supported resource types are `component`, `room`
  and `board-region`. The cache key also includes the document hash, view,
  layer, renderer fingerprint/version and dimensions. A verified hit reads the
  exact image before opening the document and reports
  `altium_object_model_access=false`; any incomplete binding or hash mismatch
  fails closed or becomes a serial native miss.
- `visual.inspect`: one native job binds editor captures and typed semantic
  inspection to the same source SHA-256. It writes an atomic native manifest
  and a bounded semantic JSON artifact. The Python `visual_inspection` module
  downloads every artifact through `/v1/artifacts/content` with an exact hash,
  performs deterministic image/geometry/style checks, creates lossless zoom
  tiles, and emits an HTML gallery plus a review bundle. Tiles never replace
  the Altium canvas as evidence. Pixel association is target-scoped unless a
  proven Altium canvas transform is available; missing per-primitive pixel
  bounds are reported as unsupported, never inferred.
- `/v1/ui/snapshot.png`: captures the visible Altium window or titled active
  dialog from the HTTP thread, so an agent can observe loading, progress and
  errors even while the UI dispatcher is busy. `/v1/activity` and
  `/v1/activity/wait` provide the corresponding native status/progress/modal
  state and stable-idle gate. Jobs may queue while Altium is busy, but dispatch
  is blocked until the native sampler proves a responsive heartbeat, zero
  process depth and no visible modal popup; a recovery/error dialog therefore
  cannot contaminate a render or mutation.
- `/v1/artifacts/content`: streams only allowlisted files with a caller-supplied
  SHA-256. A changed artifact returns an error instead of stale evidence. The
  limit is 256 MiB, and 2 GiB for a job result file under
  `<work root>\_results\`, where the work root is the host's own or any folder
  inside an allowed root (a client's `host_work_root`); a larger file is refused
  with `ARTIFACT_TOO_LARGE`.
- `POST /v1/artifacts/batch/hashes`, `/v1/artifacts/batch/read`, `/v1/artifacts/batch/write`:
  batch forms of the artifact hash, content read and content write routes for
  sparse design bundles. Each batch is one signed request (one replay nonce),
  at most 512 items; a read batch returns at most 8 MiB in total. Every item
  carries its own SHA-256, checked per item; a missing or changed item is
  reported per path (404/409). A write batch checks every item (hash,
  overwrite and expected-current binding) before writing any item, then
  writes each through a temp file and move. Clients that get 404 for the
  route fall back to the single-file routes; a 413 halves the batch.
- `/v1/jobs/{id}/artifacts`: discovers only hash-bound files explicitly attached
  to that authenticated job's result or message diagnostics. Downloads use an
  opaque per-artifact identifier and revalidate SHA-256 before streaming.
  Artifact catalogs and immutable request parameters are retained in the atomic
  job journal, so downloads and HMAC-signed explicit replay remain available
  after an Altium restart.
- `pcb.inspect`: native layer-stack and design-rule readback, including
  controlled-impedance state, board/content bounds, physical-plausibility
  warnings and a deterministic state hash; large snapshots can be written as
  atomic JSON artifacts. Missing outlines and dimensions over 1000 mm are
  explicit warnings, never silently accepted as an ordinary board. Content
  outside the native outline is also an explicit physical-plausibility fault.
  Content bounds include native object-type counts and at most 16 bounded
  primitive samples so implausible geometry can be traced without an unbounded
  response. Altium's null-UniqueID internal board-shape region is classified as
  structural state; persisted region primitives remain physical content.
- `pcb.impedance.apply`: hash-bound, backup-first master-layer-stack impedance
  profiles with explicit signal/reference layers, trace width/gap, target,
  tolerance and per-layer transmission-line data. Acceptance requires native
  safe save plus close/reopen readback.
- `schematic.inspect`: bounded typed SchDoc primitive inventories.
- `schematic.plan` / `schematic.apply`: hash-bound stable-ID desired state for
  the promoted native SchDoc subset: wires, buses, net labels,
  ports, power ports, no-connects, lines, rectangles, text frames, embedded
  images, blankets, and directive/parameter sets with owned parameters. Apply is backup-first and requires safe-save, full document-cache
  eviction, close/reopen read-back, stale-state rejection, protected deletion
  and byte-verified rollback.
- Schematic directives and annotation graphics in the same plan/apply:
  `no_erc` takes `active`, `suppress_all` (default true) or a native
  `error_kinds` / `connection_pairs` subset with `suppress_all=false`,
  `symbol` (`cross-thin`, `cross-small`, `cross-thick`, `checkbox`,
  `triangle`) and `rotation`; only the named fields are written, so a bare
  No ERC keeps Altium's defaults. `differential-pair` is a parameter set that
  always carries `DifferentialPair=True` (plus optional rule parameters).
  `parameter-set` with `ClassName` gives a net class on compile. `blanket`
  takes `collapsed` and `line_style` (0 solid, 1 dashed, 2 dotted,
  3 dash-dotted); `compile-mask` is a rectangle with `corner_internal` and
  `collapsed`. `text` and `note` take `alignment` (`left`, `center`,
  `right`), `text_margin_internal` and `clip_to_rect`; `note` adds `author`
  and `collapsed`; notes are always drawn filled, so they take no `solid` or
  `transparent`. Bool fields left out are written with their defaults
  (`solid`/`transparent`/`clip_to_rect`/`collapsed` false, `word_wrap`,
  `show_border`, `keep_aspect`, `embedded` true), and compare expects
  those same defaults. `image` takes `embedded` (default true; false links the
  file). Readback reports each of these fields. Observed on Altium 26.12:
  `suppress_all=true` stores every native error kind and connection pair
  (read back in `error_kinds` / `connection_pairs`). A subset No ERC
  (`suppress_all=false`, `error_kinds` as comma-separated native names such
  as `Nets with only one pin`) is stored, read back exactly and suppresses
  selectively: ERC hides only violations of the listed kinds at the marker,
  also after the sheet is closed and loaded again from disk. `etch check`
  counts these under `suppressed`. Place the marker on the electrical point
  of the object (pin end, wire vertex); a marker off any connection point is
  reported as `Floating No ERC` and suppresses nothing. A No ERC placed on a
  net label's hotspot attaches the label, so ERC no longer reports it as a
  floating net label whatever the subset is: that is connectivity, not
  suppression, and `suppressed` stays 0. A collapsed compile mask no longer masks its contents.
- `schematic.plan` with `compare: true` reads the open sheet and gives every
  operation a `state`: `noop` (already in place), `pending`, `conflict`
  (create over a different object) or `missing` (update of an absent object),
  plus `pending_operation_count` and `converged`. A re-plan after a
  successful apply is all `noop`. Compare refuses 409
  `UNSAVED_DOCUMENT_CHANGES` when the open document has unsaved edits and
  409 `NATIVE_STATE_STALE` when the file hash differs from
  `expected_sha256` before or after reading the sheet. Reusable sheet symbols and native signal-harness
  objects are separately promoted writers with their own exact readback rules.
- `schematic.apply` component `update` keeps every field it does not name (APPLY-KEEPLOC): the placed
  `at_internal`, `rotation`, `mirrored`, `designator`, `comment` and `part_id`, and for the designator and
  comment text their `visible`, `offset_internal` (symbol frame) and Autoposition flag. Text rotation is kept
  only while the part's rotation and mirror stay; an auto-positioned text on a part whose rotation or mirror
  changes is placed by Altium (native behaviour). `library_path` and `lib_reference` are named together
  (re-copy from that SchLib; one without the other is 400 `FIELD_REQUIRED`) or not at all (the part is
  re-copied from its placed self, so parameters and model links stay). A rotation/mirror change first
  returns the part to rotation 0 unmirrored, then mirrors and rotates; every native Mirror call is checked
  against the state it must leave (422 `SCHEMATIC_COMPONENT_MIRROR_FAILED`, rolled back). An explicit text
  `offset_internal` sets Autoposition false, so a later native rotate/mirror keeps the offset; the post-save
  readback checks the merged fields, and the designator/comment text records report `autoposition`.
- Text justification on a component `update` (KEEPLOC-JUST): `designator_text`/`comment_text` take an optional
  `justification`, the native TTextJustification index 0..8 (0 BottomLeft, 1 BottomCenter, 2 BottomRight,
  3 CenterLeft, 4 Center, 5 CenterRight, 6 TopLeft, 7 TopCenter, 8 TopRight; anything else is 400
  `INVALID_ATTACHED_TEXT_JUSTIFICATION`), the same encoding the text records report. A named value is
  written after the rotate/mirror steps and checked by the post-save readback. An unnamed one is kept
  wherever the text's offset is kept and the part's mirror stays: it is written back after the
  reset/orient steps (a rotation-only update of a mirrored part un-mirrors and re-mirrors it). An update that
  changes `mirrored` leaves the justification to Altium's one native Mirror, which mirrors the text with its
  offset (KEEPLOC-LIVE: a manual BottomLeft designator became BottomRight on an un-mirror), so a text that
  ran away from the body still does; name `justification` to pin it instead. An auto-positioned text on a
  newly rotated/mirrored part is placed by Altium, justification included.
- Production `schematic.sheet_plan.apply` needs a sealed, single-use approval
  of the exact native plan: write it with `schematic.sheet_plan.plan`
  `plan_artifact_path`, run `plan.review` and `plan.approve` (tier `low`; the
  seal is the gate) on it, then pass `approval_path`,
  `attribution_ledger_path` and `receipt_path`. `operator_approval` (the plan
  hash echoed back) is refused 403 `APPROVAL_DECISION_UNSEALED`. Candidate
  targets apply without an approval. A candidate target is one under
  `<work root>\canaries\`, or under the daily work root outside every release
  root (the sheet book's rule). A release folder that is merely named like a
  candidate is production.
- Junction declarations belong to `schematic.sheet_plan.*`: the validator
  permits exactly three wire arms, the writer persists those native wires,
  and Altium derives the visible dot and compiled connection. Direct
  `schematic.apply` rejects `junction` because AD discards a standalone
  `eJunction` factory object during SchDoc save.
- `outjob.discover`: typed `IOutputer` discovery. `outjob.validate` resolves
  native `[Project]`, `[PCB Document]`, `[ActiveBOM Document]` and aggregate
  physical-document sources, verifies project membership, checks per-medium
  compatibility, native page support and enabled state, validates persisted
  output paths, and verifies BOM configuration. `outjob.attach` adds an allowlisted
  candidate OutJob through typed `IProject.DM_AddSourceDocument` with a native
  hash guard, safe-save/readback and rollback. `outjob.apply` (legacy direct
  writer with no plan or approval; use `design.outjob.plan`/`design.outjob.apply`
  for managed changes) sets an authored OutJob's native target medium, output folder (`output_path`: the container's
  `OutputBasePath`, read back by `outjob.inspect` as `output_base_path`; a relative folder is under the project
  folder and the result reports the resolved full path; the folder is read back from the saved OutJob; a folder that
  does not read back after save and reopen fails with `OUTJOB_OUTPUT_PATH_NOT_PERSISTED` and restores the
  original (a guard: in 1.8.7 the folder persisted in live checks); refused with 400 and `details.field: output_path` before anything is
  written: a relative folder whose `..` leaves the project folder, `OUTPUT_PATH_OUTSIDE_PROJECT`; a folder rooted
  without a drive such as `\out`, `OUTPUT_PATH_ROOTED_WITHOUT_DRIVE`; a drive-relative folder such as `C:out` or `C:`,
  `OUTPUT_PATH_DRIVE_RELATIVE`; a `\\?\` or `\\.\` device path, `OUTPUT_PATH_DEVICE_NAMESPACE`; a UNC folder without
  server or share, `OUTPUT_PATH_UNC_INCOMPLETE`; `..` above a drive or share root, `OUTPUT_PATH_ABOVE_ROOT`; a folder
  name ending in a space or dot (Windows would trim it), `OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE`; a character
  Windows does not allow in a name, `OUTPUT_PATH_INVALID_CHARACTER`; a reserved Windows device name such as `NUL`,
  `CON` or `com1.txt` as a folder name, `OUTPUT_PATH_RESERVED_NAME`; a relative folder under a project folder that is
  not a full path, `OUTPUT_PATH_PROJECT_FOLDER_UNROOTED`, or one the path rules above refuse (for example a `\\?\`
  long-path project folder), `OUTPUT_PATH_PROJECT_FOLDER_UNSUPPORTED` with `details.project_folder` and the parser's
  code in `details.reason`; a drive root such as `C:\` stays `C:\`; a relative folder is never resolved against
  Altium's working directory, and a full path must lie in the allowed roots),
  generator enable state,
  print order, configuration-level variant and canonical paper kind with rollback and persisted
  close/reopen readback. `outjob.run` writes into its required `output_directory` (a full path in the allowed
  roots; missing: `FIELD_REQUIRED`); it does not fall back to the container's `output_path`. `outjob.run` resolves and validates the typed native
  output model first. Folder media execute each enabled `IWSM_Outputer`
  serially so one rejected generator cannot be hidden by a later success.
  PDF/print media first use the atomic typed `IWSM_OutputMedium.Generate` path;
  if that adapter returns false without a Messages error, the action records the
  rejection and falls back to Altium's own synchronous OutputBatch dispatcher.
  This is a native process call, not click/keystroke automation. The OutJob is
  shown only for that fallback because the dispatcher consumes the active
  document view; all state-critical pull/plan/apply operations remain view-free.
  Both routes retain native container selection, variant binding and fresh-file
  hashing. Before either route, every enabled output's native
  `IWSM_PageOptions` must name a supported `PaperKind`; otherwise the action
  fails with `PAGE_SETUP_CONTAINER_MISMATCH` before emitting a file. Altium
  exports negative (internal plane) clearances as positive IPC-2581 copper,
  while Gerber X2 and ODB++ are correct; so a medium with an enabled IPC-2581
  generator fails with `IPC2581_NEGATIVE_PLANES_UNSUPPORTED` before any
  generator runs when any source PcbDoc's layer stack contains an internal
  plane (`IPC2581_PLANE_SAFETY_UNVERIFIED` when the stack cannot be read). This
  applies to `si_pi.carriers.capture` too. The
  requested medium may be any compatible declared container; it
  need not be the persisted editor target. Run captures the prior live target
  before selecting the requested medium, restores it in `finally`, restores the
  exact pre-run OutJob bytes, and returns matching before/after hashes. When an enabled
  folder container contains a BOM generator, a fresh Bill-of-Materials artifact
  (a file under `BOM`, or named `Bill of Materials...` or `<BOM output name>-...`)
  is mandatory; absence fails with `BOM_OUTPUT_MISSING`. Newly added native
  Messages errors fail `outjob.run` with `NATIVE_MESSAGES_ERROR` even when the
  process launcher returns, except proven validation findings. The run stays `succeeded` and the result carries
  `validation_findings` (`count`, `output_type`, `authority: native_messages`, `reports` (the fresh report paths),
  `meaning`, `findings[]`: `source`, `message_class`, `text`, `document`) only when all of these hold: the run ran
  exactly one output, it was accepted and it is a validation output; every new row's Messages class is exactly
  `[Error]` or `[Warning]` (the severity is never taken from the text); every new error is that output's own finding
  (its Messages source is the output's generator or view name, never the OutJob's display name; for an ERC output
  also a `Compiler` row whose document's full path, from the message's `FullDocumentPath`, is one of the run
  project's documents, compared as full normalized paths, never by file name); and the output wrote a fresh,
  non-empty report file in this run (`Status Report.Txt` does not count). A `[Fatal Error]` row fails the run (so a
  footprint comparison that logs "Footprint Comparison Validation failed" as `[Fatal Error]` fails), with one
  exception: BOM Checks logs each BOM violation with the severity set in the project's BOM check options, so for
  `bom-checks` a `[Fatal Error]` row counts as a finding when its source is `BOM`, its callback process is exactly
  `ActiveBOM:CrossProbeWithDesignators` and its document's full path is one of the run project's own `.BomDoc`
  documents. An empty, unknown or `[Violation]` class, a truncated Messages delta
  (counts or rows cut off) or a new error row that was not captured fails the run, as does any other new error (for
  example compiler errors raised while a PDF container compiles the project); the failure's
  `details.validation_findings_refused` names the reason (`messages_incomplete`, `not_single_validation_output`,
  `no_fresh_report`, `fatal_error_row`, `message_class_not_proven`, `error_not_from_validation_output`,
  `classification_failed`, `not_outjob_run`, `no_native_result`, `messages_not_captured`, `run_not_succeeded`). To get findings, give the validation output a container of its own
  and run that container (`output_medium`). Template-free native folder BOM output is
  represented by persisted `General.BatchMode` (Altium 26.12: 0 CSV, 1 text,
  2 Excel .xlsx, 3 HTML, 4 XML with .xsl, 6 PDF; 5 and 7 write nothing); Excel-template output remains
  invalid when its template cannot be resolved. Real native
  canaries cover Draftsman-to-PDF, variant-specific PCB PDF, and fabrication
  output containing Gerber, ODB++ and PDF files. Guessed serialized generator
  records are never an acceptance source.

- `si_pi.carriers.capture` is the native SI/PI exchange-carrier gate. It
  requires a complete, blocker-free managed PCB mirror with the exact
  `pcb/layer-stack/physical` resource, then runs one isolated Folder Structure
  medium for primary IPC-2581 and one for secondary ODB++. Project, PcbDoc,
  OutJob, policy, PCB-manifest, layer-stack, variant, generator-settings and
  artifact hashes are bound into the receipt. Carrier payloads are opaque:
  Etch records fresh nonzero allowlisted bytes and SHA-256 values but never
  parses, interprets or rewrites IPC-2581 XML or ODB++ content. Each native run
  closes and reopens the OutJob for byte-exact restoration, so the action
  reacquires every `IWSM` document/outputer projection before the next carrier.

- `schematic.component_links.{inspect,plan,apply}` also assign a placed
  part's signal-integrity (IBIS) model. An operation's `si_model` is
  `{"model_name", "ibis_component", "ibis_file", "description"?, "file_kind"?}`
  or `null`. Apply replaces every SI implementation of the part by one current
  implementation of model type `SI` whose single datafile link names the IBIS
  `[Component]` (entity) and the IBIS file **relative to the SchDoc's folder**
  (kind `IBIS` unless `file_kind` says otherwise); `null` removes the part's
  SI implementations. Inspect lists each part's `si_models` (name, description,
  current flag, datafile links). Plan drops operations that already match and
  lists them in `unchanged`, so a second plan after apply is empty and an apply
  with nothing to change returns `status: "unchanged"` without saving. Apply
  safe-saves, closes, reopens and reads the links back; a mismatch rolls the
  SchDoc back. Altium's own IBIS import (pin-model conversion), the Signal
  Integrity setup defaults and the SI analyser run only through Altium's
  dialogs and panel, so etch does not run SI analysis; it writes the typed
  assignment and checks the IBIS file on the client (`etch ibis-check`).

  **Domain 4 provider status:** `design.outjob.pull`, `design.outjob.plan` and
  `design.outjob.apply` are the promoted Terraform-style authority for saved
  OutJob state. Pull is loss-addressed and native-hash cached. Plan is
  Altium-free, hash-bound and reproduced by shared .NET, standalone .NET and
  independent Python. Candidate apply invokes only setters named by the plan,
  journals before the first setter, safe-saves/reopens/re-pulls, rejects
  unrelated churn and requires an empty second plan; `fault_after` proves
  byte-exact rollback. Create is supported for generators exposed by native
  `CreateOutputer` and for media by cloning an existing native medium of the
  same class; lack of a class seed fails before an unsafe guess.

  A red OutJob connection is an error indicator and blocks release. Pixels are
  still not provider authority: the validator determines the cause from native
  project/source/page/container state. In the ground-truth fixture an
  unsupported `A1 (594 x 841mm)` page kind produced red; canonical `A4`
  produced green, and restoring each state repeated the transition exactly.
  The lower-level generator could emit a byte-identical BOM in both states, so
  fresh-artifact and Messages checks cannot waive page incompatibility.
  `outjob.validate` reports the native `output_category`, a distinct
  `source_binding` for the output-to-document arrow, enabled-versus-bound
  container membership counts, `all_enabled_bindings_bound`, and an explicit
  indicator policy for every output. A source binding resolves `[Project]`,
  requires exactly one project PCB for `[PCB Document]`, requires exactly one
  project BomDoc for `[ActiveBOM Document]`, or resolves an explicit document
  path. Altium's `[Project Physical Documents]` aggregate token binds
  to the project and requires at least one logical project document; it is not
  interpreted as a literal filename. Every source must exist, belong to the
  project, and agree with native `IsMissingFiles`. Consumers must use those
  fields and `codes`; a red pixel is corroboration and must trigger native-state
  investigation, never a waiver.
  Generator parameter collections are replaced exactly with typed
  `DM_ClearParameters` / `DM_AddParameter` calls and verified by re-pull.

  `project.package.apply` makes a release bundle of a saved project. Altium's
  Project Packager wizard (`WorkspaceManager:Archive`) is not used; by default
  (`engine: "etch"`) etch builds the bundle itself: the member list comes
  from the native project model (every non-virtual logical document; SchLib,
  PcbLib, IntLib and 3D libraries are role `library`; `library_paths` adds
  libraries the project uses without listing them), the files are copied from
  disk into a new zip under `project/`, each at its place relative to the
  deepest folder that holds the project folder and every member (so a library
  next to the project folder keeps its `..\` path and the unpacked project
  opens as it is), an optional `outputs_directory` (for
  example a `release.run` root) goes under `outputs/`, and `manifest.json`
  (schema `org.etch.project-package`, version 1) lists every file's path, role,
  kind, size and SHA-256 plus a `package_hash` over that list. The manifest
  holds no absolute paths or clock values and the entries carry one fixed
  timestamp, so the same project gives the same manifest and the same zip bytes.
  It refuses: an open member with unsaved changes (`PACKAGE_SOURCE_MODIFIED`), a
  member outside the allowed roots, members that only share a drive root
  (`PACKAGE_ROOT_UNSAFE`), an existing archive (`PACKAGE_EXISTS`), an archive
  inside the bundled folder or the outputs folder, an empty outputs folder and
  links. The zip is written as
  `.partial`, re-read and hash-checked, then moved into place; no Altium
  document is written. `project.package.unpack` verifies a bundle against its
  manifest (entry set, sizes, hashes, `package_hash`) and extracts it into an
  empty folder in the work root, refusing entry names that are rooted, carry a
  drive or `..` segment, or leave the destination; it returns the unpacked
  `project_path`, which opens and exports like the original.
  `engine: "native"` instead calls Altium's packager through the typed
  `IWSM_Workspace.DM_CreateProjectPackage(project, config)` with a fixed managed
  `IProjectPackagerConfig` (archive name only; no absolute paths, generated
  outputs, history, EDIF, project tree or server unlink; Altium's setters are
  ignored). It takes no `outputs_directory` or `library_paths`
  (`PACKAGE_NATIVE_PARAM_UNSUPPORTED`). No dialog allow-list is started (the global
  monitor still fails modals closed): a new visible window fails the action
  (`PACKAGE_NATIVE_WINDOW`,
  window closed with WM_CLOSE, archive removed). Sources are hashed before and
  after (`PACKAGE_MUTATED_FILE`), and the zip is read back: relative entries
  only (`PACKAGE_NATIVE_ENTRY_UNSAFE`), project file and every member present by
  name (`PACKAGE_NATIVE_INCOMPLETE`). The receipt lists entries, size and SHA-256.
  Altium gets the archive file name only; the zip it writes in the project folder
  (or its parent) is moved to `archive_path`. The call has a hard 90 s time limit:
  a watchdog aborts the config (every later getter throws E_ABORT), closes any new
  window with WM_CLOSE and fails with 504 `PACKAGE_NATIVE_TIMEOUT`, the archive
  removed; the error and the receipt list the config getters Altium called
  (`getters`) and `time_limit_s`. `engine: "native"` is opt-in: a name-only call
  completed live once (5-member zip, about 2 s; an earlier full-path call hung in
  `DM_CreateProjectPackage`); `engine: "etch"` stays the default.

  `release.run` is the promoted generated-artifact gate. It requires a dedicated
  empty candidate root, exact project/OutJob/container bindings, declared source
  and library hashes, a qualified plan hash, a unique exact expected path set
  and an exhaustive product assignment. Native results are structurally checked
  for Gerber/X2, ODB++, drill, IPC-356, pick/place, testpoint, BOM, PDF,
  assembly and generation-report families, then recorded in a content-addressed
  ledger. Missing, stale, duplicate, unexpected, escaping, reparse-point or
  zero-byte files fail closed, except an `expected_paths` entry given as
  `{"path": ..., "allow_empty": true}` (for example a macro `APR_LIB` Altium
  writes empty): that file is recorded in the ledger with `"declared_empty":
  true`, and the verifier accepts zero bytes only with that flag. A failed
  `release.run` closes every document the job opened (only a successful run keeps
  them warm, like `outjob.run`). Publication ends at the local hash-bound folder.
  Native generation is a temporary transaction: the provider preserves the
  owning OutJob variant scope/name and restores the exact authored compound-file
  bytes after Altium has emitted and validated the artifacts. A post-release
  forced pull must reproduce the pre-release manifest hash. The standalone
  `outputs-digest --medium <exact-name>` command scopes freshness to the selected
  container; enabled generators in other containers are `out-of-scope`, never
  falsely reported as missing. Altium emits one release ledger for the selected
  native container, so every enabled member of that container binds to that
  hash-qualified ledger.

  `design.variant.pull` is the promoted mirror-first project-variant authority.
  It requires saved project and source documents, compiles through Altium, then
  correlates native variant/component-variation records to compiled components
  by source UID or full compiled component UID. A hierarchical `UniqueIdPath`
  is deliberately not component identity because every component on one sheet
  can share it. Fitted, DNP, alternate-part, parameter-override, native flag and
  alternate-library-link state is retained in strict IR-v2 resources with an
  explicit loss report. Invalid alternatives, ambiguous designators, missing
  stable IDs and unknown variation kinds make the bundle observe-only.
  A canonical `dependency-set` resource retains every compiled logical SchDoc
  hash, including source sheets with no varied component, so a cache hit cannot
  hide reannotation or a newly ambiguous designator on an otherwise-unvaried
  sheet.
  `design.variant.query` verifies the whole bundle and returns per-variant DNP,
  alternate, parameter and explicitly-fitted sets without touching Altium. A
  project-file plus complete logical-source hash hit recursively verifies and reuses
  the observed bundle without entering the Altium object model. Shared .NET,
  standalone .NET and independent Python projections must agree on the manifest
  and query hashes.

  Altium's project-variant object has a misleading naming surface:
  `DM_Name` is the repeated internal object label (`Variant`), while
  `DM_Description` is the user-visible/selectable build-variant name. The
  provider therefore maps `DM_Description` to `spec.name`, retains `DM_Name`
  losslessly as `altium.properties.internal_name`, and rejects a non-null
  second `spec.description` because no second native field exists. OutJob and
  BOM variant selection use the same semantic-name mapping. Distinct variants
  may legitimately share the internal label without becoming ambiguous.

  `design.variant.plan` is Altium-free and emits only managed variant and
  component-variation changes. Every operation is electrical-risk and requires
  an exact tuple binding address, before hash and after hash. The independent
  Python planner must reproduce the native/shared-.NET plan hash.
  `design.variant.apply` verifies that plan, approval ledger, provider/policy,
  native project hash and all logical SchDoc hashes before mutation. It uses one
  serial native update scope, saves, closes, reopens, compiles, re-pulls, and
  requires an empty second plan. A first-setter fault restores the project file
  byte-for-byte and re-publishes the restored observed bundle. Source SchDocs
  are never mutated. Apply keeps the project's current variant: it records the
  current variant (`null` = [No Variations]) and every variant's WasSelected
  flag before the writes and restores them afterwards (also on a failure); a
  variant the apply created ends unselected. After reopen the current variant
  must be the recorded one, else the apply rolls back with 422
  `VARIANT_CURRENT_NOT_RESTORED`; the receipt quotes `current_variant_before`
  and `current_variant_after` (unique IDs). So an applied variant that was not
  current stays deletable with `design.variant.delete`.

  Native-save files: apply snapshots the project folder (every top-level file
  except the project, plus `History\*.Zip`; its own journal, receipt, backup
  and applied snapshot are ignored) before the writes and compares it after the
  re-pull. The native save may create or change `<stem>.PrjPCBStructure` (rule
  `native-save-project-structure`) and may create new `History\*.Zip` files
  (rule `native-save-history-zip`); both are listed in the receipt's
  `native_save_files` as `{path, sha256, rule, change}` (folder-relative `/`
  paths). Any other created, changed or removed file (also a rewritten existing
  History zip) rolls the apply back with 422 `VARIANT_APPLY_UNRELATED_FILE_CHANGE`
  (`changed`, `created`, `removed`).

  Rollback returns the native-save files to the pre-op snapshot: the snapshot
  keeps the bytes of an existing `<stem>.PrjPCBStructure`, a changed one is
  restored from them, a created one and new History zips are deleted; the
  journal records `native_save_rollback` (`restored`, `deleted`,
  `unrelated_clean`). Unrelated changes are never touched by rollback. If an
  allowed native-save file is still not back to the pre snapshot, the result is
  500 `VARIANT_ROLLBACK_FAILED`.

  Round-trip reserialisation (VARIANT-ROUNDTRIP-RESERIALIZE, accepted): the
  native save rewrites the whole `.PrjPcb`, so `native_sha256_after` differs
  from `native_sha256_before` by more than the variant sections (key order,
  defaults Altium writes back). This is expected; correctness is the empty
  second plan and the census/readback, not a byte diff limited to the variants.

  To build the desired bundle, pull the project (`design.variant.pull`) and run
  `python -m etch_for_altium.variant_edit --observed <pulled dir> --edit edit.json
  --output <new dir>`. The edit names the variant (`variant`, the semantic name),
  optional variant `parameters`, `not_fitted` and `fitted` designator lists and
  `parameter_variations` (designator -> parameter map), and `alternates`
  (designator -> the alternate's library reference). An alternate's library link
  (library, library reference, footprint) is copied from a component in the pull
  that already uses that library reference; a reference no component uses, or
  one whose users disagree on library or footprint, is refused. Altium stores an
  alternate as the linked part's Comment next to a full-path library link, so each
  alternate also needs a `library.inspect` (`include_primitives: true`) output of
  its library passed as `--library <file>` (repeatable): the link is written by
  that full path (`identifier_kind` 3) and the alternate is named by the part's
  Comment, which is also written as the variation's varied `Comment` parameter (Altium
  stores both; an alternate without the varied Comment reads back with an empty name);
  without the inspect, or with no literal Comment, the edit is refused. After apply the
  repeat plan checks that the variation's alternate link reads back valid with
  that library reference (the link's display and validity are Altium-derived; the
  component's own library reference stays the base part). A missing variant is
  created with a unique ID derived from its name (or `unique_id`) and the
  internal label `Variant` (or `internal_name`). Only the named variant and
  variations become `ownership: managed`; every other row stays as observed. An
  unknown or ambiguous designator, an observe-only pull and a non-empty output
  directory are refused. The output is what a pull after apply reads back, so a
  repeat plan is empty.

  The approval ledger only reproduces the approved plan; it is no approval on
  its own. Apply needs a sealed, single-use approval of that exact plan, made
  by a person with `etch release approve`. Flow: `design.variant.plan` with
  `approval_ledger_path` and `approval_subject_path` writes the approved plan
  and its approval subject (`org.etch.variant-approval-subject`, a projection
  of the plan stamped for the shared approval contract; the CLI command
  `variant-approval-subject --plan <plan> --output <subject>` makes the same
  file). Run `plan.review` and `plan.approve` (tier `top`) on the subject, then
  call `design.variant.apply` with `approval_path` and
  `attribution_ledger_path` as well (the plan hash goes in `if_hash`; the old
  name `expected_plan_hash` warns `PARAM_DEPRECATED`). Apply rebuilds the subject from the
  re-verified plan and checks the seal, the pinned assertion and single use
  before any lock, backup or document open. Without `approval_path` it refuses
  403 `APPROVAL_DECISION_UNSEALED` ("re-approve with this version"); the other
  sealed-approval codes are those of every attributed apply.

  Bad approval inputs refuse typed, before any native step, with the same
  mapping as `design.variant.delete`. A missing or unreadable plan, approval
  request or ledger file gives 409 `VARIANT_APPROVAL_INVALID` with details
  `{path}`. A wrong schema, failed content hash, ledger not bound to the
  freshly reproduced request (`request_hash`/`request_plan_hash`), missing
  `approved_by`, non-array `approvals` or tampered approval tuple gives 409
  `VARIANT_APPROVAL_INVALID` with the core message. Wrong-typed fields count
  as absent, never as a JSON type error. Apply additionally refuses a saved
  request that is not the exact freshly reproduced one with
  `VARIANT_APPROVAL_REQUEST_STALE`, and a saved/fresh/expected plan mismatch
  with `VARIANT_PLAN_STALE`. `design.variant.plan` reads only the optional
  ledger. Bundle problems (missing manifest `VARIANT_INPUT_NOT_FOUND`) are
  outside this mapping.

  The remaining legacy raw actions stay seed/canary surfaces. `outjob.run` is
  promoted for generated artifacts but is not a saved-state writer;
  `design.outjob.*` remains the sole OutJob state authority. `variant.apply`
  and the variant-update route through `bom.apply` remain legacy seed-only
  surfaces; managed variant mutation uses `design.variant.plan/apply`. The old
  apparent name-persistence defect was the `DM_Name`/`DM_Description` semantic
  mismatch described above, not serializer loss.
  `design.draftsman.pull` is the promoted Draftsman mirror. It performs one
  serial pass over the saved PCBDwf object model, inventories the document,
  pages, item families and every encountered public property, and emits strict
  IR-v2 resources with stable page/item addresses and an explicit loss report.
  Unknown or unreadable properties block management; native-generated and
  relationship properties are retained with an addressed disposition instead
  of being silently dropped. An unchanged native hash plus matching provider
  and policy hashes recursively verifies and reuses the cached bundle without
  touching Altium. Shared .NET and independent Python projection must produce
  the same manifest hash.

  `design.workspace.pull/query/plan/apply` are the promoted `.DsnWrk`
  authority. Canonical state is limited to the saved workspace settings,
  ordered member-project paths and the recursively verified member/document
  hashes. Editor tabs, focused documents, Free Documents and the process-local
  current-workspace filename are runtime state and are excluded. Native export
  may serialize member paths relative to the workspace; pull resolves both the
  resource field and the namespaced Altium envelope to the same absolute
  project identity before hashing.

  Workspace plan is Altium-free and hash-binds desired, observed, provider,
  policy and native state; shared .NET, standalone .NET and independent Python
  must reproduce the same plan hash. Apply uses the live `IWSM_Workspace`
  object without a focused document: it exports a byte-verified operator
  workspace backup, imports staged desired state, exports the candidate,
  restores the operator workspace, reimports the candidate for native reopen
  validation, restores the operator workspace again, force-pulls and requires
  an empty second plan. Target rollback is byte-exact for both create and
  update, and member project bytes must remain unchanged. Restoring the prior
  visible document is a post-transaction operator courtesy, never a
  state-critical dependency. The isolated `IWorkspaceDocumentFactory` path is
  intentionally not used: disposing that temporary native workspace document
  terminated the X2 process during the canary.

  `design.draftsman.query` verifies the bundle without Altium, summarizes page
  and native item-family counts, and selects capture requests only when the
  page or one of its item resource hashes changed. `design.draftsman.capture`
  resolves that stable page address back to the exact native page object,
  assigns and reads back `CurrentPage`, then invokes the established native
  document renderer. Screen focus is not page identity and is never consulted.
  `design.draftsman.initialize` creates a candidate PCBDwf from an explicit
  native template, binds it to an exact PCB/project, then requires zero-loss
  pull and native PDF readback. `design.draftsman.plan/apply` provide the
  hash-bound low-tier write ratchet: provider/policy/native guards, a durable
  backup journal, serial native setters, safe-save/reopen/pull, empty second
  plan and source-PCB no-churn proof. Item creation reserves the next native ID
  and clones an observed same-family native item; it never invents hidden
  Draftsman state. Typed scalar and structured-envelope leaf settings are
  applied through the runtime property model, while contradictory native view
  aliases fail planning. A live PcbDrawing editor model is an explicit
  preflight requirement and is established before backup/journal/mutation;
  there are no UI clicks in the state path.

  Drill documentation is promoted as typed intent, not as generic property
  guessing. Drill tables round-trip pad/via and plating scope, stable regular
  layer-pair selection and ordered column visibility, position, sorting,
  alignment and width. Board drill views round-trip side and stable
  regular/backdrill span identity; layer-stack legends bind to the native stack
  identity and drill-pair display. Native WPF `Point`, `Size` and table-column
  `Width` values are 96-DPI device-independent pixels and are canonically
  converted to nanometres in both native .NET and independent Python.
  Generated drill rows, hole counts and graphics remain observed evidence:
  the provider reads them through native board-data/filter/grouping APIs but
  never places them in desired state. Managed plans suppress the corresponding
  raw-property aliases so one typed intent has one write authority.

  `design.draftsman.drawing.plan/apply` manage whole drawings from a small spec
  (`org.etch.draftsman-drawing` 1.0.0: pages of items with `kind` assembly-view,
  fabrication-view, component-view, bom, note, drill-table, drill-view,
  layer-stack-legend, transmission-line-table, wiring-list, connection-table,
  table, center-mark, datum-feature, surface-finish, callout or fcf, and optional
  `side`, `at_mm`, `size_mm`; for a note `lines` and `width_mm` (Altium numbers
  note lines itself); for a component-view the required `designator`; for a
  datum-feature its `label` and for a surface-finish its first requirement as
  `label`). transmission-line-table, wiring-list and connection-table are bound
  to the source board through their public (document, board) constructors;
  `table` is Altium's generic table (public (document) constructor, no board
  needed). A `table` requires `rows` (1..64 rows of the same 1..32 cells, each
  a string of up to 256 characters; `rows` is refused on every other kind):
  apply writes them as Altium table cells and readback reports them; Altium
  sizes the table from its cells, so `size_mm` is refused for a table. A
  transmission-line-table lists the bound board's layer-stack impedance
  profiles: apply refuses it and rolls back with 422
  `DRAFTSMAN_TRANSMISSION_LINES_NONE` when the board has none (it would place an
  empty 0 x 0 item), and with 422 `DRAFTSMAN_BOARD_DATA_UNAVAILABLE` when the
  board update left no layer-stack data. None of the four takes a `side`. The annotation kinds (center-mark, datum-feature, surface-finish) are
  placed by page-point anchors: `at_mm` is the target anchor; Altium sizes them,
  so `size_mm` is refused. A `callout` (`target_mm` the leader's arrow point,
  `at_mm` the tag point, `text` 1..256 characters, all required) is Altium's
  callout with one custom-text target anchor; Altium stores the tag as the
  leader offset from the target, so a plan that moves `target_mm` re-sends
  `at_mm`. An `fcf` (feature control frame: `target_mm`, `at_mm` the frame
  point, `rows` 1..8 of `{symbol, tolerance, datum1?, datum2?, datum3?}`; symbol
  one of straightness, flatness, circularity, cylindricity, profile-of-a-line,
  profile-of-a-surface, angularity, perpendicularity, parallelism, position,
  concentricity, symmetry, circular-runout, total-runout; tolerance 1..32
  characters, datums up to 8, default "") stores the frame as `FrameShift` from
  the target; `text` and fcf-style `rows` are refused on every other kind.
  The planner refuses realistic-view, projection-view,
  wiring-list and connection-table
  (`DRAFTSMAN_VIEW_KIND_UNSUPPORTED`: a placed realistic view makes Altium report
  an error after the save, a projection view's projection is not computed so the
  drawing does not save; a placed wiring-list or connection-table makes Altium
  raise a blocking Error dialog when the drawing updates from the board, live
  Altium 26.12); existing items of these kinds are still read back.
  section-view, detail-view and region-view are refused with the same code: Altium's
  public API offers no constructor that binds them to the board. A new
  fabrication-view starts on the top layer, as Altium's own placement does, so it
  draws the top copper and not only the board outline.
  A linear-dimension (`start_mm`, `end_mm`, optional `at_mm` for the text) is
  snapped to board geometry: apply anchors each end to the closest point snap of a
  board view on the same sheet (outline vertex, pad or hole centre) within 0.5 mm,
  so Altium renders and exports it; with no such point apply fails with 422
  `DRAFTSMAN_ANCHOR_NOT_FOUND` (details: `item`, `field`, `at_mm`, `nearest_mm`,
  the closest point snap anywhere on the sheet). The plan compares the ends within
  the same 0.5 mm, so a snapped dimension converges. `at_mm` is the sheet point the
  dimension line passes through (the text sits on the line, centred on `at_mm`'s x for
  a horizontal dimension); Altium stores it relative to the end anchor, so a plan that
  moves an end also re-sends `at_mm`. An ordinate-dimension (`origin_mm`,
  `points_mm` with 1-64 distinct points other than the origin, optional `at_mm`) is
  snapped the same way (fields `origin_mm`, `points_mm[k]` in the 422 details); its
  values are measured along the zero line, which runs from the origin towards `at_mm`
  (a 0, 45 or 90 degree direction; default along +x); `at_mm` is read back as
  origin + direction x zero-line length, and a plan that moves the origin re-sends it.
  Live on 26.12.2.9: plan,
  apply and an empty second plan for assembly-view, component-view, note,
  center-mark, datum-feature, surface-finish, linear-dimension, ordinate-dimension and
  radial-dimension (`target_mm` on an arc or circle edge, `at_mm`, `value` radius | diameter).
  A radial target snaps only to arcs of board primitives (outline corners, cutouts, holes,
  round pads); arcs drawn by component outline graphics in an assembly view are not snap
  points, so a target on them fails with `DRAFTSMAN_ANCHOR_NOT_FOUND`.
  An angular-dimension (`line1_mm`, `line2_mm`, `at_mm`, all required) snaps each line
  point to the closest straight board-view edge within 0.5 mm (fields `line1_mm`,
  `line2_mm` in the 422 details); the readback keeps the requested points, so the plan
  compares them within the same 0.5 mm. It measures the sector between the two lines
  that holds `at_mm`, with its arc through `at_mm` around the lines' intersection;
  Altium keeps `at_mm` relative to that intersection, so a plan that moves a line
  re-sends it, and parallel lines fail with 422 `DRAFTSMAN_ANGULAR_LINES_PARALLEL`.
  Altium chooses the arrow layout (automatic): when the text and both arrows do not fit
  on the arc, the arrows sit outside the sector. Live on 26.12.2.9 for two board-outline
  edges (plan, apply, empty second plan, PDF value text at `at_mm`).
  Section, detail and region views, callouts, diametral
  dimensions and transmission-line/connection tables are not offered: they have
  no public constructor or need a snap to board geometry. Items are matched by page,
  kind and occurrence; items the spec does not name stay. Removal is explicit only: a page's
  `remove` list names items by their readback `id` and `kind` (1..256, distinct),
  and the spec then carries `if_hash`, the drawing's `native_sha256` as the plan
  reports it (`sha256:` + 64 lower-case hex; required with `remove` and refused
  without it). The plan lists them as `remove_item` operations ahead of adds and
  updates and counts them in `summary.removes`; a removed item no longer takes
  part in kind/occurrence matching. A stale `if_hash`
  (409 `DRAFTSMAN_DRAWING_IF_HASH_STALE`), an id the page does not have (409
  `DRAFTSMAN_ITEM_NOT_FOUND`) or another kind (409
  `DRAFTSMAN_REMOVE_KIND_MISMATCH`) refuses the whole plan, so nothing is
  applied. Apply removes through the page's native `Items` collection and
  re-checks id and kind against the open document; template title-block items
  are never removable. The apply's second plan checks the spec without its
  `remove` lists and `if_hash` (the removed ids are gone and the hash moved);
  the same remove list sent again is refused as stale. Only typed calls to the
  metadata-public Draftsman model are used: the server document's own editor view
  (`MainServerDocumentEditorView.UI`, shown without focus when it has no view yet),
  the public item constructors, `Pages`/`Items`/`CurrentPage`, `SourceDocumentName`
  and `IDrawingDocumentActions.UpdateBoard`. A missing document is created through
  `OpenNewDocument(PcbDrawing)` and added to the project. A constructed item gets
  the style state Altium's own placement gives it and the constructors leave
  unset: the document scale, solid black line styles from the document's
  thinnest line preset (board shape, component and simplified-drawing lines),
  default component display settings from the document font, a note width, and,
  once UpdateBoard has measured the board, a view frame of the board side it
  shows. Without them the board views raise Altium error dialogs. Added
  sheets come from Altium's own Add Sheet (`IDrawingDocumentActions.AddPage`,
  which sizes the sheet: A4 landscape, 297 x 210 mm, on 26.12) rather than a
  bare page object, so generated tables (bom, drill-table, layer-stack-legend)
  may go on any sheet (live 26.12: all three on sheet 2 keep their positions
  and export without a dialog). On a bare page object Altium had raised an
  error dialog and the table lost its position.
  A page may name `sheet_template`, the absolute path of a Draftsman sheet
  template (`*.DwsDot`) on the Altium host: apply runs the sheet Properties
  panel's sequence through Altium's Draftsman services (sheet properties from
  the template, then its title block items and parameters) as op
  `set_sheet_template`; the readback reports per page `sheet_template`,
  `sheet_size_mm` and `template_items` (template items are not managed items).
  The plan reply carries `plan_hash` (the value apply takes as
  `expected_plan_hash`; equal to `content_hash`, which stays). Apply is hash-bound,
  journaled, saves, closes, reopens, reads back and needs an empty second plan;
  any failure restores the file bytes (a created document is removed from the
  project and deleted). The applied operations (in the result and the receipt)
  list the public properties of each new item that were still unset.
  `design.draftsman.drawing.export` writes every sheet of a saved drawing to one
  PDF through the typed `IDrawingDocumentActions.ExportDocumentToPdfSilent` (no
  dialog, no OutJob); the drawing bytes must stay unchanged and a document or
  bound PCB the export opened is closed again. A drawing the export opened is
  first refreshed from its board (`UpdateBoard`, in memory; closed unsaved), so
  the drawing's project must be open (else 409 `DRAFTSMAN_BOARD_PROJECT_NOT_OPEN`);
  without the refresh, board views are exported empty. A linear dimension
  between free sheet points is refused before anything is written (422
  `DRAFTSMAN_EXPORT_UNANCHORED_DIMENSION`); any other failure is 422
  `DRAFTSMAN_EXPORT_FAILED` with `phase`, `exception` and the top of the stack
  (`at`), and no PDF is kept. The route compiles only when the
  Draftsman extension assembly is found (next to the reference System folder,
  else the installed Altium's extension); otherwise the actions answer 501
  `DRAFTSMAN_TYPED_ROUTE_NOT_IN_BUILD`. Known gaps (Altium 26.12): a new
  fabrication view shows the board outline only (no layer is selected), the
  drill table's Plated column shows Altium's untranslated Yes/No literals, and a
  component-view converges but is empty in the exported PDF.

  The legacy `draftsman.inspect`, `draftsman.initialize`, `draftsman.apply` and
  `draftsman.export_pdf` actions remain seed-only/canary surfaces and are not
  managed state authority. `workspace.inspect` is runtime diagnostics and
  must not be treated as file-backed `.DsnWrk` state.

  Saved Draftsman and workspace documents participate in the same background
  save-edge pipeline as the other managed document kinds. The native callback
  classifies and enqueues only; the debounced serial worker performs
  `design.draftsman.pull` or `design.workspace.pull`, verifies that the source
  hash still matches, and publishes a freshness receipt without requiring a
  panel, dashboard, focused editor or UI automation. A missing Draftsman
  relationship identity is an addressed loss blocker, not a failed job or an
  invented value.

  `plan.review`, `plan.approve` and `plan.reject` are document-agnostic headless lifecycle
  actions. Review verifies the canonical plan hash and writes a BOM-free,
  hash-bound sidecar containing the exact operations, blockers and summary.
  Approval verifies the plan/review binding and writes a shared-.NET canonical
  `org.etch.approval-decision` tuple inside the approval sidecar. The tuple
  binds principal identity and kind, channel, decision mode/time, exact plan,
  policy and provider hashes, tier, the plugin-pinned principal-assertion hash
  and optional authorizing-directive reference.
  Operator principals use `operator-directed` mode and may approve every tier;
  LLM principals use `autonomous` mode and may approve LOW only. Top tier always
  requires an authorizing directive reference. Unknown principal kinds,
  channels, modes, tiers, stale plans and missing policy/provider bindings fail
  closed. Each CLI, MCP, dashboard, panel and agent channel uses a canonical
  `org.etch.approval-principal-assertion` whose content hash is pinned in
  `server.json`; callers cannot supply identity, kind, mode or channel labels.
  The plan's derived required tier must equal the decision tier, so downgrade
  and relabel attempts fail before mutation.

  Only the plugin mints approvals. `plan.approve` copies the verified assertion
  into the sidecar (`principal_assertion`) and seals the decision with an
  HMAC-SHA256 under a host-only key (`decision_mac`, `hmac-sha256:<hex>`). The
  key lives in `approval-decision.key` in the plugin instance folder (SYSTEM,
  Administrators and the runtime user only), is not the client HMAC secret and
  never leaves the host. Every attributed apply checks the seal in constant
  time, then checks that the decision's principal identity, kind, channel,
  mode and tier match the embedded assertion, which must still be pinned:
  403 `APPROVAL_DECISION_UNSEALED` (no seal: made before sealing or not by the
  plugin; re-approve with this version), 403 `APPROVAL_DECISION_MAC_INVALID`
  (edited, forged or made on another host), 403 `APPROVAL_PRINCIPAL_MISMATCH`,
  403 `PRINCIPAL_TIER_NOT_ALLOWLISTED`, 403 `PRINCIPAL_ASSERTION_REVOKED`.
  This guards against mistakes and against prompt injection through MCP; it
  does not stop a local user or agent with a shell on the runtime account, who
  can run `etch release approve` or read the key. The standalone .NET CLI
  emits/verifies the same tuple, while the
  independent Python cross-check reproduces its canonical hash without sharing
  implementation code.

  Managed library, PcbDoc, OutJob, Draftsman and workspace applies require the
  exact approval sidecar plus an append-only approval-consumption ledger. A
  decision hash is single-use: the plugin decides replay against its own
  ledger (`approval-ledger\<decision hash>.json` in the instance folder,
  created atomically when the apply commits), so a fresh
  `attribution_ledger_path` does not reset it (409 `APPROVAL_REPLAYED`). The
  caller-named ledger is still written as the caller's audit copy. Successful apply receipts embed the complete
  verified decision and assertion lineage; `plan.attribution.query`, CLI
  `attribution` and MCP `etch_attribution` answer who decided, through which
  channel/directive and against which plan/policy/provider hashes without
  touching the Altium object model. Stale, revoked, replayed, spoofed or
  tier-mismatched decisions fail closed before native mutation. A missing,
  unreadable, corrupt or non-object approval, ledger, plan, review or assertion
  file refuses as 409 `APPROVAL_INPUT_INVALID` before any lock, backup,
  document open or UI; see "Approval-input refusals" below.

  The actions
  are exposed as the typed CLI commands `review-plan`, `approve` and `reject` and as MCP
  tools, and never enter the Altium object model. A caller supplies the
  channel-authenticated principal assertion; the shared contract never treats
  an arbitrary display label as authentication.

  `design.workspace.pull/query` are the promoted file-backed `.DsnWrk`
  authority. Pull parses the saved native `ProjectGroup` serialization into a
  strict workspace resource plus path-identified ordered member resources,
  retaining every encountered file-backed setting in the Altium envelope. It
  fails closed through the loss report for malformed records, unsupported
  versions, duplicate sections/keys/members/order, missing projects and
  machine-local preference references. Relative member paths resolve only
  against the workspace file directory. A native-hash/provider/policy match
  recursively verifies and reuses the cached bundle without entering Altium.
  Query verifies the bundle, then returns each ordered project hash and every
  project-declared document hash and presence status. Focused project,
  focused document, editor tabs, Free Documents and other process state are
  explicitly excluded. Shared .NET and independent Python query hashes must
  agree. The native workspace-export probe used to obtain the candidate format
  was removed from the public API after the canary was created; it is not a
  managed state writer.
- `project.parameters.inspect/apply`: inspect and hash-bound mutate the native
  project variables resolved by schematic sheet templates and special strings.
- `pcb.grids.inspect/apply`: read or set millimetre/mil display units, standard
  snap/visible/track/via/component grids, and typed Cartesian or radial custom
  grids. The default unit is millimetres.
- `workspace.messages`: filtered and paged typed readback of the native Altium
  Messages manager, including parsed severity, raw source/document/callback
  data, parsed callback parameters and maximum error level. Every job envelope
  also contains bounded native before/after samples, a multiset delta,
  current/new error and warning counts, panel-reset detection and
  `requires_attention`; an action author cannot accidentally omit
  Messages-panel diagnostics. When messages changed during the job (added,
  removed, a panel reset or new errors) and the captured rows exceed the inline
  limits, the complete captured rows are written atomically to a SHA-256-addressed
  job artifact under the managed service data directory. This prevents a large
  compiler report from being duplicated into every polling response. Each
  before/after snapshot carries `capture`: `full`, `reused` (count, maximum error
  level and probe rows unchanged: the previous read is returned), `appended` (only
  the new rows were read) or `skipped`. The incremental reads return exactly what a
  full read returns and fall back to a full read on any doubt; `outjob.run`,
  `release.run` and `library.package.compile` (judged by their Messages errors)
  always read the whole panel. The host-only actions `system.worker.status`,
  `system.worker.reload` and `sync.mutation_guard.probe` never call Altium, so their
  snapshots are `skipped` (the last snapshot read) with an empty delta.
- `workspace.messages.clear`: clears obsolete Messages-panel rows through the
  typed native manager and immediately verifies that the native count is zero.
  Clear is explicit and mutating; it is used at canary boundaries, never to hide
  a job's newly generated diagnostics.
- `diagnostic.resolve`: parses native Messages callback identities and resolves
  them against live `ISch_*`/`IPCB_*` objects. It returns exact UniqueIDs for
  focused native rendering without replaying a cross-probe UI callback.
- `design.cross_probe.inspect`: verifies a saved `design.sync.check` artifact
  and all project/PCB/schematic source hashes, recompiles the candidate, then
  resolves one stable difference ID to exact live schematic and PCB objects.
  Resolution uses only typed native identities (`GetObject1`/`GetObject2`,
  compiled UniqueID, component designator, terminal and net); process-local
  pointers, descriptor tokenization, coordinates and fuzzy matching are never
  fallbacks. Zero or multiple exact matches are structured fail-closed results.
  Optional native captures select the resolved UniqueIDs and are ancillary to
  the semantic result. Source hashes are verified again after capture, making
  the action byte-preserving and inspect-only. CLI: `etch cross-probe`; MCP:
  `etch_cross_probe`; the Operations Cross-probe view reads the same portable,
  hash-bound artifact.
- `design.swap_optimizer.probe`: a read-only, provider-bound capability probe
  for Altium's native automatic net/pin optimizer. It hashes the installed
  `PinSwapper` module, dialog resource, command manifest and PCB launcher
  manifest; reads the native server command registry; and inventories loaded
  public managed API metadata. It never invokes the optimizer. On the accepted
  provider the only automatic path is the zero-parameter
  `PinSwapper:RunAutoPinSwapper` editor command backed by a dialog resource;
  no typed non-modal proposal surface exists. The action therefore returns
  `blocked-native-modal`, leaves apply unavailable, proves candidate bytes
  unchanged, and emits an unapproved operator-review proposal for a future
  exact dialog-fingerprint discovery run. CLI: `etch swap-optimize-probe`; <!-- etch-cli:skip (internal lab verb, not in the public CLI) -->
  MCP: `etch_swap_optimize_probe`.
- `design.swap_optimizer.run`: an operator-approved, candidate-only rollback
  probe for the installed zero-parameter native optimizer. It snapshots the
  complete project pair, invokes `PinSwapper:RunAutoPinSwapper`, handles only
  the exact action-gated results acknowledgement, and restores every source
  byte before returning. On the accepted fingerprint it returns
  `fingerprint-walled`: native scope, a complete proposed swap set, and exact
  pad ownership pairing are not readable, so ratification is never offered.
  `verification_level` is always
  `compiled-netlist+sync+empty-second-plan+drc; pad-level-ownership-pairing-unavailable`.
  Unknown dialogs hard-stop; component-set and net-class scopes fail before
  invocation rather than being inferred from selection state.
  When a component is eligible, Altium first asks "Confirm Iterative
  Optimizer?"; the action answers it from `iterative` (bool, default `false`:
  No, a single optimizer pass with bounded runtime; `true`: Yes, iterative
  passes). Journal, receipt and result record `iterative_confirm`
  (`requested`, `asked`, `answer`; the buttons, and the Results OK, are
  pressed by UI Automation Invoke, so `answer` is the button's accessibility
  name, `No` or `Yes`; `asked` is true whenever the modal was matched, also on
  a failed attempt). Any other modal, or this one with a changed
  fingerprint, still hard-stops. Journal and receipt also carry
  `governed_dialogs`: one entry per declared dialog the run met
  (`identity_alias`, `dialog_class`, declared `dialog_title`,
  `fingerprint_sha256`, `status`, `completed_utc`, `invoked_control`), so the
  pressed button (for example `OK` on "Results From Net/Pin Optimization") is
  quotable.
- `design.pin_swap_option.set`: sets the PCB component's native
  `EnablePinSwapping` on disposable candidates and, with `pad_swap_ids`
  (`[{designator, pad, swap_id_pad?, swap_id_part?}]`), the per-pad swap IDs
  through `IPCB_Pad.SetState_SwapID_Pad` / `SetState_SwapID_Part` in the same
  native PreProcess/PostProcess transaction. Every requested pad is resolved
  first; a pad that does not exist refuses with `PCB_PAD_SWAP_PAD_NOT_FOUND`
  (duplicates of one pad name: `PCB_PAD_SWAP_PAD_AMBIGUOUS`) before any write.
  `plan_only: true` returns the per-pad from/to plan and writes nothing. After
  save the pads are read back (`PCB_PAD_SWAP_READBACK_FAILED` on drift) and the
  receipt lists `pad_swap_changes`. An omitted id keeps its value; an empty
  string clears it. This makes a candidate eligible for
  `design.swap_optimizer.run` without UI input.
- Daily write gate (per feature, version-agnostic): one build compiled against
  26.10.1.5 runs on 26.10, 26.12 and later. Enum members are looked up by name at
  run time, and the Altium surface probe (see "Altium surface probe" below) hides
  only the actions whose Altium API really changed: those answer 409
  `ALTIUM_SURFACE_INCOMPATIBLE` (reads and writes) before any lease. A write also
  needs a qualification record for its family on this exact Altium build (self test
  `etch upgrade check`, the signed maintainer list, or `etch upgrade qualify
  --manual`; INSTALL.md "After an Altium update"); without one it answers 409
  `ALTIUM_FAMILY_UNQUALIFIED`. The Altium build etch was compiled against is not
  qualified implicitly. Both replies carry `details.hint` (one line the CLI and MCP
  print verbatim), `details.altium_version` and `details.family`; every job in an
  unqualified family carries the same line as a warning. A build stamp that differs
  from the installed Altium no longer blocks writes (`UPGRADE_GATE_BUILD_STALE` is
  gone); a build without a stamp still does. `system.upgrade_gate.accept_canary`
  records the behavioral canary receipt; `status` reports the daily and release
  state; the release-level `upgrade-gate-run` and its fingerprint are unchanged.
- Client side of the per-family compatibility: `etch doctor` reads
  `GET /v1/altium-compat` (schema `org.etch.altium-probe`) for its `altium` row
  ("plugin too old for the compatibility check" when the route is missing).
  Qualification records (`org.etch.altium-qualification`, kinds `maintainer`,
  `selftest`, `manual`) live in `altium-qualification.json` beside the canary
  receipt (`<plugin config root>\upgrade-gate\`); one applies only when its
  `altium_version` and every `modules_sha256` entry match the running Altium.
  The CLI and MCP print the plugin's one-line hint for 409
  `ALTIUM_SURFACE_INCOMPATIBLE` and `ALTIUM_FAMILY_UNQUALIFIED`.
  Name-based reflection (~90 sites: native painters/SVG, ECO differences,
  Draftsman, multi-board, pad ownership, variant mirror) is invisible to the
  compiler and covered only by the canary and `etch selftest`.
- Altium enum values by name: etch never compiles an Altium enum number into the
  plugin or the worker. Every member is looked up by name in the running Altium
  (`AltiumEnum.Value<T>("member")`, `AltiumEnum.Is`, `AltiumEnum.NameOf`; each enum
  type is reflected once per process), so a renumbered enum keeps working. A member
  the running Altium lacks fails the job with 409 `ALTIUM_SURFACE_INCOMPATIBLE`,
  details `{reasons:[{k:"enum-name", type, name, why:"enum-member-missing"}]}`.
  Layer ranges (`eV6_TopLayer`..`eV6_BottomLayer`, mid layers, planes, mechanical
  layers) use the running values of their end members. The build rules ETCH001
  (direct Altium enum member) and ETCH002 (constant cast to an Altium enum) keep it
  that way (BUILDING.md).
- Altium enum values in files and responses carry the member name. Where etch writes
  an Altium enum number, the member name sits next to it: `layer_kind` beside
  `layer_id` (`PCB.TV6_Layer`, e.g. `"eV6_TopLayer"`) and `object_kind` beside
  `object_id` (`PCB.TObjectId` or `SCH.TObjectId`, e.g. `"eTrackObject"`); `null` when
  the number names no member. Affected outputs: the PcbDoc mirror snapshot (stackup
  rows, polygons, keepouts, via template stacks, unmapped-family blockers),
  `pcb.board_setup.inspect` stackup rows, PCB and schematic
  library primitive records, schematic state resources and blockers, copper regions,
  DRC violation rows. Readers prefer the name: a file written under one Altium
  numbering reads correctly under a renumbered Altium. The number is used only when
  an input has no name (files written before 1.8.0); a name the running Altium does
  not know fails with 422 `ALTIUM_KIND_UNKNOWN` (never a silent fallback to the
  number). Inputs: `pcb.stackup.apply` rows accept `layer_kind`; their `layer_id` is
  optional and deprecated (a row with neither is matched by `name` and position).
  Keepout specs name the layer by `layer_name` (the Altium UI name); their `layer_id`
  is optional, deprecated and ignored. Stored DRC rows given to `show` match by
  `object_kind`, else by `family`, else by `object_id`. The PcbDoc mirror IR keeps
  its shape: it names layers by `name`/`layer_name` and does not copy `layer_kind`.
- `system.upgrade_gate.fingerprint|status|run`: the fail-closed native-provider
  compatibility gate. The fingerprint covers exact bytes for the loaded host,
  hot-reloaded worker, every directly linked native SDK module, and the complete
  capability catalog. `run` verifies a generated exact baseline, exhaustive
  promoted-action/family membership, compact project compile, PCB traversal,
  PcbLib/SchLib readback, and byte preservation on a disposable candidate.
  It also requires a stamped behavioral-canary receipt bound to the same
  provider fingerprint. This semantic half covers the centralized interactive
  command policy, guarded component replication, schematic SVG scene/golden
  behavior, cold sync comparison, post-move pin framing, inter-stage compile
  state, render-cache cold hashes, typed RenderToDC bounds/retries, reserved
  storage keys, and the complete 18-case board-STEP/IPC-2581 pose matrix. The
  standalone `ProviderDataCli verify-behavioral-canary` command checks that receipt without
  Altium. Every mutating action calls the same dispatcher preflight before
  document leasing, writer serialization, or native setters; it passes on the
  daily policy above or on a passing run for this exact build, and otherwise
  returns `UPGRADE_GATE_*` and performs no mutation.
  The corresponding CLI commands are `upgrade-gate-fingerprint`,
  `upgrade-gate-status`, and `upgrade-gate-run`; MCP exposes the same three
  typed operations. The baseline is regenerated only from a reviewed native
  fingerprint and has no time-based acceptance.
- `system.process_policy.inspect`: read-only inspection of the centralized
  native-process exclusion policy. Optional probes exercise an exact process /
  action decision, reserved storage-key validation, or the post-registration
  schematic pin-frame invariant. The pin-frame probe is candidate-root-only:
  it opens a real SchDoc and SchLib, transiently registers a replicated library
  component, executes the production `MoveToXY` plus owner-bounds assertion,
  unregisters it, restores the document's modified state, and requires the
  SchDoc bytes to remain exact. It never persists candidate content. This is
  the native behavioral canary used by the upgrade gate, not a substitute for
  managed symbol apply.

### Apply/undo and swap-ownership decisions

- Managed etch applies deliberately do **not** enter Altium's editor undo
  history. Every apply is instead plan/hash bound, transaction-journaled,
  safe-save/read-back verified, drift checked, and byte-exactly restored on
  failure. Mixing automation history with an operator's interactive undo stack
  would make rollback authority ambiguous; this is a deliberate boundary, not
  a missing feature.
- The ownership-free swap authorization guard remains the accepted baseline on
  builds where typed pad ownership is unavailable. It authorizes only the
  exact board-wide pad/net set in the approved plan and rejects every unrelated
  delta. When a later provider exposes a usable typed owner, inspection adopts
  that owner automatically as strengthening evidence; absence of that field
  never weakens the existing exact-set guard.
- `project.options.pull|plan|apply`: Terraform-style management of the native
  project settings that determine compilation, comparison, ERC, connectivity,
  and ECO meaning. The state contains the complete comparator-option set,
  difference and modification enums, net-identifier scope, per-violation ERC
  severity table, full 17×17 connection matrix, pin-swap update method, output
  paths, class generation, and the other promoted Options-tab switches. Plans
  are family-granular and TOP-tier. Apply is candidate-only, uses only the
  changed families' typed native setters inside one project update, saves and re-pulls the native project,
  requires an empty second plan, and restores the original `.PrjPcb` bytes on
  any failure. `design.sync.check`, `pcb.eco.plan`/apply receipts, and
  `logical.connectivity.plan`/apply bind the resulting semantic hash, so a
  settings change invalidates work whose meaning it could alter.
  The plan hashes each changed family as its own sub-tree (the same qualified
  node hash for every family shape: tables, enums, nested objects), so a plan
  with any changed family is stable across key order. Apply refuses a project
  outside a `canaries` folder (`PROJECT_OPTIONS_CANDIDATE_REQUIRED`). Inside one it
  follows the candidate-target rule of `design.pcb.apply`: without `approval_path`
  it applies with no sealed approval (receipt `approval: "candidate-target"`, no
  attribution entry); a path with a reparse point on the way, or a supplied
  `approval_path`, needs the sealed, single-use decision bound to the plan hash.
- The Python visual-inspection layer can turn resolved diagnostics into an
  `agent-review-queue.json` that joins focused Altium canvases, semantic diffs,
  and explicit waivers. Every waiver requires a diagnostic ID, reviewer, and
  non-empty reason; ambiguous or unresolved findings remain evidence-blocked.
  The native Altium canary compiles a disposable project, resolves an exact
  Messages callback, captures and downloads its focused Altium canvas, binds a
  no-op semantic diff, and combines that ready item with a reasoned waiver.
- `schematic.topology.inspect`: captures native buses, bus entries, signal
  harnesses, harness connectors and entries, typed project harness definitions,
  compiled harness documents and compiled harness nets. Signal-harness type is
  read-only derived state in Altium, so the result retains `native_harness_type`
  and separately reports the effective type from the physically connected
  connector. Connector ports are resolved from the native body geometry.
- Harness Design documents (`*.WirDoc` wiring diagrams, `*.LdrDoc` layout
  drawings), typed schematic SDK only:
  - `harness.document.create` makes an empty document through Altium's own
    new-document route and can attach it to a project (hash-guarded, rollback).
    A wiring diagram attaches only to a `.PrjHar`: any other `project_path`
    is refused before any write with 422 `HARNESS_WIRING_PROJECT_UNSUPPORTED`
    (leave `project_path` out to keep it a free document).
    Re-creating a harness path that this Altium process already created (and
    that was deleted since) is refused before any native call with 409
    `ALTIUM_DOCUMENT_LIST_STALE`, `details.reason: "path_created_this_session"`:
    Altium keeps the old key until the instance restarts; use another path or
    restart the instance.
  - `harness.document.inspect` reads the sheet, object counts and `content`:
    connectors (harness components) with their pins (designator, name, electrical
    end, connected wire ids), wires (vertices, label, primary colour name, the
    pin ids Altium connected each end to, cables and inline splices), and the
    other harness objects (splices, cables, bundles with length, layout
    connection points, each with `wiring_origin` when Altium records one).
    Objects are dispatched on Altium's object id; a .NET type test across object
    kinds raises "Interface not supported" inside Altium on 26.12.
  - `harness.wiring.apply` writes wiring diagram content: `connectors`
    (`id`, `designator`, `at_internal` [x, y] of the body edge the pins leave
    from, `side` left|right, optional `pitch_internal` (default 100 mil),
    `comment`, `pins` [{`designator`, `name`}]) and `wires` (`id`,
    `from`/`to` as `<connector id>.<pin designator>`, optional `color_name`
    from Altium's wire colour names such as `Red`, optional `designator`).
    Objects are created with `SchObjectFactory` (`eHarnessComponent`,
    `eHarnessPin`, `eHarnessWire`) and registered on the sheet; each wire runs
    pin end to pin end (one bend column when the rows differ). The call is
    bound to `expected_sha256`, keeps a backup and rolls back on failure. It is
    idempotent by the stable ids: content that already reads back as requested
    (including text positions) returns `unchanged` without saving; otherwise
    the managed objects are replaced. After save, close and reopen, the readback
    must show every wire end connected (by Altium) to the requested pins. Before
    reading wire ends and pin wire lists the readback runs the document's
    `DM_ScrapCompile` (and the owning project's `DM_Compile` when that fills no
    wire end); file bytes and the modified flag stay unchanged, and
    `readback.connectivity_compile` reports what each compile filled (a
    diagnostic). Supported homes: Altium's harness engine connects wire ends
    only in a WirDoc that belongs to a `.PrjHar` harness project or is a free
    document (Free Documents); in a `.PrjPcb` or other project they stay
    unconnected. The apply therefore refuses, before any write, a WirDoc that
    an open non-`.PrjHar` project holds: 422 `HARNESS_WIRING_PROJECT_UNSUPPORTED`
    (`details.project_path`, `details.supported`). Reason: Altium builds the
    harness model a wire end connects through only for a document loaded in a
    `.PrjHar` or in Free Documents (Har.Core `HarnessChangesWatcher`), so a
    `.PrjPcb` has no native route. A WirDoc that an open `.PrjHar` owns is the
    normal case and is supported: open the project with
    `workspace.open_project`, then plan, apply and read back (live
    HARNESS-PRJ1: connected ends survive close and reopen of the project). A
    WirDoc in no open project is opened as a free document.
  - `etch_for_altium.harness_wiring.plan_from_harnesses` builds the
    `harness.wiring.apply` parameters for two boards from `harness.inspect`
    definitions or from the sheets' harness connectors (`schematic.inspect`
    with `include_primitives`): one connector per board and harness id, one
    pin per entry, one wire per entry both boards carry.
  - `render.document` renders WirDoc and LdrDoc sheets like a SchDoc (2D,
    vector sheet export when available).
  - Not covered: layout drawing content. Bundles, connection points and
    lengths are read back, but the SDK exposes no setter that creates them
    from a wiring diagram, and a layout drawing next to a wiring diagram in a
    board project stays empty. Cables, splices, twists and shields are read
    only.
- `project.snapshot` / `project.semantic_diff`: persist deterministic native
  project, document, compiled connectivity, variant, harness, parameter and
  Messages state, then report stable-ID changes to buses, entries, connectors,
  connector entries and signal harnesses independently from compiled net/pin
  impact. Ordering and timestamps cannot create false changes.
- `design.snippet.inspect` / `design.snippet.create.plan|apply` /
  `design.snippet.place.plan|apply`: local snippets. A local snippet is a
  SchDoc or PcbDoc file in a snippet folder you name (`snippet_dir`, inside the
  allowed roots); Workspace snippets are never used, and Altium's snippet
  folder preferences are not read or changed. `list {folder}` returns name,
  kind, bytes and SHA-256 per file without opening a document.
  `create.plan {path, designators, folder, name, include_copper?}` resolves the
  named components (blockers: missing designators, existing target file);
  `create.apply` adds `expected_sha256` of the source, selects exactly those
  components natively, calls `IServerDocumentHelper.CreateSnippetFile`
  (selection mode, not context-sensitive), restores the selection, checks the
  source hash is unchanged and reads the new snippet back natively.
  Schematic only in practice: for a PcbDoc source Altium's writer refuses
  (`CanCreateSnippet` false); the plan warns and the apply fails closed
  (`SNIPPET_CREATE_UNSUPPORTED`, no file left). `place.plan {path, snippet,
  at_mm: [x, y], designators: keep|reset}` reports components and their target
  positions (the anchor is the lower-left of the snippet's component
  locations), PCB net matches and designator clashes (blockers), and `noop`
  when the snippet is already there; `place.apply` adds `expected_sha256` of
  the target, copies the objects natively (SCH Replicate + register + move;
  PCB Replicate + add + move, nets rebound by name), saves, reopens and
  verifies, and restores the backup byte-exact on any failure
  (`SNIPPET_PLACE_ROLLED_BACK`; an SCH target is then reloaded from the restored
  file, and `rollback_verified` is true only when the document is not modified
  in memory either). Place is `available-experimental` until it is
  proven on a live host. Native Place Snippet is cursor-interactive and is not
  used. CLI twin: `etch call design.snippet.<verb> --params '{...}'`.
- `project.documents.compare`: Altium's own document comparator between two
  documents of one kind (SchDoc vs SchDoc, PcbDoc vs PcbDoc), each in its own
  project (`first_project_path`, `second_project_path`). Both documents must be
  in two different projects: a same-project pair (no `second_project_path`, or
  the same project twice) is refused at once with 409
  `COMPARE_SAME_PROJECT_UNSUPPORTED`, because Altium's comparator raises a modal
  error on its main thread there and never returns. To compare two versions of
  one board, copy the project folder and pass the copy as `second_project_path`.
  Route: compile both projects, then `IWSM_ProjectHelper.DoCompare`. `mode`
  `physical` (default) passes null projects and `eCompareOnlyPhysical`, so
  Altium compares the two documents themselves (any object: net labels,
  overlay text); `logical` passes both projects and `eCompareOnly`, Altium's
  project-vs-project netlist compare, which ignores the documents (a floating
  net label or an overlay text gives 0 differences). The result names
  `compare_mode`. `identical` comes only from the difference count;
  `comparison_returned` is the raw return value (true only after edit/ECO
  steps, false for a normal compare). Altium writes the report only when
  differences exist; differences without a report fail with 500
  `COMPARE_REPORT_MISSING`. The Show Physical Differences chooser is never
  opened and no ECO is created. Sides: `first` is the name of object1 (present in the first
  document), `second` of object2. Compact rows `[id, kind, first, second,
  descriptor]` with `by_kind` counts and `max_rows` (default 200, `truncated`
  when cut); `detail=true` gives the typed records of `pcb.eco.preview`.
  Read-only: every logical document of both projects and the four inputs are
  hashed before and after; a changed file fails the call
  (`COMPARE_MUTATED_FILE`). Exception: compile rewrites the project side
  files (.PrjPcbStructure/.PrjPcbVariants/.PrjPcbSettings); they are
  snapshotted, restored (or removed if created) without an error and listed
  in `restored_project_files`. Projects the action loaded itself are closed
  unsaved before the restore and listed in `closed_projects` (and in
  `resource_actuals.document_paths`); projects open before the call are never
  closed or saved; a failed close ends with `COMPARE_PROJECT_CLOSE_FAILED`.
  Dialogs: `DoCompare` can raise Altium's Yes/No "Confirm" box even with no
  modified document. Any Yes/No "Confirm" of audited structure `60f9e9ff`
  raised inside `DoCompare` is answered No (never Yes); the call succeeds only
  if every answered box had the audited content fingerprint `9c89d78d`. Any
  other dialog is answered No or closed with WM_CLOSE and fails the call with
  `COMPARE_UNEXPECTED_DIALOG` (class, title, fingerprint and action; the
  displayed text is not captured); a failed dialog policy fails it with
  `COMPARE_DIALOG_POLICY_FAILED`. Both still report the file check
  (`file_check`), `closed_projects` and `close_failures`. The policy lives as
  long as the compare; if its observer dies, new modal windows are closed with
  WM_CLOSE (nothing pressed) and the job fails with
  `COMPARE_DIALOG_POLICY_FAILED`, listing each closed window (`closed_windows`:
  class, title, fingerprint); never success after such a close.
  Duration: on a real project the compare can take several minutes (compile +
  compare); callers wait on the job (`etch job <id>`), not on a fixed short
  timeout. Which tool for which question: two documents ->
  this action; project vs its PCB -> `design.sync.check` / `pcb.eco.preview`;
  one project over time from etch snapshots -> `project.semantic_diff`.
- `project.compile_incremental`: hashes logical documents against a prior
  snapshot (`previous_snapshot_path`, required: write it with `project.snapshot`;
  there is no baseline run without one), invokes Altium `DM_CompileProjectOrDocument` for changed documents,
  falls back to a full native compile for structural/project-only changes, and
  can require an incremental-versus-full semantic-hash equivalence proof.
  The `skipped` and `native-document-incremental` modes are live only on a
  project the user already has open in Altium: etch closes the sheets it opened
  after every action, so each call on a project that is not open loads it fresh
  and compiles in full (mode `full-native-sources-not-loaded`).
- `vcs.inspect/initialize/stage/commit/update/revert/push`: use Altium's loaded
  VersionControl server, Git provider and typed VCS project/file-list APIs.
  These actions do not execute Git themselves (only the `git_refs` readback of
  `vcs.inspect` does, read-only). Local initialization, commit, status and
  revert are fully Altium-validated. Update and Push require a configured
  upstream and fail fast otherwise (`VCS_REMOTE_REQUIRED`). On Altium 26.12 a local
  bare repository works as the push upstream; SSH/HTTPS upstreams are not
  live-proven yet.
- `vcs.refs.plan` / `vcs.refs.apply`: branch create/switch/delete, tag create/delete
  (a `message` makes an annotated tag and needs a Git identity; without `message` the tag
  is lightweight and needs none, so it works on a repository made by `vcs.initialize`),
  fetch and fast-forward-only pull. Altium's typed VCS API has no ref
  operations, so these (and the read-only `git_refs` block of `vcs.inspect`) run the
  installed Git executable with a fixed argument list, no shell and no prompts;
  credentials in remote URLs and errors are redacted. Plans are hash-bound; refusals
  are typed (dirty tree, unsaved documents, open project file changed, unmerged
  branch, existing ref, non-fast-forward). Switch and pull close only the changed open
  documents and reopen them through the native client API. Push is not part of this
  route.
- Process exceptions. The plugin and worker never start a process, with exactly two
  named, allow-listed exceptions (the build refuses any other: `plugin-never-starts-processes`):
  1. Dialog recovery (`system.dialog.dismiss`): a fixed `powershell.exe` runs the plugin's
     own shipped dismiss script in a plugin-made temp folder; no client input reaches the
     command line.
  2. Git refs (`vcs.refs.*`, `vcs.inspect` `git_refs`): only an executable named `git.exe`
     (`git` off Windows), only the subcommands the ref core uses (branch, tag, switch,
     fetch, fast-forward merge, read-only config and ref/status readback), fixed argument
     lists, no shell, non-interactive (`credential.interactive=never`,
     `GIT_TERMINAL_PROMPT=0`, `GCM_INTERACTIVE=never`, ssh `BatchMode=yes`), credentials
     redacted from all output. Push is never run: `git push` is refused with
     `VCS_PUSH_REFUSED` before a process starts, any other executable with
     `VCS_PROCESS_REFUSED`, other subcommands or helper-program options with
     `VCS_GIT_SUBCOMMAND_REFUSED`.
- `pcb.drc`: native `RunBatchDesignRuleCheck` with a hashed HTML/text report. Each violation's
  `primitive1`/`primitive2` carries `bounds_mm` (`[x1,y1,x2,y2]`, null for rules), so a
  later `design.show` can frame a violation whose objects have since changed.
  Before the native call, typed polygon state is checked for shelved or
  modified-but-unpoured polygons. Those states make Altium open a blocking
  choice dialog, so automation fails fast with
  `DRC_POLYGON_STATE_REQUIRES_OPERATOR_DECISION` and exact polygon names. It
  never guesses whether to unshelve, repour or continue with a potentially
  incorrect result.
  Report creation is execution success; the native Boolean is returned as
  `drc_passed`, with warning and violation totals parsed from text reports.

## Extended production actions

The capability catalogue includes native MbsDoc inspection, materialization,
hash-bound reconciliation and native module/connection authoring, mechanical
collision validation and typed CAD-exchange discovery. MbsDoc operations use
the installed `SdDoc` document kind, typed SystemDesigner logical/graphical
models and the MbsDoc's own document `FileSave` (`IServerDocument.DoSafeFileSave`);
MbaDoc changes save the same way. `multiboard.author` removes connections and
modules as paired logical and graphical objects, with close/reopen readback. A
module that still has attached connections is removed in two hash-chained saves:
its connections first, then the now connection-free module (one save of both
left references to the deleted entries and pins); a failed second save restores
the state before the first. Module and connection cloning stay disabled
(`MULTIBOARD_AUTHOR_OPERATION_DISABLED`, on purpose): live proofs showed a module
clone dropping 9 pins/maps and 4 descendants and a connection clone failing
`AddModuleEntry`, and Altium offers no public duplicate route.

`multiboard.project.create` makes a new multi-board project without a template:
the workspace creates the PrjMbd (`IWorkspace.DM_CreateNewDocumentWithoutUsingTemplate`)
and its own server document saves it; `IClient.OpenNewDocument` creates the MbsDoc
and the optional MbaDoc (`assembly_path`, boards from `assembly_pcb_paths` or the
single PcbDoc of each child folder); `IProject.DM_AddSourceDocument` adds the child
projects. It then runs Import from child projects, reloads the project and checks
membership. No Altium 365 / Workspace server call is made. Altium has no public
call that places a module or draws a connection, so a from-scratch MbsDoc has no
modules until `multiboard.system.apply` adds them; import fills modules that exist. `multiboard.import_children` plans
(`ProjectHelper.DoCompare` on the PrjMbd, MbsDoc as target) or applies the
differences (all, or `only` by id prefix) through each difference's own ECO (`IDifference.DoEcoAction`, all validated first; no ECO dialog),
hash guard, save and readback. `multiboard.apply` without `template_path` and
`multiboard.assembly.initialize` without `empty_template_path` let Altium create
the empty document. `mba_paths` adds existing MbaDocs as nested sub-assemblies
(`IMBA2_SDK_Document.AddMBAPart`); their parts read back with
`parent_document_path`. Part matrices use the row-vector convention (translation
in m30/m31/m32); a projective column is refused with `MBA_MATRIX_INVALID`.
`multiboard.system.plan {project_path, modules?, connections?}` /
`multiboard.system.apply {... , expected_sha256, expected_plan_hash}` build the system diagram
declaratively. A module is `{designator, title?, child_project, board_file?, x, y, width, height}`
(MbsDoc sheet units; `child_project` absolute or relative to the MbsDoc and a member of the PrjMbd;
`board_file` defaults to the child's first board). A connection is `{from: "M1.X2", to: "M2.X1",
kind}` with `kind` one of `direct`, `wire` (default), `cable`, `harness`; direction does not matter.
Module entries come from the child project's components that carry the parameter
`System=Connector` (Altium's rule for Import from child projects); the plan lists them per child
(`child_connectors`) and refuses an endpoint that is not one
(`MULTIBOARD_SYSTEM_ENTRY_NOT_A_CONNECTOR`). Modules match by designator and connections by their
endpoint pair: an existing module bound to another project, or with another title, and an existing
connection of another kind are conflicts (`MULTIBOARD_SYSTEM_CONFLICT` on apply), never rebinds or
moves; objects that are not listed stay as they are (`unmanaged`). The plan's `warnings` name what
it keeps without changing: a new module whose child project has no connectors (created without
entries), a kept module whose bound board differs from the requested `board_file` (never rebound),
new modules that overlap a module not listed in the request (checked when the overlay is present,
otherwise a warning says the check was not made), and import differences already pending for
modules on the sheet (`pending_import`; apply leaves them, `multiboard.project.import` applies
them). The plan hash binds the MbsDoc sha256, the request, the diff, each child's connectors and the
pending import differences, so a change to any of them makes apply refuse with 409
`MULTIBOARD_SYSTEM_PLAN_STALE`; an apply with an old `expected_sha256` (for example a repeat after a
successful apply) refuses with 409 `NATIVE_STATE_STALE`: plan again. An applied plan re-plans with
`change_count` 0 and apply then returns `unchanged` without writing. Apply creates the modules,
binds each through the module's own source/board setters (`IModuleDrawingObject.SetSource` /
`SetBoard`, path relative to the MbsDoc; a requested `board_file` that Altium does not let the module
take refuses with `MULTIBOARD_SYSTEM_BOARD_NOT_SETTABLE`), runs Import from child projects for the
differences the new modules brought (only those: when one cannot be told apart from a difference
already pending, apply rolls back with `MULTIBOARD_SYSTEM_IMPORT_AMBIGUOUS`), draws the connections,
saves through the document, closes, reopens and checks the readback (every listed object, entries on
every new module, entries of existing modules unchanged, counts), compiles the PrjMbd and reports its violations (`compile`); any failure restores the MbsDoc byte-identical
(`MULTIBOARD_SYSTEM_ROLLED_BACK`). Placing modules and drawing connections needs the optional overlay:
without it apply fails with 501 `OPTIONAL_RE_NOT_IN_BUILD` (`multiboard.system_route`), and when
this Altium build lacks a member the route uses it fails with 422
`MULTIBOARD_SYSTEM_ROUTE_UNAVAILABLE` before the first write. The PrjMbd is never saved.
`multiboard.inspect` now also lists each module's `entries` (`id`, `designator`, `is_system`) and each
connection's `entry_ends`.

`multiboard.assembly.export` writes a `.MbaDoc` assembly as STEP (`format: step`, the assembly document's
`Export3DStep`) or Parasolid (`format: parasolid`, `MultiBoardAssembly:ExportPart` with `Action=ExportToXT` and
`FileName`). `format: pdf3d` is refused with `MBA_EXPORT_FORMAT_DIALOG_BOUND` before any file or process work: on 26.12
`ExportToPDF3D` ignores `FileName` and opens Altium's 'Export File' save dialog, so 3D PDF has no headless route; use
STEP or Parasolid. `output_path` must carry the format's extension and may exist only with `overwrite: true`; the
MbaDoc is not saved and its modified flag is restored. The MbaDoc is leased to the call before it is opened, so the
document lifecycle check accepts it. STEP and Parasolid are proven live on 26.12.

Multiboard preflight (SIGNIN-PRE3B): every action that loads PrjMbd child projects natively (`multiboard.erc.check`,
`multiboard.inspect`, `multiboard.apply`, `multiboard.system.plan` / `apply`, `multiboard.import_children`,
`multiboard.reconcile`, `multiboard.author`, `multiboard.assembly.*` except `plan` / `waivers.apply`) reads the PrjMbd
(given, focused, or the PrjMbd in the document's folder that lists the MbsDoc / MbaDoc) before its first native call.
A listed child `.PrjPcb` that does not exist fails 422 `MULTIBOARD_CHILD_PROJECT_MISSING` (`missing_child_projects`);
a PrjMbd or child with a non-empty Workspace link key (`ManagedProjectGUID`, `VaultGUID`, ...) fails 403
`ALTIUM_SIGN_IN_REQUIRED` (`subtype: preflight`, `linked_projects`, `sign_in_state`) unless Altium reads signed in;
without the overlay's window-free sign-in reader every linked project is refused. etch never signs in.
`multiboard.project.create` is not preflighted.

`multiboard.erc.check {project_path, max_messages?}` runs Altium's Run ERC of the PrjMbd's MbsDoc
(`WorkspaceManager:RunERC` with `ObjectKind=Document`, no dialog) and returns `status`
(`clean` / `warnings` / `errors`), the Messages rows it added (`messages`, `by_severity`,
default at most 50, `max_messages` up to 500) and the PrjMbd compile violations (`violations`:
`level`, `kind`, `descriptor`). Typical rows: an entry without a mated part in the other module, a
connection net name that does not match the child pin's net. It is read-only: the MbsDoc and PrjMbd
hashes must be unchanged afterwards (500 `READ_ONLY_INSPECTION_MUTATED_FILE`), a set modified flag is
cleared again (`modified_flag_restored`), and the child PrjPcb projects Run ERC opens are declared
before the run and closed afterwards (`opened_documents`). Compare-and-update of child changes is
`multiboard.import_children` (plan, then apply with `expected_sha256`). Note: after a connector is
renamed in a child, Import from child projects adds the new entry and keeps the old one with its
connections; neither the compare nor Run ERC reports the old entry.

`multiboard.assembly.inspect` loads `.MbaDoc` assemblies
through `IMBA_ServerDocument`/`IMBA2_SDK_Document` and returns native parts,
transforms, bounds and mates. `multiboard.assembly.validate` (3.0.0) runs the
etch-side cross-board BREP check as its primary verdict and Altium's viewer-owned
Check Collisions command only on request (see "Multi-board collision validation
3.0.0" below). Mechanical PCB validation combines native component-body coverage,
height/component-clearance rules and batch DRC. `pcb.exchange.discover` uses
`IImporterManager_ServerInterface` without opening a dialog. The validated runtime
readback found 13 enabled vendor translators (99SE, Allegro, CADSTAR, CM2000,
DxDesigner, EAGLE, Expedition, Mentor DxDesigner, OrCAD/CIS, PADS/PADS-OrCAD
and PCAD), but no DXF, IDF or IPC-2581 controller. Altium does register a dynamic
`PCB:Import` AutoCAD entry, but that process always opens the Windows file
picker and ignores `DisableDialog`. Headless DXF therefore uses the installed
`Altium.Dxf.CadFactory/IAcadImporter` as the parser and typed IPCB factories as
the PcbDoc authority. It requires explicit units and layer mappings, rejects
unmapped or unsupported entities by default, is backup/rollback protected, and
requires safe-save plus close/reopen geometric readback. IDF/IPC-2581 direct
import and direct board export remain guarded.

Import routes in Altium 26.12 (census by `pcb.exchange.discover`, with
`probe_paths` and with a PcbDoc in the current view):

| Format | Native route | Headless | etch |
|---|---|---|---|
| DXF/DWG | `Altium.Dxf` parser plus typed IPCB factories | yes | `pcb.import format=dxf` |
| IDF board (`.emn`/`.brd`/`.idb`) | `PCB:Import` entry "IDF Board" (LoadIDF filter); typed `RT_Workspace.IImportDocument.FileImport` | no: the entry asks for the file in a modal dialog; `FileImport` imports but raises a modal Warning on the way; no ImporterManager controller | refused |
| IPC-2581 | none installed (export only, through an OutJob) | no | refused |
| EAGLE | ImporterManager controller "EAGLE": typed `CreateImporterFile`, `Analyze`, `Import` | yes (a new project) | `project.import format=eagle` |
| KiCad | ImporterManager controller "KiCad"; `CanImportFile` accepts `.kicad_pro`, `.kicad_sch`, `.kicad_pcb` | no: `CreateImporterFile` returns no importer file; only the Import Wizard imports KiCad. Selecting "KiCad Design Files" (the tree list's own mouse input on that row, read back as the one selected row before Next) and Next hides the wizard and opens a separate "KiCad Import Wizard" window (first page "Importing KiCad Designs": a design list filled through Add, which opens a file dialog). That window is a WinForms form: its window classes carry a per-process suffix and its controls appear while it is first shown. etch matches such a window by its classes without the suffix, its designer control names (for example `button_Next`, `treeList_DesignFiles`) and a structure that is the same in two captures at least 250 ms apart; a host plugin with that rule and audited profiles for every page are still needed, so etch does not drive it | refused |
| OrCAD, PADS, Allegro, P-CAD, CADSTAR, Expedition | ImporterManager controllers; `CanImportFile` accepts PADS ASCII `.asc` | not proven | probe only (`pcb.exchange.discover probe_paths`) |
| Gerber | `PCB:Import` entries "Gerber File" and "Gerber Batch" | no: menu entries with a file dialog | not wired |
| ODB++ | no PCB import entry (CAM documents only) | no | not wired |
| STEP (enclosure) | `pcb.mcad.apply` writes outline, holes and keepouts from the MCAD exchange | yes for those objects; a STEP body as a board object is not proven | `pcb.mcad.apply` |

For `idf` and `ipc-2581`, `pcb.import` refuses with `HEADLESS_NATIVE_IMPORT_UNAVAILABLE`
before the PcbDoc is opened, focused or backed up; `details.native_route` names the
route Altium has. A project format given to `pcb.import` (`kicad`, `eagle`, `orcad`,
`pads`, ...) is refused with `PCB_IMPORT_FORMAT_UNSUPPORTED` and
`details.project_importer` names its ImporterManager controller (and `project.import`
when that format is wired). The modal Importer Manager (`RunImporterManagerDialog`) is
never dispatched.

`project.import` (`format`, `source_paths`, `output_directory`, optional `project_name`)
makes a new Altium project from another tool's files through the ImporterManager
controller: per source file `CreateImporterFile`, then `Analyze(handler)` and
`Import(handler, logSection, outputDirectory, project)` into a new PrjPcb made by the
workspace. The status handler and the import log are etch's own objects implementing the
public `IHandler_Status`, `ILogReport` and `ILogSection`; the log comes back in the result.
`EditOptions` and `DisplayDialog` are never called (the importer's default options
apply), so no wizard or options dialog opens. The output folder must be new or empty
(`OUTPUT_DIRECTORY_NOT_EMPTY`) and a candidate target (canaries or the daily work root,
never a release root: `CANDIDATE_REQUIRED`). The importer files are made before anything
is written, so a controller that makes none refuses with `IMPORTER_FILE_CREATE_FAILED`
and an untouched folder. After the import every modified document is saved, the produced
documents join the project, the project is saved, closed and reloaded, and the result
lists the reloaded documents with hashes. Live-proven on Altium 26.12: EAGLE. KiCad,
PADS and OrCAD answer `PROJECT_IMPORT_FORMAT_UNSUPPORTED` with the reason.

PCB construction includes typed operations for stackup, controlled impedance,
rules, board outline/cutouts, rigid-flex mode, bending lines, pad/via stacks,
polygon priority and repour. Controlled-impedance inspection and apply are
promoted using Altium's persistent master-layer-stack profile objects. Routing
rule impedance fields are deliberately not used as the profile source of truth;
Altium normalizes those compatibility fields on reload. Stackup field updates,
18 scalar rule types, including per-layer width and differential-pair routing,
board shape and board cutouts are promoted after isolated
save/reopen canaries. An impedance profile records single-ended or
differential target, tolerance, signal/reference layers, geometry and explicit
net/class/pair scope. Native apply must read the stackup and resulting rule
objects back after close/reopen; calculated dimensions are never silently
invented.

etch does not route; it checks and expands paths the caller chooses. `pcb.routing.context` reads what a caller
needs to route by itself (unrouted connections with pad positions, the dominant width/clearance/via/diff-pair rules
per net and layer from Altium's rule engine, copper layers, pads, nearby copper) as compact tables in board
millimetres. `etch pcb route plan` expands a batch of caller-chosen paths (net, layer, waypoints or pad references,
via markers, optional width/via override) in a routing style: the interactive router's corner styles (Any Angle, 45,
45 with arc, 90, 90 with arc, rounded; `arc_radius_mm`, `miter_mm`, `bend`), a differential pair from one centreline
at the pair rule's gap and width, a multi-route/bus at a pitch, or one pad's escape stub in a given direction. The plan
checks the result read-only with `pcb.routing.paths.check` (the planned copper is built in memory and never added;
dominant clearance rule, enabled + scope + ActualCheck, against the board and the batch itself) and lists only the
violations; `etch pcb route apply` writes the hash-bound plan through `pcb.routing.topology.apply` under the batch's
prefix. There is no autorouter, fanout generator or obstacle-resolving mode in this path. Ownership indices inside a
prefix are allocated collision-free (hashed item, next free item on a collision, ids in ordinal order).
`pcb.routing.context` takes `components` (a list) as well as `component`, so the pads and nets of several parts come
back in one read; a read without `connections` and without `area_mm` skips the ratsnest refresh. Its `net_classes`
block (`include` name `net_classes`, in the default set; CLSNATIVE1) maps every user net class of the whole board to
its member nets, `{"CLASS": ["NET", ...]}` sorted by name, read from the board's class objects of net kind; Altium's
built-in All Nets superclass is left out, classes made from schematic directives are listed.
Its `board_outline` block (`include` name `board_outline`, in the default set; OUTLINECTX1) is `{frame: "board",
units: "nm", outer, cutouts, complete, notes, authority}`: `outer` is the `pcb.inspect` `board_outline_segments_nm`
rows (line/arc) shifted by the board origin, `cutouts` lists every board cutout region (`eRegionKind_BoardCutout`,
read natively) as `{unique_id, rings: [{hole, points_nm}]}`; a failed getter sets `complete` false and adds a note.
`etch copper check` judges `BoardOutlineClearance` from it.
`etch pcb route plan`
reads all escape components in one call. `etch pcb route apply` sends the repour and a DRC gate into the one
`pcb.routing.topology.apply` write (`repour`: `none` default for direct callers, `touched`, `all`; `drc`;
`drc_allowed_new`). `touched` (the route apply default) repours only the poured, unshelved polygons whose box (plus the
board's largest clearance) overlaps copper the write added, replaced or removed, on that copper's layer or any layer for
a Multi-Layer via; the receipt `repour` lists them, the skipped ones (shelved, not poured) and says so when nothing was
touched (no repour). `--repour-all` repours the whole board, `--no-repour` none (refused together with `--no-drc` for a
plan checked without poured copper, because an overlap with a pour would be saved unseen). With `drc` the action runs
the native DRC before and after the write and compares the rows (keyed by rule and descriptor, unrouted connections
per net because Altium renames an unrouted row once one end has copper); more new rows than `drc_allowed_new` (the
plan's `violation_count` with `--allow-violations`, else 0) restore the original file byte-exactly and fail with
`PCB_ROUTING_TOPOLOGY_ROLLED_BACK` (`native_code` `ROUTING_DRC_REGRESSION`, details carry the delta). `--no-drc` and
`--no-quality` skip the gate and the quality rows of the batch's nets. The plan and the apply result list the polygons of
other nets the batch crosses (`pours_crossed`: name, net, layer, poured, shelved, locked, repours) and the apply result
warns about crossed polygons that do not repour. A failure after the write (quality) does not undo it: it is reported
in `post_write_errors` next to `backup` and `output_sha256`.
`pcb.routing.topology.apply` create/replace rows carry the new primitive's native `unique_id`. `remove_unique_ids`
(array, no `routes`/`reconnect`) is the compensation mode: it removes exactly those tracks/arcs/vias of the managed
group under the same backup, repour, DRC gate and save/reopen readback (a listed id that survives the reopen is a
`route-remove-survived` difference); an id not owned under `managed_prefix` refuses with `ROUTE_REMOVE_ID_NOT_OWNED`
before any change. Tracks/arcs/vias get fresh unique ids on every reopen (D3), so only ids read in the
same session work. `etch pcb stitch apply` therefore does not use it when the fence write is refused after the grid
write went in: it re-reads the prefix's owned vias (`pcb.routing.topology.inspect`), requires every created ownership
index exactly once and nothing else owned, removes exactly those with a desired-state write (`routes` = the plan's kept
routes, so the created ownership indexes are the deletes), and compares the DRC count and an IR hash of the touched scope (every via plus the copper
on the repoured pours' layers, unique ids left out) with the pre-apply board, and fails as undone or as `PARTIAL_APPLY`
with the remove command and the native error codes (`fence_refusal`, `removal_error`: `code`, `native_code`, `message`).
The CLI error envelope (and so the MCP reply) carries that detail as `error.details`: `status` (`undone` or
`partial_apply`), `fence_refusal`, `grid_backup`, `drc` (`pre_apply`, `after_undo`), the scope hashes and the re-read counts.
In `pcb.routing.quality` with `area_mm`, only copper whose midpoint lies inside is measured, `manhattan` and `ratio`
are null (the pads are not clipped), and a segment cut at the area edge can count as a stub. Zero-length tracks are
counted but take no part in corner or stub detection. `pcb.routing.topology.apply` replaces every primitive that
shares one ownership index (a gloss/retrace split, or a track Altium split at a junction) by the desired one.
`pcb.readouts.inspect` is a read-only table of Altium's own readouts (schema `org.etch.pcb-readouts-inspect`), after
an in-memory connectivity refresh: per net `routed_length_nm`/`_mm` (IPCB_Net2.RoutedLength64), `signal_length_nm`/`_mm`
and `signal_delay_ps` (IPCB_Net2; Altium returns -1 when a net has no single pad-to-pad path, reported as null with
`*_reason`), `delay_total_ps`, `via_count`, `in_differential_pair`, `copper_track_count`; per xSignal (IPCB_PinPair)
`length_nm`, `routed_length_nm`, `unrouted_length_nm`, `delay_total_ps`; per differential pair the member routed lengths
and delays and `skew_nm`/`skew_ps` (etch arithmetic on the native values, H207). Delays are SDK seconds x 1e12
(`delay_units.status` `confirmed`), `*_native` keeps the raw value. A failed read, a native 0 on a net with tracks or arcs
and a -1 are null with a reason, counted in `unavailable_fields`; `nets` selects nets (404 `NET_NOT_FOUND` for unknown
names), `limit` (default 2000) caps the net and xSignal rows (`truncated`). The `board` group (schema
`org.etch.pcb-readouts-board`, RO-BOARD) is board-wide whatever `nets` selects: `totals` (pad, via, component, net and
unrouted connection counts from the board iterator, unrouted = ratsnest after the refresh, which therefore covers every
net), `holes` (plated / non-plated / mechanical / laser hole counts and minimum diameters from
IPCB_ManufacturingInfo_Holes, `min_drill` = the smaller native drill minimum) and `polygons` (`outline_area_mm2` from
IPCB_Polygon.AreaSize: the polygon OUTLINE area, not the poured copper; poured copper: `copper.inspect`; a polygon's
`unique_id` may be null, Altium returns none for polygons); `board.sources` names each native source, unavailable values are null with a `*_reason`.
The `stack` group opens an in-memory Layer Stack Manager document from the board (`OpenDocumentFromPcb`), runs
`ComputeImpedance()` and reads every enabled transmission line per impedance profile; it never calls `ApplyToPcb`,
`SaveToFile` or `ShowDialog`, so the board and its file stay unchanged. Per profile `kind`, `target_ohm`,
`tolerance_percent`; per layer `calc_mode`, `lsm_width_nm`, `solved_width_nm` (calc mode `trace_width`: AD26 solves the
width for the target), `gap_nm` (differential), `target_z_ohm`/`solver_z_ohm` or `target_zdiff_ohm`, `target_zo_ohm`,
`solver_ze_ohm`, `solver_zo_ohm`, `solver_zdiff_ohm` (2 x Zo), `impedance_error_percent`, `lsm_delay_ps_per_m` (solver TP
x 1000, `lsm_delay_authority` `lsm_solved`) and `board_delay_ps_per_m` (IPCB_BoardEx.GetSignalDelayPerMeter on the first
netted track of the layer, with `board_delay_source`); both delays are reported, neither is preferred.
`impedance_at_routed_width_ohm` is null with `impedance_at_routed_width_reason` (`solver_solves_width` in width mode):
the SDK has a calc-mode getter only, so no read-only analysis at the routed width (`calc_mode_finding`). Layer names
come from Altium's own key: each row's `ILsmSdkTLId.GetLayerId()` equals the LSM layer's id (`layer_naming`, RO-STACK5);
each profile lists `board_layers_without_row` (with `used_as_reference`), a board with 0 profiles reports naming
`not_applicable`, and a row whose id matches no LSM layer has `layer` null with `layer_reason`. A failed LSM step gives `stack.status` `unavailable` with the step and error; the net groups are unaffected.

`pcb.routing.quality` (`etch pcb route quality`) is a read-only report of the routed copper as raw metrics, without a
single score: per net the track, arc and via counts, layers, routed length against the Manhattan length of a minimum
spanning tree over the net's pad centres, corners (all, 90-degree, acute), stub ends (a track or arc end that meets no
other copper of the net on its layer, no via and no pad), neck-downs (joins between different widths), segments outside
the dominant width rule's min..max and unrouted connections; the same sums per net class and for the selection or
`area_mm`; per differential pair (the board's pair objects plus `pairs`) both lengths, the skew, the coupled length and
the edge-to-edge gaps of parallel segments (concentric arcs included). Each net row carries `length` (the sum of its
tracks and arcs) and `routed_length`, Altium's native routed length of the net (the value its length rules and DRC use);
`routed_length` is null when Altium reports 0 while tracks exist (copper only in a pour). Pair rows
give `routed_length_p`/`routed_length_n` and `skew` from the native lengths (`skew_basis: "routed_length"`), and
`track_length_p`/`track_length_n`/`track_skew` from the track sums; all lengths are in `units` (mm). Pour pieces and
internal planes are not counted. Return-path or plane-gap crossings are not computed (listed in `not_computed`). The
width, clearance, via and differential-pair rule values used come back in `rules` (`include_rules: false` skips them);
the `diff_pair` rule table (also in `pcb.routing.context`) has one row per net and signal layer: `net`, `layer`, min,
preferred and max width and gap, `rule` (the dominant Differential Pairs Routing rule on that layer); a net whose
values are equal on every layer collapses to one row with `layer: "*"`.
The `matched_length` rule table has one row per selected net that a Matched Lengths rule judges (dominant rule on the
first signal layer): `net`, `routed_length` (Altium's native routed length), `tolerance`, `longest` (the longest routed
length among the selected nets of the same rule), `delta` (`longest - routed_length`), `within` (`delta <= tolerance`)
and `rule`.
`pcb.rules.apply` matches `rules[].kind` and `batch_check[]` kinds ignoring case and uses the canonical
spelling (`Clearance` -> `clearance`); the reply's `kind_normalized` lists each mapped value (`field`, `requested`,
`kind`). An unknown kind refuses with `RULE_KIND_UNSUPPORTED`, the message and `details.valid_values` list every
valid kind; kinds that differ only by case refuse with `RULE_KIND_AMBIGUOUS` naming both (RULESKIND1).
`pcb.rules.apply` takes a `matched-lengths` rule with `tolerance` as a length string (e.g. `"5mm"`) or `tolerance_nm`
(exactly one, else `MATCHED_LENGTH_TOLERANCE_REQUIRED`) and an optional lengthener `style` by name: `90`, `45`,
`mitered-90` or `round` (else `MATCHED_LENGTH_STYLE_UNKNOWN`). The readback and export return `tolerance_nm` and the
style NAME (never the raw enum int), so export -> apply is a noop; a style that does not survive save/reopen fails
`RULE_READBACK_MISMATCH` with rollback. A Differential Pairs Routing readback on a board without signal layers fails
`DIFF_PAIR_NO_SIGNAL_LAYERS` (422).
A re-apply whose rules all exist with the same kind and already match the spec by the readback criterion
(and with no `remove`, `batch_check` or per-layer widths) writes nothing: status `noop`, mode `noop` per rule,
`output_sha256` = `input_sha256`, no backup and no save.
Known limits: on AD26 a non-default lengthener `style` (e.g. `round`) does not survive save/reopen; it reads back as
`90`, so such an apply fails `RULE_READBACK_MISMATCH` and is rolled back byte-exact. No workaround; use `90` or omit `style`.
The Differential Pairs Routing rule readers (the rule readbacks and `pcb.diff_pairs.plan`) read width and gap per copper layer
through Altium's per-layer getters: the top-level values are those of the first signal layer (`layer`, `layer_id`), and
`layers[]` lists `layer`, `layer_id`, `min/preferred/max_width_nm` and `min/preferred/max_gap_nm` for every signal
layer, plus `max_uncoupled_nm` and the impedance fields. `pcb.inspect` returns the same object as `differential_pair`
in each Differential Pairs Routing rule readback, next to the impedance.
The rules export (`pcb.board_setup.inspect`, `etch board export`) writes a Width rule's top-level `min_nm`/`preferred_nm`/
`max_nm` from the first signal layer and adds `properties.layers` (`layer`, `min`, `preferred`, `max` as `"<n>nm"`) for
each signal layer whose values differ, the `pcb.rules.apply` input form; the board plan compares those entries (an
entry equal to the top-level values is no change), so export -> apply round-trips per-layer widths with 0 changes.
An entry's `layer` is matched through the board's stackup (layer id): the stack name in any spelling and
`TOPLAYER`/`BOTTOMLAYER`/`MIDLAYERn`, the forms `pcb.rules.apply` accepts, name one layer (BATCH-FIX4C).
`pcb.routing.context` obstacles leave out only the nets the caller routes (`nets`, `net_class`, components); copper of
nets that merely have a connection inside `area_mm` is listed. Poured copper (polygon pieces) is left out of the
context obstacles and of `pcb.routing.paths.check` unless `include_pours` is true, because a repour after the write
moves it clear of the new copper (`etch pcb route apply` repours by default). A batch's `defaults.via` or a path's `via`
(`diameter_mm`, `hole_mm`) now sets the via size of its via markers; without it the net's routing via rule applies.
`pcb.routing.process.apply` never touches a primitive reference after the router command (gloss and retrace replace
the selected tracks): the targets are selected through their references before it, and afterwards the selection is
cleared and the previous one restored by a fresh iteration. Gloss and retrace also take `nets` (1..8) instead of
`route_id`: the owned tracks and arcs of `managed_prefix` on those nets, i.e. copper written by
`etch pcb route apply` (that copper usually has no UniqueId). Copper that the command splits keeps the ownership
index of the track it replaced, so a later `etch pcb route apply` of that batch sees two primitives for one id: plan
it again with `--replace`.

Two read-only geometry helpers answer the questions a caller otherwise works out by hand from pad boxes; neither
routes. Both turn the board copper (tracks, arcs as chords, vias, pads as discs, capsules or rotated rectangles,
regions, fills as boxes, keepouts, the board outline) into plane geometry, take the gap for each pair from the
dominant clearance rule (unattached probes, never added), and re-check every answer they return with the shared
`GatedActualCheck` (`verified`: `ok` or the copper it violates). Own-net copper is never an obstacle; poured copper only
with `include_pours`; internal-plane copper is not checked.
- `pcb.routing.corridors` (`etch pcb route corridors PCB --from X,Y --to X,Y [--net N] [--layers ..] [--width W]
  [--search S] [--max-bands K]`): per signal layer, the bands of offsets from the straight from-to line at which a
  track of the net's preferred width (or `width_mm`) with round ends keeps every clearance. Offsets are signed, left
  of travel positive, rounded inward to 0.1 um; `search_mm` (default 2, at most 25) bounds the offsets on each side.
  Each band row gives `offset_min`, `offset_max`, `fits` (parallel tracks at pitch = width + the net's clearance), the
  centreline at the offset closest to the line (`x1`, `y1`, `x2`, `y2`), the copper bounding it on each side
  (`limit_right`, `limit_left`; `window` = the search edge, widen `search_mm`) and `verified`. Bands are sorted by
  distance from the line, `max_bands` per layer (default 3); `bands.total` and `omitted` say how many more there are.
  Bands outside the board outline are dropped. A clearance rule with per-kind gaps is approximated by its minimum gap;
  `verified` catches the difference.
- `pcb.routing.vias.suggest` (`etch pcb route vias PCB --pads U1.1,U1.2,.. [--via D/H] [--count N] [--max-escape E]
  [--step S] [--angles ..] [--tented yes|no] [--layer L] [--width W]`): per pad, the first legal through-via centre
  along each direction (default every 45 degrees) from the pad edge outwards in `step_mm` steps (default 0.05) up to
  `max_escape_mm` (default 2), ranked by escape length (pad edge to via centre), `count` per pad (default 3, at most
  8). Legal: the via (the net's routing via style preferred size, or `via`) keeps its clearance to other-net copper,
  keepouts and the board outline; the straight escape track from the pad centre (net width on the pad layer, or
  `layer`/`width_mm`) keeps its clearance; and the via's solder mask opening is either merged with or at least the
  minimum sliver away from every other opening (`mask`: `merged` or `clear`). Openings use the solder mask expansion
  rule; vias count as open unless `tented` is true or most vias on the board are tented on both sides
  (`mask.tented_source`). Pads are processed in the given order and each pad's rank-1 site is an obstacle for the
  later pads, so a pad row gets sites that fit together. `limit` names the tightest obstacle and its margin; pads with
  no legal site within reach are listed under `blocked`.

`pcb.routing.context` pad rows now carry `size_x`/`size_y` as the copper extent along the board axes (rotation
applied; for rotations that are not a multiple of 90 degrees, the bounding box of the rotated pad), plus `rotation`
(absolute, degrees) and `shape` (`round` or `rect`), and the drilled hole of a through-hole pad: `hole_mm` (diameter or
slot width), `hole_width_mm` (slot length, slots only), `hole_rotation_deg` (relative to the pad), `plated` and
`hole_shape` (`round`, `square` or `slot`); these five are null on a pad without a hole (SMD). A pad name used by several pads of one component (for example the
shell or VBUS pads of a USB-C receptacle) gets `#1`, `#2`, ... on every copy in board order (x, then y), and the
context lists a warning; `etch pcb route plan` refuses the plain ref and names the copies. When a path ends on the
corner point of another path of its net that a `miter_mm` chamfer removed, the plan moves that end onto the chamfer
(where its last leg meets the chamfer, else the nearest chamfer point) and notes the move.
`pcb.routing.topology.inspect/apply` provides
hash-bound desired state for native tracks, arcs and explicit-span vias, plus
ownership- or UniqueID-addressed native net reconnect. `UnionIndex` is the
durable ownership identity because Altium does not persist route UniqueIDs on all
documents. Apply preserves unowned copper and verifies geometry, layer, net and
ownership after safe-save/close/reopen. A track whose start and end land on the
same native coordinate is refused before anything is written (`ZERO_LENGTH_TRACK`,
`route_ids`): Altium does not save a zero-length track.

Union ownership bands. Altium numbers its own unions low: simple unions (Manage
Unions) from 1 upward (`FindUnusedUnionIndex` returns the smallest free index,
also when etch tags exist), smart unions such as via stitching from `0x00100000`
upward. etch tags live at or above `0x20000000`: routing, planes and teardrops in
`0x20000000-0x3FFFFFFF` (13-bit prefix namespace, 16-bit item), rooms from
`0x40000000`, keepouts `0x6B4Fxxxx`, MCAD `0x6D43xxxx`. Objects in a native smart
union (any union type other than simple) are never etch-owned. Routing objects
written before 1.8.1 used a 15-bit namespace that could equal Altium's smart-union
band; they are still read as owned when they are not in a native smart union, and
the next apply for that prefix rewrites them into the reserved band in place
(`op: "migrate"`, same item bits, no geometry change). After save/reopen Altium
lists etch-tagged groups as simple unions ("Unions N"); breaking those unions in
Altium removes etch ownership (the objects are then treated as unowned).

`pcb.unions.inspect` (read-only) returns the native union table (index, type,
name), the next free simple and smart union indexes, and every UnionIndex group
with member kinds, a member fingerprint (UniqueID or stable id, layer, net, bounds,
via geometry) and `etch_owner` (`null` for native unions). `pcb.unions.create`
creates one native simple union from etch stable ids through
`IPCB_BoardUnionManager` (Altium's allocator unless `union_index` is given), with
save/reopen readback; it exists for fixtures and ownership tests.
Every `pcb.primitives.inspect` row (compact, `full=true` and dimension rows) carries
`stable_id`, the same id `pcb.unions.create` accepts in `stable_ids` (compact rows keep
the older `id` with the same value), so free text, fills and regions can be grouped
without a topology read.
`kinds: ["keepout"]` (opt-in, read-only) adds the board's free keepout tracks, arcs,
fills and regions (compact: `id`, `stable_id`, `kind`, `family`, `layer`, `owned`;
`full=true`: the keepout snapshot of design.pcb plus `stable_id`), so a keepout track or
arc can be named in `pcb.unions.create` too.

`pcb.stitching.inspect/plan/apply` manage Altium's own via-stitching groups (one
per net): `stitching: [{net_name, step_nm, via_diameter_nm, via_hole_nm,
via_clearance_nm (default 254000), pullback_nm (0), stagger (false), present
(true)}]`. Plan compares with the native `IPCB_ViaStitchingSU` options and the
member vias (sizes match within one native coordinate) and lists
`create|replace|delete|noop`. Apply creates the smart union through
`IPCB_BoardUnionManager.CreateSmartUnion(eViaStitching)` and fills it
(`fill_route`: `auto` = `RebuildAfterUpdate(false)` after registration, then
`IPCB_Board2.ViaStitching_PerformFlood` if no via was placed; `rebuild`; `flood`),
saves, reopens and requires the plan to be all `noop`. On 26.12 both fill routes
raise a one-button Information box; since 1.8.2 the host dialog policy
acknowledges it and the job completes normally. (Under 1.8.1 the job reported
`DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED` although the board was saved
correctly; a `pcb.stitching.plan` re-check, all `noop`, confirmed the result.)
The groups stay native: Altium can re-stitch or remove them.

`pcb.panel.inspect/plan/apply` build a fabrication panel of one board as Altium's own embedded board array.
`path` is the panel PcbDoc (it may not exist yet), `project_path` (optional) the project that gets it as a member,
and `panel` the layout: `source_path` (the board PcbDoc), `columns`, `rows` (1-50), `gap_nm` between boards
(default 0), `rotation_deg` (0, 90, 180, 270), `rails: {width_nm (default 5 mm), sides (default bottom, top)}`,
`rail_gap_nm` (default `gap_nm`), `fiducials: {count (3), diameter_nm (1 mm), mask_opening_nm (2 mm)}`,
`tooling_holes: {count (4), diameter_nm (1.152 mm)}`, `tab_width_nm` (3 mm), `score_layer` (`Mechanical 1`) and
`score_width_nm` (0.1 mm). Without gaps the boards touch and the panel gets V-score lines on the score layer at
every board edge inside the panel; with gaps (at least 1 mm) the channels become board cutouts that keep one
breakaway tab in the middle of each board edge. A mix of the two is refused (`PANEL_SEPARATION_MIXED`).
Fiducials (`FID1`..) are top-layer copper dots with a manual solder mask opening; tooling holes (`TH1`..) are
non-plated holes. On 26.12 both still print paste, so the readback reports `paste` and the plan does not converge
it: a paste-free factory pad does not persist, and a pad replicated from the library writer's native seed pad keeps
its paste-disabled flag through save/reopen but is still flashed on the paste Gerber layer at full size. Both sit on the rails at the panel corners (bottom-left, top-left, top-right,
bottom-right); the fourth fiducial sits further in so the pattern is not symmetric.

The plan also reports, without changing anything, `part_overhang`: every part of the source board whose 3D bodies,
pads or mechanical-layer lines (courtyard, assembly) cross the board outline into something in this layout,
`{designator, side, overhang_nm, conflict, boards}` with `conflict` = `neighbour_board` (the gap to the next board
is smaller than the overhang), `rail` (the rail gap is) or `panel_edge` (no rail on that side: the part leaves the
panel), and `side` the panel side after the array rotation. When there are any, `suggestion` is a routed layout
that clears them (`gap_nm` and `rail_gap_nm` of at least the largest overhang rounded up to 0.5 mm, minimum 1 mm,
and rails on every side a part overhangs) to merge into the panel spec. A V-score panel of a board with an
edge-mounted connector is reported; a routed panel with a large enough gap and a rail on that side is not.

The plan returns the computed `layout` (outline, array rectangle, pitch, rails, pads, score lines, cutouts) and
the changes against the panel document: `create|set|update|replace|delete` for the document, outline, embedded
board array, pads, score lines, cutouts and project membership. A converged panel plans no changes (`noop: true`).
Apply takes the plan's `expected_sha256` (the file's `sha256`, or `absent` with `creates_document: true` for a new document) and `project_sha256` as
`expected_project_sha256`; it creates a missing document through the `pcb.initialize` route with the panel
outline, otherwise resets a changed outline through the `pcb.board_shape.apply` route, then creates or updates the
`IPCB_EmbeddedBoard` (document path, row/column count, row/column spacing = board pitch, bottom-left origin mode,
location, rotation), the pads, lines and cutouts, saves, reopens, requires the plan to be empty and adds the panel to
the project. A failure restores the backup (or removes the new document). The panel owns its free `FID*`/`TH*`
pads, free tracks on the score layer and its board cutout regions; other objects are left alone and counted as
`other_objects`. Inspect reads every embedded board array (`document_path`, `rows`, `columns`, `row_spacing_nm`,
`column_spacing_nm`, location, `rotation_deg`, `mirror`, `origin_mode`, `rect_nm`, `child_board_loaded`).

`pcb.routing.tuning.plan/apply` tune routed nets to a length with explicit track
geometry. `targets: [{net, target_length_nm | match_net} | {differential_pair},
tolerance_nm (default 50000), gap_nm, max_amplitude_nm, side (auto|left|right),
layer}]`, optional `clearance_nm` (default: the largest enabled clearance rule).
A differential pair tunes its shorter leg to the longer leg's length (the
tolerance is the allowed skew); `match_net` must not be tuned in the same call.
Lengths are Altium's own `IPCB_Net` routed length. The plan is read-only and
lists per target `noop` (within tolerance), `tune`, `retune`, `remove` or
`blocked` (with `reason`: `routed-length-unavailable` for nets on a pour,
`target-below-routed-length`, `no-straight-track`, `no-free-space` with the
candidates tried and the blocking object). `tune` replaces the net's longest free
straight track (ties by unique id; endpoints taken in coordinate order, so
`left`/`right` do not depend on how the track is stored) with a centred accordion
of equal single-sided bumps and 45-degree mitred corners: the fewest bumps whose
amplitude stays within `max_amplitude_nm` (default max(8 x width, 1 mm)), then
more; each count centred first, then shifted along the track by half a pitch at a
time, each position on the left side first (`auto`). Leg spacing is `gap_nm` + width
(default gap max(2 x width, clearance)). Every new segment keeps `clearance_nm`
from tracks, vias, pads, arcs, fills and regions on that layer (also the net's own,
such as a pull-up pad on the track), from
keepouts and from the board outline; polygon copper is not an obstacle (it is
repoured). The new tracks carry one etch tuning ownership index per net, so a
later call re-measures them: `retune` restores the straight track in place and
fits a new accordion, `remove` restores the straight track when that alone meets
the target. A replaced track that another owner listed (for example a
`pcb.routing.topology` route) is flagged `replaces_owned_track`: that desired
state still contains the straight track. Apply is hash-bound and refuses when any
target is blocked. It runs a batch DRC (`drc`, default true), writes the tracks,
repours polygons on the touched layers (`repour`: `auto|never`), saves, reopens,
reads the routed length back (must be within tolerance), re-plans (must be all
`noop`) and runs the DRC again: any rule with more violations than before, a
length outside tolerance or a non-empty re-plan restores the original file
(`PCB_TUNING_ROLLED_BACK`). Altium's native accordion smart union
(`CreateSmartUnion(eAccordion)`) can be created and registered through the public
interfaces and survives save/reopen, but it generates no meander tracks and does
not change the routed length outside the interactive tool, so etch does not use it.

`pcb.routing.interactive.inspect` (read-only) reports the interactive router's public preferences: the typed
legacy conflict mode (`IPCB_SystemOptions.InteractiveRouteMode`: ignore, walkaround or push), the corner style
(`IPCB_InteractiveRoutingOptions.PlaceTrackMode`) and the router-related exported option keys. The conflict mode of
a live routing session (including hug-and-push and stop-at-first) is not in any public option export.

`pcb.routing.process.apply` runs one of Altium's router commands as a process call on a selection that etch makes
through the API. It sends no keyboard or mouse input. `operation` is `fanout` (`component`: one designator,
`PCB:Fanout Action=Selected`), `activeroute` (`nets`: 1 to 8 net names; their unrouted connections are selected,
`ActiveRouteOptions:ActiveRouteCmd Action=SelectedPrims`), `gloss` or `retrace` (`route_id`: the owned copper of an
earlier call, `Track=True`). It also takes `path`, `expected_sha256`, `managed_prefix` and `id`. It runs only on a
governed candidate path. New tracks, arcs and vias become `<id>/<n>` in the topology ownership band of
`managed_prefix`. Copper of other nets, or owned copper of another prefix, that the command changed fails the call
unless `allow_other_copper_changes` is true. For gloss and retrace the result reports how many owned items are still
present. A command that changes no copper fails with `ROUTER_NO_EFFECT` (422). A gloss or retrace that only removes
copper (a retrace drops a sliver an earlier gloss left) is applied with nothing created (`removed_only: true`) when
every removed item is owned by `managed_prefix` and on the selected nets; any other removal without new copper stays
`ROUTER_CREATED_NO_COPPER`. `split_indices` maps each earlier-owned ownership index that now has more than one piece
to its piece count (read back after reopen). etch does not merge the pieces; re-plan with `route plan/apply
--replace` when it matters. The board is then saved, closed and reopened, the adopted copper is read back, and a batch DRC runs before
and after: added violations fail the call unless `allow_drc_delta` is true. Any failure restores the original file
(`PCB_ROUTING_PROCESS_ROLLED_BACK`). Whole-board commands (Situs, route all, fanout all) cannot be reached.

Governed candidate paths are below `C:\Etch\canaries\` or `C:\Etch\candidates\`, or below the calling instance's
own `<work root>\canaries\`. That last form must be a plain absolute path with no `..`, and no folder on the way may
be a junction or symbolic link. Every other path is refused with `GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED`.

`pcb.xsignals.plan/apply` read and write native xSignals (Altium's board pin pairs, `IPCB_PinPairsManager`).
`pcb.xsignals.plan` without a request lists every xSignal (name, pins as `designator-pad`, nets, routed length,
broken flag) and every xSignal class, plus the board's rule system (`classic` or `constraint_manager`); `limit`
(200) caps the list and sets `truncated`. A request is any mix of:
`xsignals: [{name, pins: ["U1-5", "X1-133", ...], present (true)}]` (a known pin set under a new name is a
rename; a known name with other pins is a replace; `present: false` deletes),
`between_components: [{source, destinations, nets, name_template ("{source}_{destination}_{net}")}]` (one xSignal
per net joining exactly one source pad to exactly one destination pad; nets with more pins on either side are
listed under `skipped` with reason `multi_pin_net`) and `classes: [{name, members, present (true)}]` (exact member
sets of xSignal classes). A pin may belong to several xSignals (fly-by buses). The plan lists
create/rename/replace/delete/noop per xSignal and create/update/delete/noop per class, with `blockers` (unknown
pins, duplicates). `pcb.xsignals.apply` takes the same request plus `expected_sha256` of the PcbDoc
(`409 NATIVE_STATE_STALE` otherwise), backs the file up, applies, saves, reopens and re-plans to empty
(`replan_change_count: 0`), else restores the file. It works on classic and Constraint Manager boards and never
converts between them. Paths through series parts (Altium's xSignal wizard) are not created: `between_components`
follows direct nets only. The `design.pcb` resource `from-to` (formerly `xsignal`) is a different object: a
native From-To.

`pcb.diff_pairs.plan/apply` make native differential pairs from nets.
`patterns: ["_P/_N", "+/-", "_DP/_DN", ...]` (any two different suffixes joined by
`/`) pair every net that ends with the first suffix with the same stem plus the
second; the pair is named after the stem (`USB_D+`/`USB_D-` gives `USB_D`).
`pairs: [{name, positive_net, negative_net, present (true)}]` adds explicit pairs
(name optional when a suffix rule names it) or, with `present: false`, deletes a
pair by name or by both nets. Explicit entries win over pattern matches; with
patterns, delete by the nets or by the pattern's name so the re-plan stays empty.
`class_name` collects the desired pairs in one differential-pair class (members
of deleted pairs leave it, other members stay). Names compare case-insensitively.
The plan is read-only: `create|update|delete|noop` per pair (`update` reasons
`name` (an explicit name renames), `polarity` (swapped legs), `nets`), the class
change, `unpaired_candidates` (look-alike net pairs under the three standard
rules plus the requested ones that no pair covers), `single_legs` (a suffix net
whose partner is missing) and `blockers` (`NET_NOT_FOUND`, `PAIR_NETS_IDENTICAL`,
`PAIR_NAME_REQUIRED`, `NET_IN_TWO_PAIRS`, `DUPLICATE_PAIR_NAME`,
`NET_ALREADY_PAIRED`, `PAIR_NAME_TAKEN` for a pattern name held by another pair,
`PAIR_BOTH_KEPT_AND_DELETED`). `pairs` reports every native pair with its nets,
classes and the dominant Differential Pairs Routing rule
(`FindDominantRuleForObject`: name, scope, enabled, width/gap on the first signal
layer, impedance) plus findings `PAIR_RULE_MISSING`,
`PAIR_RULE_DEFAULT_SCOPE_ONLY` (only the board-wide `All` rule applies),
`PAIR_RULE_DISABLED` and `PAIR_RULE_NOT_FROM_IMPEDANCE_PROFILE` (the stack has
differential impedance profiles but the rule is not impedance-driven). Apply
takes `expected_sha256` (the plan's `sha256`), refuses a blocked plan
(`DIFF_PAIRS_PLAN_BLOCKED`), returns `noop` when nothing changes, otherwise
writes the pairs (`PCBObjectFactory(eDifferentialPairObject)`,
`IPCB_DifferentialPairHelper.SetState_PositiveNet/NegativeNet`) and the class,
saves, reopens and requires an empty re-plan; any failure restores the backup
(`PCB_DIFF_PAIRS_ROLLED_BACK`). Pair rules themselves are set with
`pcb.rules.apply` or `pcb.routing.constraints.apply` (scope
`InDifferentialPairClass('<class>')`). A P/N swap at a connector pin is a pin swap
(`design.annotation_swap.apply`); schematic diff-pair directives reach the board
through the ECO (`pcb.eco.plan`).

#### Spec-driven stitching and shielding (`etch pcb stitch`)

`etch pcb stitch plan|apply|remove` is the etch-owned alternative: a deterministic
planner in the etch client decides every via position from a spec, and the vias are written
as etch-owned routes. No new host action is involved; the planner reads
`pcb.copper.inspect` (pads, vias, outline, polygons, regions, fills, tracks, arcs),
`pcb.routing.topology.inspect` (the vias the group owns now), `pcb.board_setup.inspect`
(clearance and polygon-connect rules) and `pcb.mcad.inspect` (component bounds), and
checks that the PcbDoc hash did not change while it read them.

Spec (JSON or YAML): `net`, `prefix` (managed prefix, default `stitch-<net>`),
`via: {diameter_mm, hole_mm, start_layer ("Top Layer"), stop_layer ("Bottom Layer")}`,
`stitch: {region ("pour" | "board" | {polygon: NAME} | {points_mm: [[x, y], ...]}),
pitch_mm, pattern ("grid" | "staggered"), origin_mm ([0, 0])}`,
`shield: [{net, pitch_mm, offset_mm (widest track half width + clearance + via radius),
layers (all), sides ("both" | "left" | "right")}]` (deprecated: each row becomes a
`pcb.via_fence` fence generator, see below; `snap_mm` is accepted but ignored for one release),
`clearance_mm` (default: the largest enabled clearance rule), `edge_clearance_mm`
(0.5), `courtyard_clearance_mm` (0.25), `min_spacing_mm` (via diameter + clearance),
`present` (true; false plans the removal). Coordinates are mm from the board origin.

A via is kept only when its pad plus 0.3 mm lies in poured copper of its own net on
every copper layer it spans (the union of the pour's pieces: Altium returns a pour as
tiles with shared seams; internal planes are skipped), it keeps the clearance from
every other pad, track, arc, via, region, fill and other-net pour, from keepouts
(regions, fills, lines; keep-out layer or a spanned layer), from the component bounds
(`pcb.mcad.inspect`, pads and body without the text) and from the board edge, and it
keeps `min_spacing_mm` from the vias placed before it (shield rows first, then the
grid). Grid points are snapped to the board origin at the pitch. Shield rows are planned
by `pcb.via_fence.plan` (generator id `shield-<net>` or `shield-<net>@<layer>`, prefix
`<prefix>-fence`); their sites are reserved before the grid is spaced, and the apply
order is grid vias, then `pcb.via_fence.apply`; each write repours what it touched.

The plan (`org.etch.pcb-stitch-plan`) records the source path and SHA-256, the
normalized spec, the desired vias with their route ids (`<net>@<x_nm>,<y_nm>`, a
`#k` suffix only when two ids would share a 16-bit ownership item), the change list
against the owned vias (`create`, `delete`), skip reasons, warnings and `plan_sha256`
over its content. `apply` refuses a changed plan or a PcbDoc whose hash moved since
the plan, sends the whole desired set to `pcb.routing.topology.apply` under the
managed prefix (kept vias are `noop`, unwanted owned vias are deleted; backup,
rollback and save/reopen readback as for every routing apply) with the route-apply
guard (`repour` `touched`, `drc` true): only the poured, unshelved pours whose box (plus
the board's largest clearance) overlaps an added or removed via are repoured, on every
layer for a through via, and a write whose DRC has rows the original did not have is
restored byte-exactly and refused (`ROUTING_DRC_REGRESSION`, `VIA_FENCE_DRC_REGRESSION`).
The result carries `guard`, `repour` (`mode`, `repoured_count`, `untouched_count`,
`repoured` pour names, `skipped`) and `drc` (`before`, `after`, `added_count`,
`removed_count`, `allowed_new`), and the same under `fence` for the fence write.
`--repour-all` repours the whole board (the old behaviour), `--no-repour` none,
`--no-drc` skips the gate. The grid and the fence are two writes: when the fence is refused
after the grid went in, the grid write is undone (its created vias re-read and removed by
ownership index, the same pours repoured, then DRC count and touched-scope IR hash checked
against the pre-apply board), so the apply fails as undone with the board as before; only
when that check fails does it fail as `PARTIAL_APPLY` (grid without fence; the error
carries the `remove` command). An empty plan is a
`noop` without a host write. `remove --net GND [--prefix P]` plans and applies the
empty set: every via of the group goes, nothing else.

Re-planning the applied board gives an empty plan; after a pour change it only adds
or removes the difference. Own vias are not obstacles, and the relief voids the
repour cut around them count as copper. Use a direct-connect polygon-connect rule
for vias (`scope1` `IsVia`, `connect_style` 1): with thermal reliefs a via's void can
merge with a neighbouring clearance void or open the pour's edge, so the copper a
re-plan sees differs from the copper the first plan saw. The plan warns when the
board has no such rule.

PCB designators are hidden by default (H187). `pcb.eco_from_schematic` and
`design.snippet.place.apply` hide the designators of the components they create
(snapshot of component keys before the native create, `SetState_NameOn(false)` on the
new ones before the save); pass `show_designators: true` to keep them shown. A
`design.pcb.apply` component overlay for `designator` without `visible` means hidden
(`comment` keeps its old default, shown). `pcb.silkscreen.plan/apply`
`designator_visibility: hidden|shown` sets the visibility of all or the named
`components` (unknown name: 404 `COMPONENT_NOT_FOUND`; other values: 400
`DESIGNATOR_VISIBILITY_INVALID`); apply reads it back after save/reopen
(`SILKSCREEN_READBACK_MISMATCH` on a residual). Absent = no visibility change. Auto
placement skips hidden designators.

The creation-site default comes from the drawing profile (H188): rule
`board.designator.visible` (etch-default `false`), overridable by a user profile
(`extends: etch-default`, `.etch/profile.json`, `--drawing-profile`,
`ETCH_DRAWING_PROFILE`). When a call to `pcb.eco_from_schematic`,
`design.snippet.place.apply`, `pcb.room.apply` or `pcb.room.verify` has no
`show_designators`, the bridge sets it from the active profile and adds
`designator_profile: {name, hash}` to the reply; an explicit `show_designators` wins
and no profile is echoed. The room overlay (the component overlay `designator`
without `visible`) follows `show_designators`; `pcb.room.apply` and `pcb.room.verify`
take the same parameter, so apply and its readback agree. `pcb.silkscreen.apply` is
not a creation site.

`pcb.silkscreen.plan/apply` set designator and comment autoposition (`designator`
/ `comment`: `manual|top-left|center-left|bottom-left|top-center|center|
bottom-center|top-right|center-right|bottom-right`) for all or the named
`components` (`autoposition_route`: `change` = `ChangeName/CommentAutoposition`,
default; `set` = set the anchor and call `AutoPosition_NameComment`), and
optionally run Altium's silkscreen clipping (`clip: {distance_to_mask_nm,
minimum_length_nm, distance_to_board_nm, move_text, include_locked, use_rules,
silk_regions: none|clip|move (default clip)}`) through
`IPCB_SilkscreenClipperSettings` and `ClipSilkscreenObjects`. Apply reads the
autoposition back after save/reopen. Altium's autoposition does not avoid other
silk: on a dense board it can add silk-to-silk violations, so run DRC after it (or use `auto`, below). Routing also includes typed per-layer
width/differential-pair/length constraints, electrical-length and skew reports
(including native pin-package contributions), endpoint-identified native
From-To/xSignal intent and class/rule bindings, fanout policy, gloss and
validation. From-To `UniqueID` is not durable in the installed native model;
ordered component-pad endpoints are authoritative. Routed/tuning geometry is
always observed and never adopted or written by the state engine.

`pcb.copper.inspect` (read-only) returns bulk copper geometry for a whole board
in millimetres. `frame` picks the coordinate frame for every `x_mm`/`y_mm`,
outline point and `region_mm`: `board` (default; native coordinate minus the
board origin, `board_origin_nm` in the header) or `absolute` (native PCB
coordinate, the frame of `pcb.query` bounds); the header echoes `frame`.
Pads: centre, pad layer (`side` top/bottom/multilayer), `layers` = the signal
layers the pad has copper on (never plane layers); for plated through-hole pads
every plane layer goes to `plane_layers` only (the plated hole passes through;
connection vs antipad is not determined); a layer whose removed-pad flag or
size getter failed is listed in `unknown_copper_layers`, never in `layers`;
shape and size of
the first copper layer plus `layer_overrides` where another layer differs;
layers with no pad copper (native removed-unused-pad flag, or size 0 x 0 such
as NPTH) are listed in `no_copper_layers` (flag-removed ones also in
`removed_pad_layers`) instead of `layers`; native pad `mode` + `mode_name`,
rotation, hole (diameter, slot length, round/square/slot, plated), net,
owning designator and pin. Vias: centre, diameter, hole, `high_layer` (top-side
end, IPCB_Via.HighLayer) and `low_layer` (bottom-side end) as in
`pcb.advanced.inspect`, `layers` = spanned signal layers with copper (removed
pad layers and layers whose removed-pad getter failed are left out; the latter
go to `unknown_copper_layers`), `plane_layers` = spanned plane layers (hole
passes through; connection vs antipad not determined),
`no_copper_layers`/`removed_pad_layers`.
Outline: segments (line/arc), closed contours, `bbox_mm`/`size_mm` (from the
contours, else from line vertices and the true arc extent; `bbox_source`) and
`cutouts` (board-cutout regions). Cutout candidates that are one of the board's
planning regions (COM identity in `IPCB_BoardEx.BoardRegionManager`), or whose
main contour's bounding box equals the board outline within 10 um AND whose
shoelace area is >= 99 % of the outline's outer-contour area (they would remove
the whole board), are not dropped silently: they are listed in
`excluded_cutouts` with `reason`, `layer`, `owner` (ecad/mcad), `object_id`,
`point_count` and `unavailable`. A kept cutout whose bounding box equals the
outline (an edge-touching real cutout) carries `outline_sized_bbox: true`;
without outline contours no cutout is excluded by size. Filters: `layers`
(matches objects with copper on a named layer, i.e. the `layers` field;
`plane_layers` and `unknown_copper_layers` are not matched), `nets`,
`designators` (pads only; vias never match), `region_mm` `[x1,y1,x2,y2]` (centre inside, in the
chosen frame), `include` (`pads`, `vias`, `outline`) and `limit` (per kind,
default 20000) with `truncated`/`truncated_kinds`. Native sentinels and failed
pad/via getters (designator, pin, net, unique id, location, rotation, layer,
mode, per-layer size, removed flag, hole, via size/hole/high/low layer) and
failed outline/cutout-contour/board-region getters become `null` with an
`unavailable` entry (`field`, `reason`); no value is invented. Cutout identity
getters (unique id, layer, owner, object id) are not guarded: a COM failure
there fails the call. Top level: `counts.rows_with_unavailable` and
`unavailable_fields` (`<kind>.<field prefix>` -> count, kinds pads, vias,
outline, cutouts), tallied over every row read before filters; both 0/empty
means no getter failed. If the source hash or the document modified flag
changes the action fails with `READ_ONLY_COPPER_INSPECTION_MUTATED_FILE` and
leaves the flag as found (it is never reset, so the change stays visible in
Altium). `read_only_unchanged` is `true`, or
`"unverified_document_already_modified"` when the document was already
modified before the call (only the file hash is then verified).
This is the shared read-only document guard (see "Read-only document guard").
Polygons, regions and fills are not part of this action yet.

Poured copper, regions and fills (schema 1.3.0; 1.4.0 adds pad `offset_mm`, plane voids, topology checks) are opt-in through `include`
(`polygons`, `regions`, `fills`; the default include stays `pads`, `vias`,
`outline`, so existing callers get the same result). `polygons`: name,
layer, net, `pour_index`, `polygon_type`, `hatch_style`, `outline.segments` as
drawn, and the poured copper as `pieces` (one per child region of the polygon
group, `contours` with `hole` flags, `area_mm2` = outer minus holes) plus
`poured_area_mm2`, `bbox_mm` and `child_counts`; poured tracks/arcs of hatched
pours are counted and named in `unavailable` (not converted). `pour_state` is
`poured`, `needs_repour` (not poured, CopperPourInvalid or in repour: pieces
are the copper as last poured) or `shelved` (no copper); etch never repours.
`regions`: copper-layer regions that are not polygon children and not board
cutouts (`counts.regions_skipped` counts `polygon_owned`, `board_cutout`,
`non_copper_layer`), with `kind` (`region`, `polygon-cutout`, `named-region`,
`cavity`), `copper` (false for keepouts and non-copper kinds), `keepout`,
`owner` (`free`/`component`), `designator`, contours and area. `fills`: the
native X1..Y2 corners rotated about their centre, as one 4-point contour.
Filters on these kinds: `layers` = the object's own layer, `nets`,
`designators` = owning component (polygons never match), `region_mm` = contour
bounding-box intersection (contours are not clipped). `simplify_mm` (RDP
tolerance) and `max_contour_points` (tolerance doubled from 1 um until the
contour fits, up to 10 mm) change only these contours; every simplified
contour carries `simplified_from_points` and `simplify_tolerance_mm`, the
top-level `simplification` block states the totals, and areas always come
from the unsimplified contours. Use `artifact_path` for large results.
`etch pcb copper-at` answers "is this pad covered by net X copper on layer L" from
a saved result (see below).

Schema 1.4.0 additions: pads state `offset_mm` (copper offset from the hole in
the pad's own frame, from `XPadOffsetOnLayer`; only when non-zero, also per
`layer_overrides` entry). On a plane layer (`layer_stack` kind `plane`) regions
and fills are voids of the negative plane: `copper=false` with `copper_note`.
`bbox_mm` always comes from the unsimplified contours; polygons also carry
`outline_bbox_mm` (drawn outline extent), used by `region_mm` when a polygon has
no poured pieces (shelved/unpoured). After simplification every hole is checked
(area > 0, every vertex inside an outer contour of its piece): violations are
flagged `topology_violation` and counted in `simplification.topology_violations`;
topology is checked, not guaranteed. `pour_state` comes from Altium's own
`Poured`/`CopperPourInvalid`/`InRepour`/shelved flags (etch does not re-check the
pour geometry); a failed shelved getter with `Poured=false` gives `unknown`.
Regions/fills whose layer getter fails are skipped as `layer_unavailable` (not
`non_copper_layer`). Filter errors (400): `FILTER_ARRAY_REQUIRED`,
`REGION_INVALID`, `INCLUDE_UNKNOWN`, `LIMIT_INVALID`, `FRAME_INVALID`,
`SIMPLIFY_INVALID` (`simplify_mm` not a number in (0, 10]) and
`MAX_CONTOUR_POINTS_INVALID` (`max_contour_points` not an integer 4..cap).

#### `etch pcb copper-at`

Untested: the handling of pad copper offsets (`offset_mm`) and pad rotation
has no test on a real board yet; check verdicts for offset or rotated pads
against a render before relying on them.

`etch pcb copper-at RESULT.json --pad U500-21 --layer L2 --net GND` reads a saved
`pcb.copper.inspect` result (include `pads` + `polygons`, `regions`, `fills`), no
host. Verdicts: `solid`, `partial`, `none`, or `indeterminate` with
`indeterminate_reasons`. Principle: never a confident wrong verdict, so it is
`indeterminate` whenever the input could hide target-net copper: a missing area
kind, truncated polygons/regions/fills, a `designators` filter (drops all pours),
a `nets` filter without the net, a `layers` filter without the layer, a pad
extending beyond `region_mm`, regions/fills with unreadable layer/net/kind/
contours, a hatched or unreadable target-net pour on the layer, a plane layer,
simplification topology violations, a pad with no/unknown copper on that layer,
a through-hole pad on a layer it has no copper on, or an unsampled pad shape
(custom), a pad position/size/offset that is null, a net that is in no row of
the result, or a simplified contour edge within its simplification tolerance of
the pad. The pad's shape/size/offset on the layer come from `layer_overrides`;
an SMD pad asked about another layer is indeterminate unless `--project` is
given, which projects it (`projected: true`, warned: copper under the pad).
Rectangular pads are sampled exactly, round pads as a circle/stadium (obround),
rounded-rectangular/octagonal pads between the inscribed stadium and the
bounding box (indeterminate when they disagree). An exact edge test backs the
grid: a target-net contour edge crossing the pad that separates covered from
uncovered copper anywhere inside the pad (each edge is split at its crossings
with the other target-net edges and every piece tested) turns a sampled `solid`
into `partial` (holes/slits smaller than the grid), any target-net edge inside
the pad turns `none` into `partial` (`edge_inside_pad: true`). Tolerance: the
outline points and the edge test use the pad shape inset to 99 %, so an
uncovered strip narrower than 0.5 % of the pad size along a pad edge is not seen. Several pads with the same DESIGNATOR.PIN are each
reported under `pads`; the verdict is indeterminate if any is, partial when
they differ. `scope` states what is counted (polygon pieces, copper regions,
copper fills) and what never is (tracks, arcs, pads, vias); a shelved target
pour is warned about. It measures coverage, not connectivity (thermal reliefs
read partial). Input errors (no pads, pad not in the result, malformed pad
reference, a net that differs from a result net only in case) exit 2 with
`COPPER_AT_INPUT_INVALID`.

`pcb.planes.inspect/apply` manages internal-plane net assignments and the nets
of split-plane regions. Altium derives the split planes of an internal plane from
the split lines (tracks) drawn on that plane layer and rebuilds them on every
open, so a split plane written directly is not saved: `split_planes` is refused
before anything is written (`SPLIT_PLANE_NEEDS_SPLIT_LINES`). Draw the split
boundary with `pcb.routing.topology.apply` (tracks on the plane layer, width =
the split clearance, no net); after the save Altium has a region inside and the
rest of the plane outside, both on the plane net. `split_region_nets: [{layer,
at_nm, net_name}]` then sets the net of the smallest derived region that
contains `at_nm` (`SPLIT_REGION_NOT_FOUND` if none does); the net survives
save/reopen and a second apply is a noop. `pcb.planes.inspect` lists the derived
regions (`unique_id` null, `ownership_index` 0) with their nets and outlines.
An internal-plane assignment (here or through `design.pcb.apply`) also gives the
plane net to the derived region(s) of that layer: the one region of a layer without
split lines, else the regions on no net or on the old plane net; a layer already on
its net still repairs its regions (`op: assign-regions`).
`pcb.teardrops.inspect/apply` manages reviewed explicit contours as native,
net-bound copper `IPCB_Region` objects. Altium's registered teardrop command and
primitive TearDrop bit did not expose durable typed save/reopen state, so they
are rejected rather than reported as supported. Two counts differ: apply's
readback `native_count` is the owned regions found after the reopen, while
inspect's `native_teardrop_count` is the primitives carrying Altium's TearDrop
flag that etch does not manage, so etch teardrops count in `teardrop_count`.
`pcb.testpoints.inspect`,
`allocate` and `validate` use native fabrication/assembly pad/via flags,
physical side accessibility, style/usage rules and optional native DRC.
An `allocate` or `teardrops.apply` whose items are all already in place returns
`status: "noop"` and writes nothing (the file keeps its hash). `teardrops.apply`
repours pours on touched layers (`repour: "auto"|"never"`) and, with `drc: true`
(default), runs the native DRC before and after; any new violation restores the
original and fails with `422 TEARDROP_DRC_REGRESSION`. `pcb.testpoints.release`
clears flags given rows of the allocate result's `chosen` list (net, x/y, side,
optional family/ownership index); a row with no single matching pad/via refuses
the whole call (`409 TESTPOINT_RELEASE_REFUSED`, nothing changed), and rows whose
flag is already clear are no-ops. Limit: Altium stores only the flag, with no
etch mark, so release cannot tell a flag a human set on the same pad/via from
one etch set; it trusts the allocate receipt.

`pcb.drill_pairs.inspect/apply` covers regular, microvia, backdrill and
counterhole layer-pair topology. Apply supports merge and explicitly authorized
replace modes, requires native substack identities (every pair in `pairs` needs a
non-empty `substack_ids`, otherwise `400 DRILL_PAIR_SUBSTACK_REQUIRED`; take the ids from
`pcb.drill_pairs.inspect`), and verifies layer span,
type, backdrill state, inversion and substack membership after reopen. Altium's
platform-required full-stack regular pair is preserved during replace. Replace
refuses, before the backup, to drop a regular or microvia pair whose span vias
still use (`409 DRILL_PAIR_IN_USE`, `details.pairs` lists each pair with its
`via_count`): AD26 re-creates the pair of every used span on save, so such a
removal could never persist. Keep the pair in `pairs` (same span, any layer
order) or move the vias first (`pcb.via_types.apply` `assign`). The
per-pair plot flags are inspection-only because Altium normalizes them to
output-owned state.

Pad/via libraries (read-only). `library.pvlib.inspect` `{path}` opens a file-based `.PvLib` (document kind
`PVLIB`), lists its templates (`name`, `template_id`, `kind` pad|via, `revision_id`, `library_id`, `hole_nm`,
`diameter_nm` or `size_x_nm`/`size_y_nm`, `template_sha256`), hashes the file before and after and closes the
document when it opened it (`PVLIB_NOT_FOUND`, `PVLIB_OPEN_FAILED`, `PVLIB_DOCUMENT_UNAVAILABLE`).
`pcb.padvia_links.inspect` `{path, limit?}` reports each pad and via template link as `linked`, `unlinked`,
`out_of_date` (link revision differs from the board template's revision) or
`missing_template`, with per-template counts; `links` lists up to `limit` (default 200) linked rows. Neither
installs, uninstalls or edits a library.

`library.pvlib.export` `{source, out_dir, if_hash, if_absent?, name?}` (write) copies every template of a board's
pad/via library (`IPCB_Board.PadViaLibrary`) into a new `.PvLib` `<out_dir>/<name>.PvLib` (`name` defaults to the
source stem). `if_hash` (sha256 of the source `.PcbDoc`, as `"sha256:<hex>"` or bare hex, any case) is required; the source is opened read-only,
hashed before and after (`PVLIB_EXPORT_SOURCE_HASH_MISMATCH` 409, `PVLIB_EXPORT_SOURCE_MUTATED` 500) and closed
again when the call opened it, on refusals (`PVLIB_EXPORT_NO_TEMPLATES` 422) as well. Altium creates the document (`OpenNewDocument` kind `PVLIB`), adds each template
with `IPCB_PadViaLibrary.AddTemplate_1`, safe-saves it, closes, reopens and reads it back; a missing template
fails with `PVLIB_EXPORT_READBACK_MISMATCH` and any failure deletes the new file. An existing target fails with
`PVLIB_EXPORT_TARGET_EXISTS` unless `if_absent` is true (`status: "exists"`). Other errors:
`PVLIB_EXPORT_SOURCE_NOT_FOUND`, `PVLIB_EXPORT_NAME_INVALID`, `PVLIB_BOARD_LIBRARY_UNAVAILABLE`,
`PVLIB_EXPORT_NO_TEMPLATES`, `PVLIB_EXPORT_SAVE_REJECTED`. The receipt lists `templates` (name, kind,
`template_id`, `revision_id`, `template_sha256`), `sha256` of the new file and `source_sha256`.

`pcb.via_types.inspect/plan/apply` manages via types: `create` `{start_layer,
stop_layer, kind}` (kind regular, microvia or backdrill), `from_used` (one type per
used via span without a type) and `assign` (`net` or `at_mm`, plus `start_layer` and
`stop_layer`). Test-only `fault_after: "save"` on `pcb.via_types.apply` forces a fault
after the native save/reopen (`PCB_VIA_TYPES_ROLLED_BACK`, native code
`VIA_TYPES_FORCED_FAULT`); the 422 carries `rollback` `{expected_sha256,
restored_sha256, byte_exact}`, and a restore that does not hash to `expected_sha256`
is `500 ROLLBACK_FAILED`. Example params: `{"path": "<board>.PcbDoc",
"expected_sha256": "<sha256>", "create": [{"start_layer": "TopLayer", "stop_layer":
"BottomLayer"}], "fault_after": "save"}`. `pcb.holes.inspect` reads per-hole back drilling, pad and via
counterholes and the back-drilling rules. Per-via back-drill state is read-only;
back drilling is set by a via type of kind backdrill plus a `pcb.rules.apply` rule of
kind `back-drilling` (`stub_nm`, optional `oversize_plus_nm`/`oversize_minus_nm`).
`pcb.counterholes.plan/apply` sets counterbore (`diameter_nm`, `depth_nm`) or
countersink (`diameter_nm`, `angle_degrees`) on pad holes, top or bottom; targets are
`pad` (`designator-pad`) or `at_mm`. `at_mm` is `[x, y]` in board millimetres from the
board origin, the `pcb.copper.inspect` frame. Via counterholes are read-only. AD26
stores counterhole sizes with a loss of about 2e-6 relative, so re-plan compares
sizes within 1 um. AD26 adds a net-less via-kind drill object per pad counterhole;
etch treats it as part of the pad (`counterhole_drill` on the `pcb.holes.inspect` pad
row) and leaves it out of every via list and count. Apply repours the polygons when
the board has any, then compares DRC before and after save/reopen: a new violation
rolls back byte-exact (`PCB_COUNTERHOLES_ROLLED_BACK`, native code
`COUNTERHOLE_DRC_REGRESSION`, counts in `native_details.drc`). On boards whose pours
do not clear pads, a repour alone adds shorts, so apply compares against a repoured
baseline: it repours the open board before the edit (in memory; the file stays the
backup), runs DRC there and refuses only on violations above that baseline. The
receipt carries `repoured`, `drc` (`violations_before`, `violations_repoured_baseline`,
`violations_after`, `compared_against`, `repour_only_by_violation`, `new_by_violation`)
and `native.counterhole_list_from`.

`pcb.embedded_components.inspect` (read-only, `path`) reads embedded-component data: per
signal layer the stack `component_placement` (None/BodyUp/BodyDown) and whether it is an
inner layer, regions of kind Cavity (board-level and footprint-owned: `unique_id`,
`owner_designator`, `owner_source_designator`, `layer`, `cavity_height_mm`,
`is_embedded_component_cavity`) and the components placed on inner signal layers
(`designator` = the component's own designator text, unique per channel;
`source_designator` = the schematic source designator, repeated on multi-channel parts;
`flipped` (native FlippedOnLayer or mirrored designator text, result 1.2.0) = the part is mounted
body-down on its layer, as `embed_component` sets it for a BodyDown target; AD26 resets
FlippedOnLayer to false after save/reopen, while the mirror that FlipComponent gives the
designator text stays). Bytes and the modified flag are guarded
(`EMBEDDED_COMPONENTS_INSPECT_MUTATED_FILE`). Placement round trips are semantic, not byte-exact:
the apply readback after save/reopen is an empty native re-plan of the requested state, not a
PcbDoc byte compare (byte-exact applies only to the rollback restore).

`pcb.embedded_components.apply` (mutating; `path`, `if_hash` = lower-case sha256 of the PcbDoc,
`operations`, optional `fault_after`) runs 1..64 operations in order:
`{"op": "set_component_placement", "layer", "placement": "None"|"BodyUp"|"BodyDown"}`,
`{"op": "embed_component", "layer", "designator"}` (the component's own designator; flipped
when the target side differs) and `{"op": "add_cavity", "layer", "points_mm": [[x, y], ...],
"height_mm"}` (a board-level region of kind Cavity). Every layer must be an inner signal layer;
embed and cavity need a placement other than None (after earlier operations of the same call).
Refusals before any change: `EMBEDDED_LAYER_NOT_SIGNAL`, `EMBEDDED_LAYER_NOT_INNER`,
`EMBEDDED_TARGET_PLACEMENT_NONE`, `EMBEDDED_LAYER_HAS_COMPONENTS` (None on a layer with parts),
`CAVITY_HEIGHT_INVALID` (<= 0 or above the thickest adjacent dielectric),
`CAVITY_OUTLINE_INVALID` (< 3 points, zero area, self-crossing), `EMBEDDED_COMPONENT_NOT_FOUND`,
`EMBEDDED_COMPONENT_AMBIGUOUS`, `EMBEDDED_PLACEMENT_INVALID`, `EMBEDDED_OPERATIONS_INVALID`,
`NATIVE_STATE_STALE` (if_hash). Operations the board already satisfies are skipped; none left =
`status: noop` (no save). Otherwise backup, PreProcess/change/PostProcess, save, close, reopen and
a native re-plan that must be empty; a non-empty re-plan restores the backup byte-exactly and
fails 500 `EMBEDDED_APPLY_READBACK_MISMATCH` (`fault_after: "readback"` forces this path as a
rollback canary); any other failure restores and fails `EMBEDDED_APPLY_ROLLED_BACK`. Footprint-owned
(PcbLib) cavities are not written.

`pcb.board_regions.inspect` reads rigid-flex board regions (name, layer sub-stack,
flex, priority, 3D lock, bending lines), the outline split lines and the layer
sub-stacks. `pcb.board_regions.plan/apply` take `split_lines` (the full desired set,
board-origin `from_mm`/`to_mm`) and/or `regions` `[{at_mm, layer_stack}]` (sub-stack
name or id); apply creates split lines (Altium rebuilds the board regions when the
saved board is reopened), assigns sub-stacks, then saves, reopens and re-plans to
empty. Deleting works as a delete-all (`split_lines: []`, the apply rebuilds the
regions). Refused at plan time: a delete that keeps or creates other lines (the
region rebuild drops them: delete all, then re-create in a second apply) and
split-line changes together with `regions`
in one request (the new regions exist only after the reopen: split first, then
assign). `layer_stacks` is the full desired set of layer sub-stacks
`[{name, flex?, layers?}]`, matched by name (a rename is a remove plus a create):
apply creates missing sub-stacks (`IPCB_MasterLayerStack.CreateSubstack`, then the
name), sets `flex`, enables/disables master layers so the sub-stack holds exactly
`layers` (physical layer names as listed by inspect, e.g. `TopLayer`, `Dielectric1`)
and removes sub-stacks not listed. Refused at plan time: removing the first (main)
sub-stack, removing one a board region still uses, unknown layer names, an empty
`layers` list and a region assignment to a sub-stack created in the same request
(create first, assign in a second apply). Inspect lists each sub-stack's layers.

`pcb.eco.preview` assigns a content-derived `difference_id` to every native
comparator result. Apply accepts stable IDs or indices plus allow/deny kind
lists, default action, maximum action count and an all-actionable requirement.
Altium still creates and performs every selected ECO; the controller never
synthesizes it.

`bom.validate` compiles the project and reconciles CSV designators, fitted/DNP
variant state, native library identities and footprints against the EDP
flattened parts. Column names are explicit and multipart identities are checked
for conflicts. `bom_path` may also be etch's own `bom.export` JSON (schema
`org.etch.bom`): each part becomes a row whose columns are the part fields in
snake_case (`designator`, `footprint`, `library_reference`, `fitted`, ...), so
the default column names match; other JSON is refused `BOM_JSON_UNSUPPORTED`. A grouped export
(`grouped=true`: empty `parts`, rows in `groups`) is refused `BOM_JSON_UNSUPPORTED`
too; export with `grouped=false` for validation. `bom_path` must end in `.csv`,
`.json`, `.txt` or have no extension: a native Altium BOM document (`.BomDoc`), a
spreadsheet or any other extension is refused `422 BOM_FORMAT_UNSUPPORTED` before
the project is opened; write the table with `bom.export` first.

`passed` and `finding_count` cover only the BOM reconciliation findings.
`violation_count` (also in `bom.export`) is Altium's compiler message count for
the project, warnings included; it is reported for context and does not affect
`passed`, so `violation_count` 1 with `finding_count` 0 and `passed` true is a
consistent result. `project.compile_diagnostics` lists those messages.

Manufacturing export formats use `outjob.run`; direct exchange export requires
an installed native server command and a fresh hashed artifact. The typed
ImporterManager ABI exposes `CreateImporterFile`, `Analyze` and `Import` for
its vendor controllers, but none claims DXF, IDF or IPC-2581. For DXF only,
Altium's shipped Teigha-backed `Altium.Dxf` parser is combined with typed IPCB
object factories. Lines, arcs, circles, points, polylines, multiline, text,
MText, ellipses, splines, trace/solid regions, hatches, exploded regions,
blocks and dimension blocks are handled; layer and unsupported-entity policy
is explicit and fail-closed by default. The disposable canary proves metric
dimensions and primitive families after PcbDoc close/reopen. No UI automation
is part of the productive path.

Physical construction is split per concern: `pcb.stackup.apply`,
`pcb.impedance.apply`, `pcb.rules.apply`, `pcb.board_shape.apply` and
`pcb.cutouts.apply` (`generated/actions.json` lists each request's params). `pcb.eco_from_schematic` is separate so schematic import
can preserve routing and placement independently of physical construction.

`pcb.stackup.apply` with a different number of rows than the board has changes the copper layer count
(STACKUP-INIT1B): rows name their layer by `layer_kind` (a new row must, e.g. `eV6_InternalPlane1` or
`eV6_MidLayer1`, else 400 `STACKUP_LAYER_KIND_REQUIRED`; a non-copper kind is 400 `STACKUP_LAYER_NOT_COPPER`)
or by the name of an existing layer. The rules are the ones `design.pcb.apply` uses (one shared helper,
`StackupTopologyPlan` + `PcbStackTopology`): ids unique (`DUPLICATE_LAYER_ID`), Top first and Bottom last
(`LAYER_STACK_BOUNDARIES_INVALID`), a layer native objects use is never removed (409 `LAYER_IN_USE` with
`layer_id`, `name`, `objects` as sorted `kind:unique_id` and `object_count`). "In use" means objects on the layer
plus blind/buried vias that start or stop on it; Altium's derived split plane of an internal plane and polygon fill (InPolygon: its pullback border tracks and fill region) are not users,
so an empty plane is removable (H215). The pull records the users per layer as
`altium.properties.layer_users` (`{"<layer_id>": [...]}`, only when there are any; readback, never a change), and
`design.pcb.plan` turns removing such a layer into a plan blocker with code `LAYER_IN_USE` and the same message.
Removing an internal plane layer deletes its split planes first (STACK-APPLY8; RemovePCBObject, then
RemoveFromStack). The pull records per plane layer `altium.properties.layer_removal` (split-plane nets with the vias
whose span crosses the plane and the Multi-Layer pads on each net; readback, ignored in diffs). `design.pcb.plan`
lists them in `operation.layer_removals` (`layer_id`, `name`, `split_plane_count`, `split_plane_nets`) and adds a
plan warning `LAYER_REMOVE_DROPS_PLANE_CONNECTIONS` (`plan.warnings[]` with `nets[{net, vias, pads}]`,
`summary.warning_codes`): a warning, not a blocker. All three are absent when no split plane is removed.
Removing an internal plane layer is refused (STACK-REFUSE1): live, neither V7 RemoveFromStack nor a master-stack
RemoveLayer survived save + reopen (Altium restored the plane). `design.pcb.plan` blocks it with code
`LAYER_REMOVE_PLANE_UNSUPPORTED` (after `LAYER_IN_USE`; `layer_removals` and the warning stay), and
`pcb.stackup.apply` / `design.pcb.apply` refuse with 409 `LAYER_REMOVE_PLANE_UNSUPPORTED` (`layer_id`, `name`,
`fix`). Fix: remove the layer in Altium's Layer Stack Manager. Signal (mid) layers are still removable.
Apply re-checks the live board: `pcb.stackup.apply` refuses before any change; `design.pcb.apply` refuses during
the apply and rolls back (`DESIGN_PCB_APPLY_ROLLED_BACK`, rollback verified, file hash unchanged). The native stack is changed with
`IPCB_LayerStack_V7Helper` RemoveFromStack / InsertLayer / InsertInStackBelow, then names, copper and
dielectrics are set, saved, reopened and read back. The reply says `topology: "changed"` with
`layers_added`/`layers_removed` (layer kinds); same-count applies keep `preserved-exactly` and still require
the board's names.

Per-layer Width values (RULES-LAYERWIDTH): a `width` rule takes `properties.layers`, a non-empty array of
`{layer, min, preferred, max}`. `layer` is a board layer name or TOPLAYER/BOTTOMLAYER/MIDLAYERn (native layer id);
the lengths are unit strings (a bare number is `BARE_LENGTH`), each optional (an absent one keeps the layer's value).
With `layers`, `min_nm`/`preferred_nm`/`max_nm` are optional; layers not named keep their values. The values are
written through the native per-layer setters of the width constraint (never a .rul edit). Refusals before the
backup: `WIDTH_LAYERS_INVALID` (shape), `WIDTH_LAYER_NOT_SIGNAL` (plane or non-copper layer; details.signal_layers),
`PCB_LAYER_NOT_FOUND`, `DUPLICATE_LAYER`, `RULE_VALUE_OUT_OF_RANGE` (min <= preferred <= max per layer). The reply
carries `layer_widths`: every signal layer's min/preferred/max after close/reopen; a layer that differs from the
expected values (named ones as asked, the others as before) is `RULE_READBACK_MISMATCH`. `pcb.rules.export` still
reads the first layer's width only.

`pcb.rules.apply` also writes the mask and silk manufacturing rules: `minimum-solder-mask-sliver`
(`min_sliver_nm`), `silk-to-solder-mask-clearance` (`gap_nm`, optional `clearance_to_exposed_copper`) and
`silk-to-silk-clearance` (`gap_nm`). Each is a native rule object of that kind, read back after close/reopen. A new
rule takes the top priority of its kind, so a scoped rule (for example a 4 mil sliver for one fine-pitch connector)
overrides the board-wide default; a rule edited in place keeps its priority.

`pcb.rules.apply` writes Board Outline Clearance as kind `board-outline-clearance` (Altium `eRule_BoardOutlineClearance`,
Manufacturing > Board Outline Clearance) with `gap_nm`, the clearance from the board outline and cutouts to the objects
in `scope1` (B14). The value goes through the typed `RT_PCB.IPCB_BoardOutlineClearanceConstraint.SetState_Gap` (the
`PCB.*` wrapper has a getter only) and is read back with the public `GetState_Gap` after close/reopen; the pulled rule
re-applies unchanged. Only the single gap is written; per-object-type clearances (`SetClearance`) are not authored.
Scope lengths (B24): a `mil` value with at most 4 decimals is an exact Altium coordinate (1/10000 mil) and is accepted
(converted to nm by the U1 rounding rule); finer `mil` values stay refused. The board pull (`etch board pull`)
returns scope lengths with an explicit `mil` suffix in that form, so pull -> apply is identity on the stored text.
A multi-term scope (And/Or/Xor/Not) or an `InRegion*` term is applied as before but the reply carries the warning
`RULE_SCOPE_NOT_DRC_PROVEN` (B22-GUARD): prove such a scope with a DRC count on a copy (SCOPE-DRC).
It also writes the manufacturing (DFM) rules: `minimum-annular-ring` (`min_nm`), `hole-to-hole-clearance`
(`gap_nm`, optional `allow_stacked_micro_vias`), `net-antennae` (`tolerance_nm`) and `acute-angle` (`min_angle_degrees`,
0 to 180, track corners sharper than it are acid traps; optional `check_tracks_only`). Scope expressions, in-place edits,
removal, close/reopen readback and `batch_check` work as for the other kinds, and `etch board pull`/`apply` carry them
under Altium's names (`MinimumAnnularRing`, `HoleToHoleClearance`, `NetAntennae`, `AcuteAngle`). Board Outline Clearance
(`board-outline-clearance`, `gap_nm`) is written too since B14 (see the rules paragraph above) and carried as
`BoardOutlineClearance`.
Via and plane rules: `routing-via-style` (`min/max/preferred_diameter_nm`, `min/max/preferred_hole_nm`, `via_style`
through-hole / blind-buried-pair / blind-buried-any / none), `plane-connect` (`connect_style` relief / direct / none,
optional `expansion_nm`, `relief_width_nm`, `relief_entries`, `air_gap_nm`) and `plane-clearance` (`gap_nm`, the
antipad clearance of other-net vias and pads in a plane). The rules report through DRC (`pcb.drc`);
etch changes copper for a finding only through the opt-in `pcb.dfm_fix` actions below.
`expected_sha256` takes bare hex or `sha256:` + hex.
`batch_check: [kind, ...]` (rule kind names as in `rules`) puts those kinds into the board's batch DRC set (the
"Batch" column of Altium's Design Rule Checker), add-only: kinds already checked stay. The set is saved in the PcbDoc
and read back after close/reopen (`batch_added`, `batch_rule_kinds`; a missing kind fails `RULE_READBACK_MISMATCH`).
A new board's batch set leaves Component Clearance out, so a 3D collision is not drawn as a DRC violation in
Altium's view or in `render.document drc`; `batch_check: ["component-clearance"]` fixes that (the demo board does).

### DFM auto-fix, opt-in (`pcb.dfm_fix.plan`, `pcb.dfm_fix.apply`)

Never by default: a plan is read-only, and an apply needs `allow_copper_changes: true` plus the reviewed hashes.
`pcb.dfm_fix.plan` (`path`) reads the board with typed objects and the board's own rules (the dominant enabled,
in-scope Minimum Annular Ring, Acute Angle, Routing Via Style and pair Clearance rules) and returns
`org.etch.pcb-dfm-fix-plan` 1.0.0: `fixes` (safe, will be written), `refused` (a finding whose fix could create a new
problem, with `reason` and `detail`), `reported` (findings that are never fixed here), `plan_sha256`, `sha256` and
`counts`. Each row has `id`, `rule`, `rule_name`, `object` (address), `before`, and for fixes `after` and `why_safe`
(rules checked, obstacles checked, smallest clearance margin). Two fixes exist:

| Finding | Fix | Refused when |
| --- | --- | --- |
| Annular ring of a via below the minimum | grow the via land to hole + 2 x minimum (same hole, net, position) | not a simple stack, locked, above the via style maximum, or the bigger land comes closer than the pair clearance to other-net copper on the via's layers |
| Acute angle between two tracks | miter the corner: shorten both tracks by one leg (the wider track width, at most half the shorter track) and join the new ends with a chamfer track of the narrower width on the same net and layer; the new corners are (180 + angle) / 2 | anything else meets at the corner (a third track, a via, pad or copper region: `corner_shared`), a track is locked, the tracks are too short, the new corners are still below the rule, or the chamfer comes closer than the pair clearance to other-net copper |

The clearance check runs on the planned geometry: circles for vias and round pads, capsules for tracks, the poured
contours of regions and polygon pieces, and the bounding box of other shapes (conservative). The gap per pair is the
dominant native Clearance rule (a matrix rule or a pair without a rule lookup is held to the largest clearance gap on
the board). Fixes are accepted in order, and each later fix is also checked against the copper of the earlier ones.
Annular ring on footprint pads with plated holes is `reported` only (fix it in the footprint library, then update the board from the
library); hole-to-hole and net antennae findings are DRC reports only, nothing is moved.

`pcb.dfm_fix.apply` (`path`, `expected_sha256`, `expected_plan_sha256`, `allow_copper_changes`, optional
`fixes: [id, ...]`, default all safe fixes) refuses without the flag (`DFM_FIX_OPT_IN_REQUIRED`, 400, before the
document is touched), without the plan hash (`DFM_FIX_PLAN_SHA_REQUIRED`), when the file or the re-plan differs
(`NATIVE_STATE_STALE`, `DFM_FIX_PLAN_STALE`), and for an id that is not a safe fix (`DFM_FIX_UNKNOWN`). It backs the
file up, writes the fixes with typed setters (`IPCB_Via.SetState_Size` rounded up to the coordinate grid, track end
points, a new `IPCB_Track` from `PCBObjectFactory`), checks every new piece of copper against nearby copper with the
native Clearance rule (`ActualCheck`, only where the rule is enabled and in scope) before saving
(`DFM_FIX_NATIVE_CLEARANCE_FAILED`), saves, reopens and plans again: a fixed finding that is still there or any
finding that was not there before fails `DFM_FIX_READBACK_MISMATCH`. Every failure restores the backup
(`PCB_DFM_FIX_ROLLED_BACK`). The action is a normal mutating action, so the host's approval policy applies. Run
`pcb.drc` afterwards for the full batch check; polygons are not repoured.

`pcb.maintenance.run` operation `reanalyze-nets` runs Altium's net analysis (`IPCB_Board.AnalyzeNet`) for every
net and saves. A component moved through its X/Y state keeps its ratsnest connection objects at the old pad
positions, and they are saved: the board shows connection lines to places where no pad is. This operation rebuilds
them. It runs through the same copper geometry guard as every write (below), so the analysis rebuilds the connection
lines but leaves every track, arc and via as it was; the reply carries `reanalyze_geometry` and `warnings`.

Net analysis inside a write keeps the copper unchanged. `design.pcb.apply` (moved components), the room and library
updates and every writer that validates connectivity before its save run `IPCB_Board.AnalyzeNet` on the nets they
touched, to rebuild the connection lines. The analysis also re-fits track and arc joints across the whole net (track
ends move by about 0.1 um, arc angles change far from the moved part) and splits tracks at T-junctions. These writes
therefore read every track, arc and via of the analysed nets first and restore them exactly afterwards. Pieces are
paired by unique id first, then by geometry: a changed primitive gets its old state back, a piece the analysis added
is removed, and a track or arc it removed is created again with its old unique id, layer, net, union and lock (a
removed via is reported, not recreated). The copper is then read again and compared with the first read, so the
counts are verified results. The connection lines the analysis built stay. Every writer that runs the guard
(`design.pcb.apply` result and receipt, `pcb.maintenance.run`, connectivity apply, convert, primitive and topology
writes, room and library updates) reports it per call in `reanalyze_geometry`: `nets`, `copper_checked`, `restored`,
`removed_added`, `recreated` and `unrestored` (objects `{kind, net, layer, x, y, reason}`; reason `via_removed`,
`recreate_failed`, `not_verified` or `extra_piece`). Any unrestored entry adds `REANALYZE_COPPER_NOT_RESTORED` to the
reply's `warnings`; copper is never lost silently.

`pcb.maintenance.run` operation `reset-error-markers` runs Altium's marker reset (`PCB:ResetAllErrorMarkers`), which
removes every violation object on the board itself (no explicit `RemovePCBObject` first: after a large DRC that order
faulted in ADVPCB.DLL; the same path as the guard DRC and the pre-save clear), saves, closes and reopens,
and returns `removed_violation_count` and `remaining_violation_count` (re-read after the reopen). `pcb.drc` clears
violations only in memory; a violation object that was saved with the file (or copied with a board) stays and is
drawn in every view: the part goes solid green and the measured distance floats beside the board. Run it last,
before the final DRC and the renders.

Every etch save of a document runs one pre-save step (`PcbPreSave.Clear`, DRC-MARKERS-SAVE): on a PcbDoc it removes
the in-memory violation objects right before the native save, so the markers `pcb.drc` leaves for `design.show` never
reach the file. The reply of every job that saved a PcbDoc carries `cleared_violation_count` (0 when there were none).
The step uses the `reset-error-markers` sequence (`IPCB_Board.RemovePCBObject` for every violation, then the native
`PCB:ResetAllErrorMarkers`; MARKERS-FIX) and only on a board that holds violations. `cleared_violation_count` is the
count before minus the count re-read after the clear; when violations remain, the reply adds
`pre_save_remaining_violation_count` and one `pre_save_warnings` line per board (those objects are saved).
Stored violation objects therefore come only from files saved before this fix or by Altium itself;
`reset-error-markers` removes those.

`pcb.maintenance.run` operation `gloss-selected` selects by `selected_unique_ids`. Copper that etch placed has no
UniqueId, so such a selection fails (`SELECTION_REQUIRED` or `PCB_PRIMITIVE_NOT_FOUND`) with a `hint`. For that copper
send `managed_prefix`, `nets` (1 to 8) and `id` instead of `selected_unique_ids`: the call then runs the governed
gloss of `pcb.routing.process.apply` (candidate path, ownership and DRC checks, save/reopen, rollback) and returns its
result. `managed_prefix`/`nets`/`id` with another operation or together with `selected_unique_ids` fail with
`PCB_MAINTENANCE_OWNED_SCOPE_INVALID`.

`pcb.silkscreen.apply` `placements` puts designators at explicit positions:
`[{"designator": "R4", "centre_nm": [x, y], "rotation_udeg": 0, "text_height_nm": 1000000, "stroke_width_nm": 150000}]`
(rotation, height and stroke optional). `centre_nm` is the centre of the text's bounding box in board coordinates.
Each text is set to manual autoposition first (otherwise Altium puts it back on its anchor), then sized and rotated,
then moved by the difference between its bounding-box centre and the request. A row is `noop` when the text is at
manual autoposition, within 2 um of the request, with the requested rotation and size; the apply re-plans after
save/reopen and fails on any residual. A component cannot get an autoposition and a placement in the same call.

`auto` places the designators itself, clear of everything else, for all or the named `components` (an empty object
takes every default; it cannot be combined with `designator`, `comment` or `placements`):
`{"text_height_nm": 1000000, "stroke_width_nm": 150000, "rotations_deg": [0, 90], "positions": ["top", "bottom",
"left", "right", "top-left", "top-right", "bottom-left", "bottom-right"], "courtyard_gap_nm": 100000,
"silk_to_silk_nm": 150000, "silk_to_mask_nm": 100000, "board_edge_nm": 200000, "inside_body_fallback": true,
"use_board_rules": true}`. The drawing profile holds the same values under `board.designator` (mm);
`drawing_profile.designator_auto()` turns them into this object. Each designator goes on the overlay of its
component's side. Its extent is the bounding box of the component's primitives without the designator and comment
texts (courtyard, lands, silk, 3D bodies). Candidates sit outside the extent by the largest of the three gaps, in
`positions` order at the first rotation, then at the next rotation. Dense parts then try the centre of the 3D body,
or the extent when there is no body. A candidate is taken only with the silk-to-mask gap to every solder-mask opening
(pads and vias by tenting and mask mode, grown by the manual or largest Solder Mask Expansion rule, plus objects on
the solder layers), the silk-to-silk gap to every other overlay object and to the designators placed before it, no
overlap with another component's extent, and the edge gap inside the board outline. Each check keeps 10 um extra.
With `use_board_rules` the two silk gaps are raised to the largest enabled Silk To Silk Clearance and Silk To
Solder Mask Clearance rule. Parts go smallest extent first, then by designator, so the result does not depend on the
current text positions. A part that has no clear place is listed in `auto.unplaceable` with every candidate and its
first blocker, and keeps its place: it is never placed on top of something. Hidden designators are listed in
`auto.skipped`.
The plan returns `auto.placements` (position, rotation, centre, box) and the usual `placements` rows. An `auto`
row is `noop` within 25 um, because re-measuring a rotated stroke text moves its box by a few um. The plan also returns two
lint lists that use Altium's rule names (`Silk To Solder Mask Clearance`, `Silk To Silk Clearance`, plus
`Silk Outside Board Outline`): `auto.check_current` for the designators where they are now, and
`auto.check_planned` for the planned places. The checks use bounding boxes, so they flag at least what Altium's
DRC flags. The plan measures each text box when the text already has the requested size and stroke. Otherwise it
scales the measured box (`auto.text_box_source`). Apply first brings every target text to manual autoposition at the requested size
and stroke, keeping its centre and rotation, and measures it exactly. It then places, saves and reopens. It fails
(and rolls back) when the reopened board re-plans to other places or a placed designator has a lint row
(`SILKSCREEN_AUTO_READBACK`). A second plan is all `noop`.

Design-plan diffs (`design.pcb.plan`, `design.pcb.apply` second plan) treat two nanometre lengths (any field under
a `*_nm` key) within half an Altium internal unit (1e-7 inch = 2.54 nm, so 1 nm) as equal: a millimetre value off
the internal grid converges without snapping the desired file to the readback value.

The ECO path is entirely Altium-native and non-UI. `ProjectHelper.DoCompare`
creates typed workspace differences. `IDifferenceManager2.CheckSupportForActions`
establishes which target-document mappings the installed provider supports;
any requested unsupported mapping is a plan blocker. The approved operation set
is then passed directly to `Action_PerformECOs(true)`, whose installed native
implementation calls Altium's `Difference.CreateECO` for each selected typed
difference and executes the resulting `IChangeManager` silently. The controller
does not synthesize component, net, class, or room changes and never calls the
modal `Action_CreateECOs` preview path.

`pcb.eco.plan` persists the complete difference set (addressed by synchronization IDs) with
project, PCB, every SchDoc, policy, and provider hashes. Plan and apply load every
schematic sheet of the project before they compile (a sheet that is not loaded can
compile from a stale view) and close again only the sheets they loaded. Apply reproduces that
plan, requires an ELEVATED Part-B approval, backs up the complete project-pair
resource set, journals before mutation, runs the native translation/execution,
saves and reopens the PCB, compiles, rejects unrelated resource churn, and
requires an empty second plan. Any failure restores and byte-verifies every
resource; approval attribution is committed only after convergence. Acceptance runs
proved a three-difference apply and a forced post-execution rollback
without an ECO dialog or focus dependency.

Coordinate rounding: `schematic.coords.round.plan` {`path`, `grid`?} reads part, port, net label, junction and
power object locations and wire vertices through the typed SCH API and snaps them to `grid` (a length with its unit, e.g.
`"100mil"`; a bare number is `BARE_LENGTH`; reported in internal SCH coordinates; default the document's snap grid; halves round away from zero) in the Altium-free core
`SchCoordRoundCore`. It returns `points` and `wire_vertices` ({`from`, `to`}), `off_grid_count` and `conflicts`
(`SEGMENT_COLLAPSED`, `WIRE_OVERLAP`, `WIRE_NEW_TOUCH` between different wires that the snap newly creates); an
apply must refuse a plan with conflicts. Component pins move with their part and are not snapped separately.
Read-only: the SchDoc hash is compared before and after (`ROUND_PLAN_MUTATED_FILE`). Status: plan built and
unit-tested; not live-proven.

`schematic.coords.round.apply` {`path`, `if_hash`, `grid`?, `out_dir`?, `fault_after`?} re-runs the plan on the live
document and applies it only when the SchDoc sha256 equals `if_hash` (409 `SHA256_MISMATCH`), the plan has no conflicts
(422 `ROUND_CONFLICTS`, details = the conflicts) and every object to move has a unique UniqueId
(422 `ROUND_OBJECT_ID_AMBIGUOUS`); an open document with unsaved edits is refused (409 `UNSAVED_DOCUMENT_CHANGES`).
Nothing off grid returns `status: noop` without a save. Otherwise it backs up the file (`EtchSidecars.Backups`, tracked
for restart rollback), moves components with `ISchComponent.MoveToXY` (pins follow), ports, net labels, junctions and
power objects with `SetState_Location` and wire vertices with `SetState_Vertex`, safe-saves (`SCHDOC_SAVE_REJECTED`),
closes, reopens and checks every target plus no remaining off-grid coordinate (`ROUND_READBACK_MISMATCH`). Any
failure restores the backup and proves the hash equals `if_hash` (422 `ROUND_APPLY_ROLLED_BACK`, else 500
`ROLLBACK_FAILED`). The reply (and `out_dir/round-receipt.json`) carries `input_sha256`, `output_sha256`, `output_content_sha256`,
`backup`, `grid` and `moved`. Test-only `fault_after` `save`|`readback` (or env `ETCH_FAULT_ROUND_AFTER_SAVE=1`) raises
`ROUND_FAULT_INJECTED` to prove the rollback. Status: built and unit-tested (core); not live-proven.

Schematic save receipts (SAVE-HASH): every SchDoc write receipt that reports `output_sha256` (`schematic.apply`,
the schematic document, union, pin-swap-group, component-link, annotate, coords-round, junctions-cross, sheet drawing
plan and reusable-block applies) also reports `output_content_sha256`. It is the SHA-256 of the compound file with
only the volatile ids Altium rewrites on every save masked: the CFB root CLSID (container id), the FileHeader
document `UniqueID` and the `UniqueID` of each `PinUniqueId` parameter record. Two saves of the same op give the
same value; any other change gives a different one. It is `null` when the file is missing or not a compound file.
The value is reported only; it is never an observe source, write guard or change detector: `if_hash`,
`expected_sha256` and stale checks keep using the raw file SHA-256 (`output_sha256`).

Cross junctions (document mode; SettingsUmbrella has no typed Convert Cross-Junctions key):
`schematic.junctions.cross.plan` {`path`} reads wire vertices and junction locations through the typed SCH API and
lists every 4-way crossing (a point interior to two wires) in the Altium-free core `SchCrossJunctionCore`:
`crossings` ({`x`, `y`, `wire_a`, `segment_a`, `wire_b`, `segment_b`, `junction`}), `crossing_count`, `with_junction`,
`without_junction`, `sha256` and the document `grid`. Read-only (`CROSS_PLAN_MUTATED_FILE`).
`schematic.junctions.cross.apply` {`path`, `if_hash`, `mode`, `grid`?, `out_dir`?, `fault_after`?} re-plans on the live
document: `junction` adds a junction at every crossing without one, `unjunction` removes the junction of every
crossing that has one, `split_t` cuts wire B at each junctioned crossing and re-routes its rest one `grid` step along
wire A, so the crossing becomes two T junctions (the new wire copies the source wire's colour and line width through the typed
`SetState_Color` / `SetState_LineWidth`; the reply lists them under `new_wires` with the source values). Refusals: 409 `SHA256_MISMATCH`, 400 `CROSS_MODE_INVALID`,
400 `CROSS_GRID_INVALID`, 422 `CROSS_CONFLICTS` (`CROSS_NO_ROOM`, `CROSS_NEW_TOUCH`, `CROSS_NOT_ORTHOGONAL`,
`CROSS_WIRE_SHARED`), 422 `CROSS_OBJECT_ID_AMBIGUOUS`, 409 `UNSAVED_DOCUMENT_CHANGES`; no target = `noop` without a
save. Writes use `RemoveSchObject`, `SchObjectFactory` + `RegisterSchObjectInContainer` and `SetState_Vertex`, then
safe-save, close, reopen and compare every wire, junction and new-wire style with the expected set (`CROSS_READBACK_MISMATCH`, `style_mismatches`); any
failure restores the backup byte-exactly (422 `CROSS_APPLY_ROLLED_BACK`, else 500 `ROLLBACK_FAILED`). Receipt
`out_dir/cross-receipt.json`; test-only `fault_after` `save`|`readback` or env `ETCH_FAULT_CROSS_AFTER_SAVE=1`
(`CROSS_FAULT_INJECTED`). Status: code, live pending.

Swap groups live on the placed schematic pins. `schematic.pin_swap_groups.inspect`
reads them and `schematic.pin_swap_groups.apply` sets them: for each component
(`stable_id`) and pin number, any of `swap_id_pin`, `swap_id_part`,
`swap_id_part_pin` and `swap_id_pair`. The write is hash-bound and safe-saved,
read back after reopening and rolled back byte-exact on failure. A pin swap
plan accepts a pair only when both pins share a non-empty pin swap group
(`PIN_SWAP_INELIGIBLE`). A differential-pair P/N swap is a pin swap of the
pair's two pins in one group. The `typed-pad-net` route copies the groups to
the PCB pads. On a routed board the swap must declare `routed_copper: "unroute"`
(default `refuse`, `PCB_SWAP_PAD_ROUTED`). The plan then reports
`unroute_copper` per swapped net (tracks, arcs, vias, locked routing, fills,
regions, polygons, polygon/component-owned copper), bound to the plan hash.
The apply receipt and reply carry a top-level `unroute` block (`nets`,
`removed` per object kind, `removed_total`) when the plan declared `unroute`.
Locked routing blocks the plan (`PCB_SWAP_UNROUTE_LOCKED_ROUTING`), and so do
fills, regions, polygons and polygon/component-owned copper
(`TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED`). `unroute` on any other route
is `ROUTED_COPPER_UNROUTE_ROUTE_UNSUPPORTED`; an unknown value is
`ROUTED_COPPER_POLICY_INVALID`. Apply checks every target before it removes
anything, removes only the free, unlocked tracks, arcs and vias of the two nets,
and fails with `PCB_UNROUTE_INCOMPLETE` if copper remains. The DRC gate accepts
an extra un-routed-net violation only when the native rule kind is Un-Routed Net
(`eRule_BrokenNets`), the net named in the native violation text
(`description`, else `short_descriptor`; Altium 26 leaves `description` empty
on these rows) is a planned
unroute net, and both primitives are authorized pads of those nets (never by
net alone); `native_drc_gate.unroute_exemption` lists the exempted rows. A swap
target whose schematic pins cannot be found refuses
`PCB_SWAP_TARGET_PINS_MISSING`. After a failure the cold re-plan first closes
the sheets the job reopened, only when their disk bytes equal the recorded
backup (else `ROLLBACK_HASH_MISMATCH`); during apply only PcbDocs are reopened,
sheets stay closed for the guarded compile. Status: swap groups (`schematic.pin_swap_groups.apply`) are live-proven; the plan census and the
rollback of a failed `unroute` apply (byte-exact, re-plan hash and netlist
equal, approval unconsumed) are checked live, and so are successful `unroute`
applies on a routed board (two pin pairs; tracks and vias removed, pad nets and
net labels exchanged, sync 0, DRC gate clean or baseline-nonregressed with the
exempted rows listed, links verified) and the zero-operation re-plan of the
result (`no-op`).

Clean state and compile: the user's unsaved state is snapshotted before etch
resolves or compiles; plan and apply refuse `UNSAVED_DOCUMENT_CHANGES` for
documents that were modified before. The compile is `project.compile`'s guarded
route (only volatile generated parameters may change, disk bytes checked,
transient flag cleared). Plan returns `compile_effect` (per sheet:
`compared_by`, `changes`, `real_object_change_count`, `transient_cleanup`);
it is not part of the plan hash. Apply refuses
`ANNOTATION_SWAP_COMPILE_CHANGED_OBJECTS` when the compile changed real sheet
objects, and after the DRC it closes, reopens and reads the sheets back against
the pre-apply readback: only net labels, wires and junctions may differ for a
swap (annotation also designators, parameters, components); a sheet template
that Altium re-instantiates on reopen under a new unique id with the same
fingerprint and path is one `reidentified` row and allowed; else
`ANNOTATION_SWAP_UNINTENDED_SHEET_CHANGE`. Pads without a schematic pin get no
swap metadata. Known limits: no object-level compare of the board after apply;
the record of sheets etch's own compile left modified is in-memory (lost on a
worker reload). Live (canary): plan on a fresh project shows only two volatile
time parameters changed by the compile (no real objects).

`sync_preflight` (plan parameter, bound to the plan hash): `refuse` (default)
refuses apply while the native comparator reports any difference in the update
direction. `keep-unrelated` (PCB-origin routes only, else
`SYNC_PREFLIGHT_POLICY_ROUTE_UNSUPPORTED`) keeps source-actionable differences
that existed before the swap and do not change connectivity. Update
Schematics skips exactly their stable difference IDs and the post-sync check
accepts only those IDs. A difference without a schematic-side action whose
stable ID the preflight already held as target-only (a board-only pad such as a
mounting hole on GND) is not part of the update and does not refuse it; any other
connectivity difference without a schematic-side action still refuses with
`NATIVE_REVERSE_SYNC_MAPPING_UNSUPPORTED`. A difference without a reported impact counts as
connectivity. An invalid value is `SYNC_PREFLIGHT_POLICY_INVALID`. Not yet
proven by a live apply.

The swap's Update Schematics runs Altium's `NormalizePinSwaps` on the created
change set before it executes (raw pin net-membership edits are refused by
Altium on wire-connected pins). Any change left that is not a SwapPin,
ChangePinName or ChangeSubPartID change refuses with
`NATIVE_SWAP_NORMALIZATION_FAILED` (every leftover row listed) and nothing is
executed, the same guard as the plan-time preflight. The typed public ECO route
cannot normalize and refuses with `NATIVE_SWAP_NORMALIZATION_UNAVAILABLE`.

`design.annotation_swap.inspect|plan|apply` is the mirror-first annotation swap surface.
Inspection reports compiled logical and physical designators, stable source
and part identities, all four native pin/part/pair swap identifiers, project
swap policy, document annotation options, and typed PCB component swap flags.
The caller declares every exact source UID, part ID, pin number, and
designator; Etch never selects a swap or an annotation destination.

Logical annotation uses Altium's native `eModification_AnnotateComponent` ECO.
Physical annotation uses Altium's `PhysicalAnnotator` and may create the native
`.Annotation` document. Its single file-added acknowledgement is handled only
by the operator-approved, fingerprint-bound in-process dialog policy; unknown
dialog shapes stop, and no foreground focus, coordinates, global input, or
pixel interpretation is allowed. The project and `.Annotation` document remain
loaded as explicit native dependencies after the operation because closing the
annotation document while the project retained it caused a delayed X2 access
violation in the first canary. This dependency is lifecycle-receipted, not a
hidden leaked document.

Pin/part swapping configures the target PCB component's native
`EnablePinSwapping` state and creates/reads back the exact board-level pin-pair
topology through `IPCB_PinPairsManager`. Typed normalization remains the first
route and the installed `DM_CreateECO_SwapPin` stub remains excluded because it
throws `NotImplementedException`. A swap operation picks one `execution_route`:

- `native-normalize` (default): native pin-swap ECOs from the schematic side.
- `typed-pad-net`: pin mode and pair mode (pair-to-pair: the two declared pin
  pairs P<->P and N<->N of one part, under the pair contract above); part mode
  stays on `native-normalize` (`TYPED_PAD_NET_MODE_UNSUPPORTED`). Exchanges each declared pad pair's nets through
  `IPCB_Primitive.SetState_Net` inside one PCB server transaction, then the
  transaction below runs the reverse Design Update. Exact only for unrouted
  pads: a net with tracks, arcs, vias, fills, regions or polygons stops with
  `TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED` before any change. This route
  registers no board pin-pair objects.
- `native-pin-pairs`: `IPCB_PinPairsManager.SwapPins` over registered pin pairs.
- `selection-command`: the plugin selects the exact pads through the object API
  and runs the registered zero-parameter `PinSwapper` command on that selection.

No route sends keyboard or mouse input, moves focus or clicks coordinates. The
former `computed-coordinate` and `full-interactive` routes are gone; a plan that
names them is blocked with `SWAP_EXECUTION_ROUTE_UNSUPPORTED`.

After the PCB exchange, apply runs Altium's native reverse Design Update to
write the net-label swap back to the schematic. The compiled two-member
netlist delta, board-wide pad/net guard, live links, native DRC profile and
second sync are all verified. For this PCB-origin route, sync cleanliness is
directional: `valid_update_source=true` differences block; a native PCB-only
row such as `ExtraRoomDefinition` is retained and reported but does not claim
the schematic is dirty. `NETLIST_MISMATCH` or any pad/link/sync/DRC failure
rolls back the complete project pair byte-exactly and leaves approval
unconsumed.

Logical and physical annotation have passed native candidate canaries. The
library symbol codec also authors and round-trips `swap_id_part`,
`swap_id_pin`, and `swap_id_part_pin`; equivalence validation is intentionally
outside Etch.

Declared candidate pin swapping is promoted for provider-surface fingerprint
`sha256:792dd4389445c69c2606d9adcd330686ae328dfc3f4ccc1ce3d2a6412fa24a56`
(runtime provider binding
`sha256:39925fe379d69a326d3b3379e10467047645e834fbdc1a35fa24cb4c360d173c`).
The realistic two-chip fixture has native source links, shared swap IDs,
component-specific PCB swap enablement, exact pin-pair objects, unrouted pads,
and two labels/two physical pins on each target net. Five fresh forward runs,
one forward/inverse pair, and the forced `NETLIST_MISMATCH` rollback passed.

The `typed-pad-net` route converged forward and inverse on Altium 26.12 on a
copy of the public NodeMCU fixture (two unrouted pads, reverse update to the
schematic, exact compiled two-member delta, no dialogs, no focus). The
automatic swap optimizer is not promoted by this result: its installed native
surface still exposes no complete typed proposal set before mutation.

`GET /v1/activity` reports the queued/running job, UI heartbeat, native process
depth, status-bar text, progress, message severity and visible modal state,
along with the worker's current phase. `GET /v1/activity/wait` waits for a
caller-selected stable idle interval. These endpoints remain responsive while
a native Altium action blocks the UI thread; readiness is fail-closed until
both the heartbeat and native state are idle.

### Annotate schematics (`schematic.annotate.*`)

Altium's *Annotate Schematics* / *Reset (Duplicate) Schematic Designators* as a hash-bound plan/apply pair. etch
computes the designators and writes them through the SCH object API; no annotate dialog is opened.

- `schematic.annotate.plan {paths | project_path, mode?, order?, start_index?, renumber?}`: scope is the listed SchDocs
  (in that order) or every SchDoc of a PrjPcb (in project order); numbers are unique across the scope. `mode`:
  `annotate` (default; only designators ending in `?`), `reset_duplicates` (later duplicates of a numbered designator;
  a multi-part package may share it across part ids) or `reset_all`. `renumber: false` only resets to `prefix?`.
  `order`: `across-then-down` (default), `down-then-across`, `up-then-across`, `across-then-up`, by component
  location, sheet by sheet. New numbers are the lowest unused number at or above `start_index` (default 1) per
  prefix. Locked designators are never changed; designators that are neither `prefix?` nor `prefix<number>` are
  listed under `skipped`, and so are numbers outside the numbering range (`number-out-of-range`, never treated as
  unannotated). Unannotated
  parts of a multi-part component fill a new package by their current part id (part ids are never changed);
  `reset_all` resets every package, so the parts of multi-part packages may be regrouped by position into different
  packages than before. The plan lists `changes` (stable_id = component unique ID, sheet, before, after),
  `duplicates_before` / `duplicates_after` and the sheet hashes; `plan_hash` binds them.
- `schematic.annotate.apply` takes the same fields plus `expected_plan_hash`, refuses sheets with unsaved changes,
  backs up and writes only the sheets with changes, saves, closes, reopens, reads every designator in scope back and
  re-plans to empty; any mismatch restores the backups (`ANNOTATE_ROLLED_BACK`). A plan without changes returns
  `no-op`. Annotation is logical (sheet designators); multi-channel physical designators are not renamed.
- Scope errors are refused before any write: not exactly one of `paths` / `project_path`
  (`ANNOTATE_SCOPE_REQUIRED`), a missing project (`PROJECT_NOT_FOUND`), 0 or more than 500 sheets
  (`ANNOTATE_SCOPE_SIZE`), a sheet listed twice (`ANNOTATE_SCOPE_DUPLICATE`), a path that is not a SchDoc
  (`NOT_A_SCHDOC`) or does not exist (`SCHDOC_NOT_FOUND`).

### Re-annotate a PCB by position (`pcb.reannotate.*`)

- `pcb.reannotate.plan {path, project_path?, order?, start_index?}` renumbers every numbered PCB designator by
  position: top side first, then bottom, each in `order` (same values as `schematic.annotate`), per prefix from
  `start_index`. Designators that are not `prefix<number>` are listed under `skipped`. With `project_path` the plan
  also lists `schematic_changes`: every SchDoc part of the project whose designator is a renamed PCB designator (all
  parts of a multi-part package), and `schematic_unmatched` (renamed PCB designators without a schematic part).
  Duplicate PCB designators are refused before any rename map is built (`REANNOTATE_AMBIGUOUS_DESIGNATOR`, details
  `designators`): numbered ones always, unnumbered ones (two `LOGO`) when the schematic carries that designator, since
  the link would be ambiguous; unnumbered PCB-only duplicates are left alone. With `project_path` a missing project is
  `PROJECT_NOT_FOUND` and a listed SchDoc that does not exist is `SCHDOC_NOT_FOUND` (404).
  Schematic parts are linked to PCB components by the component link (the last segment of the PCB component's
  `SourceUniqueId` against the schematic component's unique ID); the designator is used only for PCB components
  without a source link. The plan (version 1.1.0) lists each component's `source_unique_id` and each schematic
  change's `link`. Refused with 409 before any write: duplicate schematic designators in the project
  (`REANNOTATE_SCHEMATIC_DUPLICATE`), a link that is not one-to-one (`REANNOTATE_LINK_NOT_ONE_TO_ONE`), a linked
  schematic part whose designator differs from the PCB designator, i.e. an unsynchronised design
  (`REANNOTATE_LINK_MISMATCH`), and a new designator already used by an unlinked schematic part
  (`REANNOTATE_SCHEMATIC_COLLISION`). A project with a board-level annotation document (`.Annotation`) maps
  logical to physical designators there, so its PCB designators differ from the schematic by design; with
  `project_path` such a project is refused (`REANNOTATE_BOARD_LEVEL_ANNOTATION`, details `annotation`).
- `pcb.reannotate.apply` takes the same fields plus `expected_plan_hash`, writes the PCB designators and the
  schematic designators through the object APIs (no ECO dialog), saves, reopens, reads every designator back and
  re-plans to empty; any mismatch restores every backup (`REANNOTATE_ROLLED_BACK`). Without `project_path` only the
  PCB changes; `pcb.eco.plan` with `default_action: update-source` then lists the designator differences.
- Sheet load transient: loading a sheet can set Altium's modified flag with no edit (seen on every sheet of a
  project after a component-links apply was saved). Before its clean check, `pcb.eco_from_schematic` clears that
  flag WITHOUT saving on a sheet the job loaded itself, only when the lifecycle rule allows it: disk SHA-256 before
  the load equals the hash now, and the in-memory fingerprint right after the load equals the fingerprint now. Any
  other modified sheet (open before the job, changed on disk or in memory, fingerprint unreadable) stays modified,
  and the clean check still refuses `UNSAVED_DOCUMENT_CHANGES`. The reply lists each loaded sheet in
  `sheet_load_transient` (`path`, `action` = `load-transient-cleared` | `kept-modified` | `not-modified`, `reason`,
  `disk_sha256_at_load`, `disk_sha256_now`, `fingerprint_at_load`, `fingerprint_now`; `not-open` when the sheet
  has no client document). When the project was not open at job start, a sheet the job's own project open
  already loaded (and that was not open at job start) is recorded right after that open and follows the same
  rule; in a project open before the job, an already-loaded sheet is never cleared. `sheet_load_routes` lists the
  loader's path per sheet (`loaded`, `loaded-open-before`, `loaded-by-job-project-open`, `already-loaded`,
  `stale-refresh`, `stale-refresh-open-before`). The `UNSAVED_DOCUMENT_CHANGES` details are an object: `paths`,
  `project_open_at_job_start`, `sheet_load_routes`, `sheet_load_transient`.
- Back-annotation of PCB designators (Update Schematic): `pcb.eco.plan` with `policy: {"default_action":
  "update-source", "allow_kinds": ["eDifference_ComponentDesignator"]}` selects only the designator differences
  (matched by unique ID), then `pcb.eco_from_schematic` performs them through `IDifferenceManager.Action_PerformECOs`,
  saves the changed sheets, compiles and compares again. Renamed designators rename designator-derived objects in the
  schematic, so the second comparison shows new differences that only the PCB side can take: auto net names
  (`eDifference_NetName`) and component class members (`eDifference_ExtraComponentClassMember` /
  `eDifference_MissingComponentClassMember`) that Altium marks `valid_update_target`, plus unselected differences
  whose id contains the designator (same kind, at most as many as vanished: re-keyed). These do not fail the apply;
  the result and receipt list them as `follow_up_target_differences` (`count`, `kinds`, `rekeyed_unselected`,
  `next`). Any other new difference, or an applied one that remains, is still `ECO_CONVERGENCE_FAILED` (rolled
  back; `PCB_ECO_APPLY_ROLLED_BACK` details now carry the inner error's details as `apply_details`). Finish with a
  forward `pcb.eco.plan` (`default_action: update-target`, `allow_kinds` NetName + class member kinds) and
  `pcb.eco_from_schematic`. A board-level annotated project keeps physical designators in its `.Annotation`
  document, so back-annotating them would change no sheet: `pcb.eco.plan` (and `pcb.eco_from_schematic`) refuse an
  `update-source` policy that can select `eDifference_ComponentDesignator` (no `allow_kinds`, or `allow_kinds` naming
  it, and not denied) when a `*.Annotation` file sits in the project folder, with 409 `ECO_BOARD_LEVEL_ANNOTATION`
  (details `project_path`, `annotation_files`, `hint`) before any sheet is loaded or ECO built; deny that kind to
  back-annotate other kinds. Board Level Annotate itself is not offered.
- After a rolled-back ECO the restored sheets are marked stale: the next ECO job (plan, preview or apply) on their
  project reloads them from disk (`IServerDocument.DoFileLoad`) and resets the project's compile time stamps
  (`DM_ResetLastCompileTimeForAllDocuments`) instead of reusing Altium's loaded data model, which can still hold the
  rolled-back content (was: the next plan saw rolled-back designators and the apply refused `ECO_PLAN_STALE`). A
  stale sheet that is open with unsaved changes is refused (409 `PROJECT_SOURCE_MODIFIED`) and stays marked. The
  marks live in the worker process (a worker reload drops them).
- Refused native ECO rows: when Altium's ChangeManager refuses the change set (`NATIVE_ECO_EXECUTION_REJECTED`,
  inside `PCB_ECO_APPLY_ROLLED_BACK` as `apply_details`), the details carry `failed_rows` (at most 20) with per
  refused row `index`, `kind`, `object` (affected object), `verb`, `status` and Altium's own `message`
  (`IModification2.GetErrorMessage`, e.g. `Add component: Footprint Not Found R0603`), plus `failed_row_count`
  (all refused rows) and `failed_rows_omitted`; the error message adds the count and the first row's message. The
  full per-row verdict stays in `modifications`.

Shared by both plans: parts that share one unique ID (copied objects) are refused before any plan is built (409
`ANNOTATE_DUPLICATE_STABLE_ID`, details `stable_ids`, compared case-insensitively).

Shared by both applies:

- Approval: the same rule as `design.annotation_swap.apply`. Inside candidate targets (a canaries folder or the
  daily work root) they apply without approval. Outside candidate targets, and inside a composite job, these applies
  are refused until approval support exists (403 `ANNOTATE_APPROVAL_REQUIRED` / `REANNOTATE_APPROVAL_REQUIRED`,
  details `resources` = the documents outside).
- Rollback discards the in-memory edit without a save prompt (the modified flag is cleared only on the rollback
  path, before the close), restores every backup byte for byte and reopens the documents that were open before the
  job (`reopened`, `reopen_failed` in the error details). The error code stays `*_ROLLED_BACK`; a failed restore is
  `ROLLBACK_FAILED` (500): every file is still tried, details `restored` and `failed` list the files of each kind,
  and the restored files that were open before the job are reopened too (`reopened`, `reopen_failed`); a file whose
  restore failed is never reopened.
- Multi-part components: every part of a package has its own unique ID (live on the AD26 examples), so both plans
  group the parts of one package by designator and part ID; `ANNOTATE_DUPLICATE_STABLE_ID` means copied objects.
- Documents the job opened are closed again on success and on error. A failure to close one is reported under
  `warnings` (one entry per document and code): on the result after a successful, read-back write, and in the error
  details when the apply fails; it is never an error of its own.
- `fault_after` (tests): `write|save|readback` (`schematic.annotate.apply`) or `pcb-write|sch-write|readback`
  (`pcb.reannotate.apply`) raises `INJECTED_FAULT` after that phase and runs the rollback.

### Update placed parts from libraries (`schematic.parts_update.*`, `pcb.footprints_update.*`, `schematic.library.make`)

Altium's *Update From Libraries* as a hash-bound plan/apply pair, typed SDK calls only.

- `schematic.parts_update.plan {path, library_path, expected_sha256, designators?, keep_parameters?}` lists, for every
  placed part whose library reference exists in the SchLib and differs from it, `changes.symbol` (pin and graphics
  signature before/after; rotation and mirror are factored out), `changes.parameters` (added/changed library
  parameters; names in `keep_parameters` keep their instance value) and `changes.models` (model type:name, current
  marked `*`). `unchanged` and `not_in_library` list the rest. `.apply` takes the same fields plus
  `expected_plan_hash` and replaces exactly the listed parts with a copy of the library symbol; unique ID (the PCB
  link), location, orientation, mirror, part, designator, instance-only parameters and text positions/visibility stay.
- `pcb.footprints_update.plan {path, library_path, expected_sha256, designators?}` compares each placed footprint with
  the PcbLib footprint of the same pattern (pads in the footprint frame to 1 um, primitive kinds, 3D body model files).
  `.apply` swaps the primitives of exactly the listed footprints (designator and comment texts stay, pad nets are
  restored by pad name). Bottom-side footprints are refused (`FOOTPRINT_UPDATE_BOTTOM_SIDE_UNSUPPORTED`).
- Both applies save, close, reopen, re-plan (must be empty), check placement and that every object outside the plan
  is unchanged (DRC violation markers excepted), and restore the backup on any failure.
- A footprint *change* (for example 0402 to 0603) is a schematic model change: update the part from the SchLib, then
  run the forward ECO (`etch eco`), which lets Altium replace the footprint.
- `schematic.library.make {path, output_path}` writes a new SchLib with every symbol the SchDoc's project uses
  (`ISch_Document.CreateLibraryFromProject`, quiet).

### Multi-channel design (`schematic.channels.*`, preview)

- `schematic.channels.inspect {project_path, artifact_path?}` compiles the project and returns the naming options
  (`room_naming_style`, `designator_format`, `room_level_separator`), each sheet symbol as the compiler lists it (a
  repeated symbol once per channel: `DIG1`, `DIG2`, same unique ID) and, per physical document, the channel index,
  prefix and parts with their physical designators (for example `R1_DIG1`).
- `schematic.channels.plan {project_path, desired}` with `desired = {channels: [{document, stable_id, name, first,
  last} | {document, stable_id, single: true}], naming: {...}, rooms: {"Channel.SchDoc": true}}` compares the
  sheet-symbol designator text, the project options and, per child sheet named in `rooms`, its class generation
  (Project Options » Class Generation: a component class per channel with rooms; read and set through the public
  `IWSM_Project.DM_DocumentClassGenerationOptions`). `.apply` takes the same fields plus `expected_plan_hash`,
  writes the `ISch_SheetName` text, sets the options through `IWSM_Project`, saves, re-plans (must be empty) and
  compiles. After a Repeat change it closes the sheets, reloads the project from the saved files and checks the
  compiled channel count; any failure restores the SchDoc and PrjPcb backups and drops the in-memory project.
- A Repeat change reloads the project, which would close documents someone has open: apply refuses first with
  `CHANNELS_PROJECT_DOCUMENTS_OPEN` (409, the open file names) before any write. Option-only changes (naming, rooms)
  keep the loaded project and work with the documents open.
- Lifecycle: a SchDoc of a loaded multi-channel project comes up modified from the open alone (the repeated child and
  its parent; files unchanged; the compile itself changes nothing), and the host cannot fingerprint it because
  component model primitives (`eImplementation`, `eImplementationMap`) have no bounding rectangle. The channel
  actions therefore open the sheets before loading the project and never reopen them inside it.
- Proven on Altium 26.12: Repeat(DIG,1,2) to (DIG,1,3) applies with 3 compiled channels and an empty second plan;
  the rooms option toggles off and on with empty second plans. Then the ECO from the schematic (`etch eco --apply`)
  adds one component class and one room per channel, named by the channel options (rooms `CH1`, `CH2`, class `CH1` =
  `D1_CH1`, `R1_CH1`, `TP1_CH1`, `TP2_CH1`); `pcb.rooms.inspect` reads them back. `examples/demo-channels` holds the
  two-sheet demo book (`scripts/generate_channels_book.py`).

### Compare an FPGA pin-constraint file with the schematic (`fpga.pins.compare`)

Read-only. Params: `project_path`, `designator` (the FPGA part), `constraint_path` (a vendor constraint file inside
an allowed root), optional `format` (`xdc`, `pdc`, `cst`, `lpf`; default from the extension), optional `net_map`
(object: port name to net name), optional `compile` (default true), optional `artifact_path`. It compiles the
project like `schematic.connectivity.inspect`, reads every pin of the part(s) with that physical designator and the
net each pin is on, and compares them with the pin assignments in the file. It writes nothing to Altium documents.

The file is parsed as text (no Tcl evaluation, variables or loops):

| Format | Pin assignment | I/O standard |
|---|---|---|
| XDC (AMD/Xilinx) | `set_property PACKAGE_PIN <pin> [get_ports <port>]`, `set_property -dict {PACKAGE_PIN <pin> ...} [get_ports ...]` | `IOSTANDARD` |
| PDC (Microchip) | `set_io -port_name <port> -pin_name <pin>` (also `set_io <port> -pinname <pin>`) | `-io_std` / `-iostd` |
| CST (Gowin) | `IO_LOC "<port>" <pin>;` (differential: first pin only, with a note) | `IO_PORT ... IO_TYPE=` |
| LPF (Lattice) | `LOCATE COMP "<port>" SITE "<pin>";` | `IOBUF PORT ... IO_TYPE=` |

Wildcard ports and objects other than `get_ports` are reported under `notes`, never guessed.

Port-to-net rule, first hit wins: the `net_map` entry for the exact port name (used alone); the port name itself;
for a bus element `name[n]`, the Altium bus-member net `name` + `n` (`led[0]` -> `LED0`). Names compare
case-insensitively; a match that differs only in case has `case_differs: true`. Pin numbers compare
case-insensitively.

Pin classes: a net with a power port is `power`; a pin on no net, or alone on an auto-named net with no port, is
`unconnected`; everything else is `signal`. Results (`schema` `org.etch.fpga-pin-compare`, `version` 1.0.0):

- `status`: `match` when there are no mismatches, no one-sided pins and no conflicts, else `mismatch`.
- `pins`: one row per problem, in pin order. `mismatch` (both sides have the pin, the nets differ;
  `schematic_pins_for_port` names the pin where the schematic has the expected net, so a swapped pair points at
  each other), `constraint-only` (`reason` `pin-not-on-part` or `pin-unconnected`), `schematic-only` (a signal pin
  the file does not assign).
- `matched_pins`: the matching rows with the rule that matched (`exact`, `bus-index`, `net-map`).
- `conflicts`: `pin-assigned-twice` and `port-on-several-pins`.
- `summary`: counts, plus `power_pins`, `unconnected_pins` and `part_pins`.
- `constraint_sha256`, `project_path`, `constraint_path`, `compiled`.

Altium's public API has no typed route that applies an FPGA pin swap to the schematic; this action reports, it does
not change pin assignments.

### Try a pin swap in memory (`design.annotation_swap.trial`)

`design.annotation_swap.trial` runs an unblocked, hash-bound `native-normalize`
pin-swap plan from `design.annotation_swap.plan` in memory and never persists it.
Params: `project_path`, `pcb_path`, `plan_path`, `expected_plan_hash`, optional
`fault_after` (`executed|compiled|discard-prompt|discarded`) and `artifact_path`.
The saved plan must reproduce from native state (`ANNOTATION_SWAP_PLAN_STALE`) and
have no blockers. Altium normalizes and executes the swap (`NormalizePinSwaps`,
`ExecuteChanges(true)`), the project recompiles without saving, and the compiled
delta must equal the plan exactly (`NETLIST_MISMATCH`). Every modified document is
then discarded through Altium's own save prompt (one document: Unsaved Changes →
Don’t Save; two or four: Confirm Save Locally → Save None → OK, every row verified).

**In-memory oracle.** Restored bytes do not prove that Altium dropped the executed
change. After the discard, and after every rollback, the trial reopens the same
project path cold, compiles and rebuilds the plan: `in_memory_oracle` must report
`plan_hash_equal` (the tried plan's content hash) and `netlist_equal` (the
baseline compiled netlist). On the success path a miss fails with
`SWAP_TRIAL_COLD_NETLIST_MISMATCH` or `SWAP_TRIAL_COLD_PLAN_MISMATCH`, which then
rolls back. On a failure path `SWAP_TRIAL_ROLLED_BACK` (422) is returned only
when the bytes are restored and the oracle holds. If the oracle misses, the
result is `SWAP_TRIAL_ROLLBACK_FAILED` (500, `failure: "in-memory-oracle"`); a
rollback that throws is `SWAP_TRIAL_ROLLBACK_FAILED` with
`failure: "rollback-exception"`.

Root cause behind the oracle (reproduced on a test machine): the save prompt failed with `FOREGROUND_BUSY`, and the rollback
closed the project with `IWorkspace.DM_CloseProject` while the ECO-modified
SchDoc was still open (after `SetModified(false)`). That call removed the
project and its documents from the client, SCH/PCB server and EDP inventories,
yet Altium kept the executed change for that path. Reopening the same path
compiled the swapped netlist. That held even after a forced full recompile and
after `IServerDocument.DoFileLoad`, so a re-plan derived the reversed delta
(`EXPECTED_NETLIST_DELTA_NOT_DERIVED`). Closing every document through the
client while the project is still open, and only then the project, unloads
the change. The native `WorkspaceManager:CloseObject` route does too. The
shared `Rollback` now does that, and `design.annotation_swap.apply`'s rollback
uses the same code and runs the same oracle (`ANNOTATION_SWAP_ROLLBACK_FAILED`,
`failure: "in-memory-oracle"`).

| test-machine job | case | result |
|---|---|---|
| (r01, unfixed) | `fault_after: discard-prompt`, old rollback | `SWAP_TRIAL_ROLLED_BACK`, bytes equal |
| a07a12cd | same-folder re-plan after that | hash f8fb1263 ≠ 52a7faea, reversed delta, 1 blocker |
| e0176726 | fixed rollback, `discard-prompt` | `SWAP_TRIAL_ROLLED_BACK`, oracle hash b6281312 = plan |
| 08e94bc6 | same-folder re-plan | b6281312, 0 blockers |
| 2c39a735, 5b3244bf | real `FOREGROUND_BUSY` (another instance held the lease) | rolled back, oracle equal |
| 25a202d0 | same-folder re-plan | b6281312, 0 blockers |
| d6cda315 / 4012c8d9 | final build, `discard-prompt`, then re-plan (a02) | rolled back, oracle 9e11a56d = plan; re-plan 9e11a56d, 0 blockers |
| 412f512a / b510cdb5 | final build, `executed`, then re-plan (a03) | rolled back, oracle 99eecc8a = plan; re-plan 99eecc8a, 0 blockers |
| cca935a1 / 1ee01834 / 6bfdac41 | final build, success path (a01): plan, trial, same-folder re-plan | plan 49eb6b81; `discarded` via Unsaved Changes → Don’t Save, exact in-memory delta, bytes 1b188a8d/3bbec4e0/5b0e197b, oracle 49eb6b81 = plan, ECO log moved; re-plan 49eb6b81, 0 blockers |

A plan written before a build change no longer reproduces, because
`exact_provider_fingerprint` is in the plan: re-plan after installing a new build.

**ECO log.** Executing the change makes Altium write `Project Logs for
<project>\<project> SCH ECO <time>.LOG`. A change that never persisted (trial
discard or any trial/apply rollback) must not leave that log beside the project.
Like other sidecars it is never deleted: it moves into the transaction's
`.etch-backups/annotation-swap-<id>/` folder. A folder created by the
transaction moves whole; a pre-existing folder keeps its old files and only the
new ones move. Receipts list them under `project_logs`. A persisted apply keeps
its log.

### Delete a project variant (`design.variant.delete_plan`, `design.variant.delete`)

Deletion is approval-bound with the same contract as `design.variant.apply`
(electrical-risk approval tuple, `org.etch.variant-plan` stamp, approval
request, `org.etch.variant-approval-ledger`, and a sealed, single-use
`plan.approve` approval of the plan's approval subject). The ledger only
reproduces the approved plan; the sealed approval is the authority.

1. `design.variant.delete_plan` (read-only). Params: `project`,
   `variant_uid`, `expected_project_sha256` (bare lower-case hex or `sha256:<hex>`, normalised to `sha256:<hex>`; anything else is `HASH_INVALID`),
   `plan_path`, optional `approval_request_path`, `approval_ledger_path`,
   `approval_subject_path`, `artifact_path`. It opens and compiles the project, takes the full native
   variant census and runs every guard, then writes a plan with
   `document_kind: project-variant-delete`. The plan binds the project bytes
   (`native_sha256`), the target UID, description and index, the census
   (`census`, `census_hash`) and the guard results, including the OutJobs
   checked. It has one `delete` operation whose approval tuple binds the target's
   census row (before hash, no after hash). Without a ledger the plan is
   `blocked` ("exact approval tuple is absent"). Project and sibling bytes are
   verified unchanged (`VARIANT_DELETE_PLAN_MUTATED_FILE`).
2. Approve the request: `ProviderDataCli approve-variant-plan --request <request.json>
   --approved-by <identity> --output <ledger.json>`. Then re-run
   `delete_plan` with `approval_ledger_path` and `approval_subject_path` to
   write the approved plan and its approval subject. A person approves the
   subject with `etch release approve` (`plan.review` + `plan.approve`, tier `top`).
3. `design.variant.delete`. Params: `project`, `variant_uid`,
   `expected_project_sha256` (bare hex or `sha256:<hex>`), `plan_path`,
   `if_hash` (the plan hash; the old name `expected_plan_hash` warns `PARAM_DEPRECATED`), `approval_request_path`, `approval_ledger_path`,
   `approval_path`, `attribution_ledger_path`,
   optional `navigation_right_keys` (1..40, a hint only),
   `fault_after` (`ui-delete|save|reopen`), `artifact_path`.

Guards, re-run live by delete before any UI step: the target UID matches exactly
one variant (`VARIANT_TARGET_NOT_FOUND`); its description is non-empty and
unique, because the Edit dialog shows only the description
(`VARIANT_TARGET_DESCRIPTION_AMBIGUOUS`); it is not the current variant
(`VARIANT_CURRENT_DELETE_DENIED`); no project OutJob or outputer references it
(`VARIANT_OUTPUT_REFERENCE_DELETE_DENIED`).

Approval refusals happen in phase `open`, so nothing has been written. The codes
are the ones apply uses. `VARIANT_APPROVAL_REQUEST_STALE`: the saved request is
not the freshly reproduced one, so the project, census, target or guards changed.
`VARIANT_PLAN_STALE`: the saved plan, the fresh approved plan and
`expected_plan_hash` differ, for example an unapproved plan or a wrong hash.
`VARIANT_PLAN_BLOCKED`. `NATIVE_STATE_STALE`: the project bytes differ from
`expected_project_sha256`. Missing params give `FIELD_REQUIRED`. Unreadable or
unbound plan, request or ledger files, or a failed stamp or hash check, give
`VARIANT_APPROVAL_INVALID`, through the same mapping plan and apply use.

Declared dialog chain (design rule: UI route; every button is a declared
structural identity driven by UI Automation Invoke). Variant Management opens
and the exact owned `Grid_Components` is navigated with bounded VK_RIGHT. The
navigation only locates a candidate and is never identity. Then: Edit
Variant... → Edit Project Variant, where `Edit_Description` must equal the
target description, else Cancel and `UI_SELECTED_VARIANT_MISMATCH` → Cancel →
Delete Variant... → Confirm Delete Variant: Yes, only after the description
proof → OK. Aliases are `sha256:871ce0bd…` (Variant Management),
`sha256:ea7b0a5a…` (Edit Project Variant) and `sha256:c2af8f43…` (Confirm Delete
Variant) in `config/dialog-structural-identities.json`. The step needs the
interactive foreground lease (`FOREGROUND_BUSY` when another instance holds it).

Transaction: back up the project bytes, delete in the UI, readback (the target is
gone and the count is −1), native standard save (`DM_SaveSingleDocument`), close
documents, close the project, reopen, compile, then census readback. The census
must equal the original minus the target (`VARIANT_DELETE_READBACK_MISMATCH`).
Sibling files must be unchanged and no file may be created or removed
(`VARIANT_DELETE_UNRELATED_FILE_CHANGE` with `changed`, `created`, `removed`),
except what the native save writes: a created or changed `<stem>.PrjPCBStructure`
and new `History\*.Zip` files, listed with hashes in `native_save_files`
(`{path, sha256, rule, change}`) of the result and the receipt; the same rules
and the round-trip reserialisation note as for `design.variant.apply` apply. Any later failure restores the project
bytes, returns the native-save files to the pre-op snapshot as for apply
(`native_save_rollback` in the rollback result), moves aside any other sidecar Altium created (`.PrjPcbVariants`, `.Annotation`
→ `*.etch-rollback-<time>`), reopens and verifies the census:
`VARIANT_DELETE_ROLLED_BACK` (422), or `VARIANT_ROLLBACK_FAILED` (500).

Proofs on a test machine: non-tail, tail and sole deletions; wrong-target requests
refused with the project unchanged; a forced post-save rollback; a blocked and an
approved `delete_plan`; refusals for a missing ledger (`VARIANT_APPROVAL_INVALID`),
an unapproved plan and a wrong `expected_plan_hash` (both `VARIANT_PLAN_STALE`), and
an approval replayed on a changed project (`VARIANT_APPROVAL_REQUEST_STALE`), each
leaving the bytes unchanged. An approved delete removed exactly one variant, left
the siblings unchanged and held on cold readback in separate jobs; replaying the
consumed approved plan is refused with `NATIVE_STATE_STALE`.
Contract tests: `tests/test_variant_delete_approval.py`.

### Run an allowlisted script (`system.script.plan`, `system.script.apply`)

etch runs a DelphiScript, VBScript or JScript procedure inside Altium only when
the host allows that exact script file. The host keeps the allowlist in
`script-allowlist.json` in the plugin instance root, as
`{"sha256": ["<64 hex>", ...]}`. The repository never ships one. Without the
file every script is refused (`SCRIPT_ALLOWLIST_ABSENT`, 403). An unreadable
file gives `SCRIPT_ALLOWLIST_INVALID`, and a script whose SHA-256 is not listed
gives `SCRIPT_NOT_ALLOWLISTED`.

1. `system.script.plan` (read-only). Params: `script_path` (`.pas`, `.vbs` or
   `.js`), `entry` (a plain procedure identifier, `SCRIPT_ENTRY_INVALID`
   otherwise), `plan_path`, optional `script_project_path` (`.PrjScr`) and
   optional `target_project_path` (the design project the script works on). It
   hashes the script and checks the allowlist. Then it writes a hash-bound plan
   with the script hash, the entry, the language, the optional script-project
   hash and a pull of the targeted projects' open documents
   (`documents_before`). The pull covers only the script project and the
   target project. Other open workspace projects are only counted
   (`other_open_projects`); their documents are never listed, hashed or named.
   A document of a targeted project outside every allowed root refuses with
   403 `SCRIPT_SCOPE_OUTSIDE_ALLOWED_ROOTS` (details: the project and the
   document index), before anything is written or run. The plan has the
   shared plan shape, so `plan.review` and `plan.approve` accept it: one
   `script.run` operation (script hash, entry, language, script-project hash,
   target project) at `required_tier` `top`, an empty `blockers` array, and
   the `policy_hash` and `provider_fingerprint` the sealed decision binds.
2. A person approves the plan with `etch release approve` (sealed, single-use),
   or `plan.review` + `plan.approve` (tier `top`, a directive reference).
3. `system.script.apply` (destructive). Params: `plan_path`,
   `expected_plan_hash`, `approval_path`, `attribution_ledger_path`,
   `receipt_path`. It re-checks the plan hash and the plan's policy and
   provider hashes (`SCRIPT_PLAN_STALE`), the script
   hash (`SCRIPT_HASH_MISMATCH` after any edit: re-plan and re-approve), the
   script-project hash and the allowlist (a hash removed after approval no
   longer runs), then the sealed approval. Every target needs the approval; the
   candidate-folder exception does not apply to scripts. Then it runs the entry
   through Altium's scripting-system process (`ScriptingSystem:RunScript` with
   `ProjectName` and `ProcName`). A standalone script (no `script_project_path`)
   runs as the only member of a temporary `.PrjScr` written into the run's own
   scratch folder (`<work root>\_script-runs\run-<32 hex>\EtchRun-<12 hex>.PrjScr`,
   CRLF, absolute `DocumentPath` to the script; nothing is written into the
   script's folder); the wrapper is closed (never saved) and deleted after the
   run, also on failure, the emptied job folder with it, and named in
   the receipt's `script_wrapper` (RunScript on a bare script raised Altium's
   `Error` message and hung the job). The run is guarded by one dialog policy:
   only Altium's one-button `Error` message (`TMessageForm`, structural alias
   `sha256:f54db8d2...`) is answered, by pressing `OK` (`BM_CLICK`); that is a
   run-time error in the script and answers 422 `SCRIPT_RUNTIME_ERROR` after the
   receipt is written (`process_error` set, `runtime_error_dialog` names the
   window and control, `documents` shows the partial side effects on the
   targeted documents; details carry `receipt_path` and `documents`). Any other
   window fails closed as before. The receipt (`etch.system.script.apply.receipt/v1`)
   carries the plan hash, script hash, entry, any process error and a diff of
   the targeted projects' open documents before and after (`changed`,
   `opened`, `closed`, `unchanged`). Each document row holds `sha256`,
   `modified` and, for a SchDoc/PcbDoc open in memory, `primitives` (count)
   and `fingerprint` (order-free hash of the primitives), so an edit made
   without PreProcess/PostProcess (same bytes, no modified flag) still shows
   in `changed`; each `changed` entry lists its differing `fields`. The count of other open projects before
   and after (`other_open_projects`), plus the approval attribution. A
   supplied `approval_path` that is not a string refuses with 409
   `APPROVAL_INPUT_INVALID` (no details), like every generic-channel apply.

Over MCP both actions are left out of a default `etch_search` (shown with
`include_hidden=true`). Read-only access refuses `system.script.apply`;
restricted access makes it the user's step. The CLI twin is
`etch call system.script.plan` / `etch call system.script.apply`.

### Approval-input refusals (`APPROVAL_INPUT_INVALID`)

Every caller-supplied approval input goes through one shared helper
(ProviderData `ApprovalInputs`, mapped once onto the HTTP surface). Bad input
refuses typed, never as `INTERNAL_ERROR`:

- 409 `APPROVAL_INPUT_INVALID`, details `{path}`: the file is missing,
  unreadable, not JSON, or not a JSON object.
- 409 `APPROVAL_INPUT_INVALID`, no details, with the core's message: a
  `design.pcb` approval ledger fails its contract. That covers an unsupported
  schema or version, a failed content hash, a ledger not bound to the freshly
  reproduced request, a missing `approved_by`, non-array `approvals`, or a
  tampered approval tuple.
- Wrong-typed fields (a number where a string or array is expected) count as
  absent. They refuse through the contract's own code, never as a JSON type
  error.

The variant chain uses the same helper with its own code,
`VARIANT_APPROVAL_INVALID` (see above). Existing typed codes are unchanged.

| Channel | Actions | Inputs | `APPROVAL_INPUT_INVALID` when | Kept codes |
| --- | --- | --- | --- | --- |
| Generic `approval_path` | `design.annotation_swap.apply`, `project.options.apply`, `design.outjob.apply`, `design.workspace.apply`, `design.draftsman.apply`, `pcb.eco_from_schematic`, `project.convergence.apply`, `library.state.apply`, `design.pcb.apply`, `system.script.apply` | `approval_path`, `attribution_ledger_path` | Either file is missing, unreadable, corrupt or non-object. An absent attribution ledger is still an empty ledger. | 422 `DOCUMENT_SCHEMA_INVALID`, 409 `DOCUMENT_HASH_STALE`, 422 `APPROVAL_DECISION_MISSING`, the decision-contract codes, 403 `APPROVAL_DECISION_UNSEALED` / `APPROVAL_DECISION_MAC_INVALID` / `APPROVAL_PRINCIPAL_MISMATCH` / `PRINCIPAL_TIER_NOT_ALLOWLISTED`, 422 `APPROVAL_LEDGER_INVALID`, 409 `PLAN_HASH_STALE` / `APPROVAL_SIDECAR_BINDING_STALE` / `APPROVAL_BINDING_STALE` / `APPROVAL_TIER_MISMATCH` / `APPROVAL_REPLAYED`, 403 `PRINCIPAL_ASSERTION_REVOKED` |
| design.pcb ledger | `design.pcb.plan`, `design.pcb.apply` | `approval_ledger_path` | The file is unreadable or corrupt, or the ledger contract fails | 404 `APPROVAL_LEDGER_NOT_FOUND` (missing file), 422 `JSON_DOCUMENT_INVALID` (parseable non-object) |
| Plan lifecycle | `plan.review`, `plan.approve`, `plan.reject` | `plan_path`, `review_path`, `assertion_path` | Any of these files is missing, unreadable, corrupt or non-object | 422 `DOCUMENT_SCHEMA_INVALID`, 409 `DOCUMENT_HASH_STALE`, 422 `PLAN_SHAPE_INVALID`, 409 `PLAN_REVIEW_STALE`, the assertion-contract codes (403) |

`design.workspace.apply` follows the candidate-target rule of `design.pcb.apply`: without
`approval_path` (and outside a composite) a DsnWrk whose own path and every desired member
`project_path` are candidate targets applies with no sealed approval (receipt
`approval: "candidate-target"`). A relative or empty member path is no candidate; any other
target keeps the generic channel above.

`design.workspace.apply` reopens the operator workspace from its own file (never from the
journal's `.operator-workspace.DsnWrk` backup copy, which is used only when the original
changed during the job); `OPERATOR_WORKSPACE_PATH_DRIFT` (422) when the reopen lands on
another path. An operator workspace with no file on disk (unsaved/default) is refused before
any change with `OPERATOR_WORKSPACE_UNSAVED` (409). `workspace.inspect` reports Altium's current workspace as `workspace_path` when it
lies below a work root (else null) and `workspace_in_work_root`.

Ordering: every generic-channel apply runs a plan-independent preflight
first. The preflight reads both files and checks the stamp, decision and
ledger shape. It runs before the action takes its provider lock, resolves or
opens a project, runs a native comparison, writes a plan or report, backs up
or touches the UI. The plan-bound checks (binding, tier, replay) still run at
the existing `Require` point.

The preflight is skipped when no `approval_path` is supplied: the daily
`pcb.eco_from_schematic` route and no-op applies stay approval-free. It is
also skipped inside a composite member, where the composite attribution
rules. An apply that supplies a bad `approval_path` now refuses even when its
plan is a no-op.

`design.pcb.plan/apply` read the ledger before any document access. `plan.*`
never enters the Altium object model.

Candidate targets need no approval on these routes (same anchored rule
everywhere: under `<work root>\canaries\`, or under the daily work root
outside every release root, with no reparse point on any existing segment
from the drive root to the target; a failed attribute read refuses):

| Route | Candidate target | Release root and everywhere else |
| --- | --- | --- |
| `schematic.sheet_book.apply` | applies, no approval | not allowed |
| `schematic.sheet_plan.apply` | applies, no approval | sealed `approval_path` |
| `design.pcb.apply` | applies without ledger or sealed approval; receipt `approval: "candidate-target"` | `approval_ledger_path` plus sealed `approval_path` |
| `project.options.apply` | applies without sealed approval when `approval_path` is absent (the project must also be under `<work root>\canaries\`, else 403 `PROJECT_OPTIONS_CANDIDATE_REQUIRED`); receipt `approval: "candidate-target"`, no attribution entry | not allowed |
| `design.annotation_swap.apply` | applies without sealed approval when `approval_path` is absent and the project, board and every derived resource (schematics, `.Annotation`) are candidate targets (else 403 `ANNOTATION_SWAP_APPROVAL_REQUIRED`); receipt `approval: "candidate-target"`, no attribution entry | sealed `approval_path` plus `attribution_ledger_path` |

### Test-only approvals (development builds only)

A development build of etch can carry a test-only approval channel for scratch
test-machine instances (`"test_operator": true`, server.json
`testOnlyHostApprovals`). It is compiled only when the private build props set
`EtchTestHostApprovals` (constant `ETCH_TEST_HOST_APPROVALS`). A public build has
no test-approval code: `"test_operator": true` fails closed with
`TEST_APPROVAL_NOT_PERMITTED` (`reason=not-in-this-build`), and a `server.json`
carrying `testOnlyHostApprovals` is ignored with one
`server-config-ignored-keys.txt` diagnostic. A document carrying the test
markers (`test_only`, the `org.etch.test-only-*` schemas) is refused on the
operator path with the same code.

### Plan handles (`plan_id`)

Every IR plan action (`design.pcb.plan`, `design.outjob.plan`,
`design.draftsman.plan`, `design.workspace.plan`, `design.variant.plan`,
`library.state.plan`, `design.state.plan`) returns a `plan_id`
(`pl-<family>-<yyyymmddThhmmss>-<hex8>`, families `pcb`, `outjob`,
`draftsman`, `workspace`, `variant`, `library`, `state`) and a compact
`plan_summary` (operations per action and per type, blockers, plan hash,
plan path) plus `next`. The full plan stays in its file. Without `plan_path`
(and `approval_request_path` where the action has one) the plan files land in
the handle folder `<instance work root>\_plans\<plan_id>\` beside `handle.json`,
which records the plan parameters, the plan hash and the binding.

- Apply by id: `design.*.apply` / `library.state.apply` with `plan_id` alone
  resolves the path, the bundles, the plan file and the expected hash from the
  handle. Explicit params still work (the old `plan_path` + hash shape stays);
  a value that differs from the bound one refuses 400
  `PLAN_ID_PARAM_CONFLICT`, a param the apply does not take 400
  `PLAN_ID_PARAM_UNKNOWN`, a plan id of another family 400
  `PLAN_ID_FAMILY_MISMATCH`, an unknown id 404 `PLAN_ID_NOT_FOUND`, a
  malformed id 400 `PLAN_ID_INVALID`, a plan param named `plan_id` 400
  `PLAN_ID_NOT_A_PLAN_PARAM`.
- Review, approve, reject by id: `plan.review`, `plan.approve` and
  `plan.reject` take `plan_id`; `review.json`, `approval.json` and
  `rejection.json` default into the handle folder (400
  `PLAN_ID_NO_PLAN_FILE` when the handle has no plan file).
- Binding (scope hash): the board, OutJob, Draftsman, workspace and variant
  families bind the plan to a hash over every object the plan reads or
  writes. When the document changed outside that scope since the plan, apply
  re-observes, re-plans with the same operations and applies the rebased plan:
  the reply says `plan_binding: "rebased"` with `rebase.from_plan_hash`,
  `to_plan_hash`, `scope_hash`. A change inside the scope refuses 409
  `PLAN_SCOPE_STALE` with `expected_scope_hash`, `fresh_scope_hash`,
  `fresh_observed_bundle_path` and the re-plan call as `next`.
- `strict: true` (plan or apply) keeps the whole-document hash: any document
  change since the plan refuses with the action's own stale code, no rebase.
- A rebased plan has a new plan hash, so an approval sealed for the old hash
  no longer matches and apply refuses: outside canary and candidate targets a
  rebased plan needs a fresh review and approval.
- `library.state` and `design.state` keep the whole-document binding (they
  have no IR-v2 bundles yet); `plan_id` still resolves their params.

CLI: `etch release plan ... [--strict]` prints the reply with `plan_id`;
`etch release apply --plan-id ID [--strict]` (and `etch apply --plan-id ID`);
`etch release review-plan --plan-id ID` runs `plan.review`. MCP: `etch_plan` `strict`, `etch_apply` `plan_id` +
`strict`, `etch_review_plan` `plan_id`.

### Plan-input refusals (`PLAN_INPUT_INVALID`)

Every apply action reads its saved plan (`plan_path`) through the same shared
helper: ProviderData `SavedPlanInputs`, which calls `ApprovalInputs` with the
code `PLAN_INPUT_INVALID`. The Poc maps the result once, in
`ApprovalInputGuard`. A bad plan refuses typed, never as `INTERNAL_ERROR` or
`ALTIUM_OPERATION_FAILED`:

- 409 `PLAN_INPUT_INVALID`, details `{path}`: the plan file is missing,
  unreadable, not JSON, or not a JSON object.
- 409 `PLAN_INPUT_INVALID`, no details, with the core's message: a check
  that used to throw untyped fails. That covers the plan core's schema,
  version and content-hash contract, where no typed code existed before, and
  a wrong-typed field the action reads before its staleness comparison.
- Codes that were already typed are unchanged. A wrong-typed field those
  checks read counts as absent and refuses through that code.

The plan is read right after the approval preflight. That is before the
action takes its provider lock, resolves or opens a project, runs a native
comparison, backs up, writes or touches the UI. The saved-vs-fresh
staleness comparison still runs at its existing point, with its existing
code.

| Action | Input | `PLAN_INPUT_INVALID` when | Kept codes |
| --- | --- | --- | --- |
| `design.pcb.apply` | `plan_path` | File missing/unreadable/corrupt/non-object; design-plan schema, version or content hash fails | 409 `DESIGN_PLAN_STALE` |
| `design.outjob.apply` | `plan_path` | File problem; OutJob-plan schema, version or hash fails | 409 `OUTJOB_PLAN_STALE` |
| `design.draftsman.apply` | `plan_path` | File problem; Draftsman-plan schema, version or hash fails | 409 `DRAFTSMAN_PLAN_STALE` |
| `design.workspace.apply` | `plan_path` | File problem; workspace-plan schema, version or hash fails | 409 `WORKSPACE_PLAN_STALE` |
| `project.options.apply` | `plan_path` | File problem | 422 `PROJECT_OPTIONS_PLAN_SCHEMA_INVALID`, 409 `PROJECT_OPTIONS_PLAN_HASH_STALE`, 409 `PROJECT_OPTIONS_PLAN_STALE` |
| `design.annotation_swap.apply`, `design.annotation_swap.trial` | `plan_path` | File problem; `operations`/`expected_netlist_delta` not arrays of objects, `blockers` not an array, `schematic_update_method` not a string, `pcb_swap_metadata_changes` not an array | 422 `ANNOTATION_SWAP_PLAN_SCHEMA_INVALID`, 409 `ANNOTATION_SWAP_PLAN_HASH_STALE` (details `{expected, actual}`), 409 `ANNOTATION_SWAP_PLAN_STALE` |
| `pcb.eco_from_schematic` (saved plan, not `plan_now`) | `plan_path` | File problem; an operation `decision` that is not a string, `project_resource`/`pcb_resource` without a string `sha256`, a malformed `selection` | 422 `ECO_PLAN_SCHEMA_INVALID`, 409 `ECO_PLAN_HASH_STALE`, 422 `ECO_PLAN_SHAPE_INVALID`, 409 `NATIVE_STATE_STALE`, 409 `ECO_PLAN_STALE` |
| `project.convergence.apply` | `plan_path` | File problem; the composite-plan contract fails (schema, version, hash, graph, partition, summary, tier) | 409 `PROJECT_CONVERGENCE_PLAN_STALE` |
| `library.state.apply`, `library.state.review` | `plan_path` | File problem | 400 `LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED`, 409 `LIBRARY_BUNDLE_HASH_STALE`, 409 `LIBRARY_PLAN_STALE` |
| `schema.migration.compatibility`, `schema.migration.apply` | `plan_path` | Present file is unreadable, corrupt or non-object | 404 `FILE_NOT_FOUND`, the migration-core codes |
| `state.moves.verify`, `state.moves.commit` | `plan_path` | Present file is unreadable, corrupt or non-object | 404 `FILE_NOT_FOUND`, the declared-move core's codes |

`LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED` names the `schema` and `version` found and
the expected ones (`org.etch.library-bundle` / `org.etch.library-plan`,
`1.0.0`); `details` repeats them with `path` and a `hint`. A bundle written
under a schema name etch does not know converges once its `schema` is set to
the expected `org.etch.` name (the client restamps `content_hash` for local
files).

The approval chain's own plan reads keep their codes. `plan.review`,
`plan.approve` and `plan.reject` refuse as `APPROVAL_INPUT_INVALID`, and the
variant chain refuses as `VARIANT_APPROVAL_INVALID`. The Altium-free ProviderDataCli (`etch.dll`) runs
the same readers: `etch verify-plan-input --kind <kind> --plan <path>
[--expected-hash <hash>]`.

### Output folders before mutation (`OutputFolders`)

Apply-type actions settle their output paths (journal, receipt, report, artifact,
sync, DRC, ledger, summary/state) before any lock, backup or native work, after
their refusal checks (test gate, approval preflight, plan read), so a refused
request still has no side effects. One shared helper does it: Poc `OutputFolders`
over ProviderData `OutputFolderCore`. Every declared field present in the
parameters passes `ServerConfig.RequireAllowedPath`; all fields are validated
first, then each missing parent folder is created after the same allowed-root
check. A DRC report path must end in `.txt` (text) or `.html` (HTML):
native batch DRC rewrites any other extension (live, test machine: `.htm` and `.json`
became `.html`), so the report was never found and the action failed late with
`DRC_EXECUTION_FAILED` after the mutation. Such a path now
refuses up front with 400 `DRC_REPORT_EXTENSION_UNSUPPORTED`, in `pcb.drc` and in
every apply that takes `drc_report_path`. Wired: `design.annotation_swap.apply`
and `.trial`, `design.pcb|draftsman|outjob|workspace|variant.apply`,
`project.options.apply`, `project.convergence.apply`, `pcb.eco_from_schematic`,
`design.swap_optimizer.run`, `library.state.apply`/`library.converge`,
`library.release.prepare|publish`, `library.schema.apply`,
`schema.migration.apply|rollback`, `schematic.sheet_book|sheet_plan.apply`.
Offline: `ProviderDataCli output-folders-prepare --root <dir> --field name=path ...`.

### Open a project (`workspace.open_project`)

`workspace.open_project` opens a project the way an operator does and keeps it open
after the job. Params: `project_path` (allowlisted PrjPcb) and optional `compile`
(default true). It calls `IWorkspace.DM_OpenProject(path, true)` (shown in the Projects
panel), loads the project's schematic and PCB documents with `DM_LoadDocument`, compiles
when asked (clearing the transient dirty flag compile leaves on clean sheets, with the same
hash and primitive checks as `project.compile`; sheets already modified are listed in
`modified_before_compile` and left alone), and retains the project and those documents as native dependencies, so the
job lifecycle does not close them and later jobs inherit them as operator-open. Result:
`status:"open"`, `was_open`, `compiled`, `needs_compile`, `documents[]` `{path, kind,
loaded}`, `retained`. Errors: `PROJECT_PATH_REQUIRED`, `PROJECT_FILE_NOT_FOUND`,
`PROJECT_SHOWN_OPEN_FAILED`. `workspace.close_project` is the counterpart. Use it before
`design.show` + `altium.selection.get` when the selection must map schematic components to
PCB footprints: without an open, compiled project a schematic selection reports
`physical.status:"unmapped"` (`no_project_document`). Live proof (NodeMCU): open → compiled,
2 documents loaded; `design.show` U1 then `altium.selection.get` → `physical.status:"mapped"`,
`footprint_unique_id` `NLRWPDVA`.

### Object records

The read actions of C6 (`pcb.query`, `sch.query`, `altium.selection.get`, `design.show`
targets, `pcb.geometry.distance` locators) return one record format, built only by
`ObjectRecords` (schema `org.etch.object-record` 1.3.0): `document` (`pcb`/`sch`),
`kind` (lower-case, hyphenated: `component`, `pad`, `track`, `board-cutout`, `board-region` (the board's own planning region / outline-sized phantom, never a cutout), `room`,
`pin`, `net-label`, …), native `object_id`, `unique_id`, `designator` (a component's
own source designator), `physical_designator` (1.1.0, PCB components only: the annotated
Name text, e.g. `R1_CH1` in a multi-channel design; not in the fingerprint), `owner` `{kind, designator, unique_id, physical_designator}` for children (`designator` is the owner's source designator, the same on every channel; `physical_designator` (1.2.0, PCB only) is its annotated Name text), `pad` (pad or pin number),
`net`, `layer` (PCB), `name` (1.3.0, PCB polygons, regions and rooms: Altium's own object name, null when unnamed; not in the fingerprint), `bounds_mm` `[x1,y1,x2,y2]` (null when an object has no bounds,
never zeros), `mapping` (schematic only) and `unavailable_fields`. The `locator`
`{document_path, document_sha256, identity, unique_id, guid, dimension_guid,
fingerprint_sha256}` says how a later action finds the object again: `unique_id` for all
schematic kinds and for PCB components, pads and rooms (they survive save/reopen),
`fingerprint` for every other PCB object (vias, tracks, arcs, fills, regions, polygons,
texts, generated dimension tracks/text): they have no persisted id, and their public
`IPCB_Primitive2.GetGUID` regenerates on every load of a file that never stored GUIDs (live:
AD26 example board, new GUID per open for every free kind), so they resolve by
`fingerprint_sha256` and match only while the object is unchanged; `guid` and
`dimension_guid` stay in the locator as handles valid for the current open only.
Locators labelled `guid` or `dimension_parent` by older releases still resolve.
`fingerprint_only` when no usable id exists. The fingerprint hashes
kind, ids, owner, net, layer, native bounds and typed geometry; a mutating follow-up
re-validates it and refuses when it changed.

### Show an object (`design.show`)

`design.show` selects and frames one known object in the live editor for the operator.
Params: `document_path` (PcbDoc or SchDoc), `target` and optional
`selection:"replace"`. Target kinds: PCB `net` (`name` or `unique_id`), `pad`
(`unique_id`, or `designator` + `pad`), `component` (`unique_id` or `designator`),
`primitive` (`unique_id`), `drc-violation` (`violation`: one `pcb.drc` `violations[]`
row, optional `fallback_bounds_mm`); schematic `schematic-pin` (`unique_id`, or
`designator`/`owner_unique_id` + `pad`) and `schematic-component` (`unique_id` or
`designator`; every placed part of a multipart designator); and `locator` (an object
record's `locator`, or the whole `record`). A locator resolves by its `identity`:
`unique_id`, `fingerprint` (the PCB object whose current record has that
`fingerprint_sha256`), legacy `guid` (`IPCB_Primitive2.GetGUID`) or legacy `dimension_parent` (selects the owning
dimension, strategy `owner`); `fingerprint_only` is never selected, only its bounds are
framed (PCB). A changed `document_sha256` is not a refusal: the object is resolved again
and `fingerprint_matches` reports whether it changed. The document is shown without
hiding the operator's other documents (`OpenShownDocument(hideOthers:false)` through the
foreground lease) and must become the current view (`DOCUMENT_FOCUS_MISMATCH`). A document
that is not open needs `retain_document_path` equal to `document_path`
(`SHOW_DOCUMENT_NOT_OPEN`), otherwise the job lifecycle would close it again; a
`retain_document_path` naming another document is refused (`SHOW_RETAIN_PATH_MISMATCH`). Libraries: a
`.PcbLib` takes target `{"kind": "footprint", "name": ...}` and a `.SchLib` `{"kind": "symbol", "name": ...}`;
the library is focused and the named item made current (`FOOTPRINT_NOT_FOUND`, `SYMBOL_NOT_FOUND`,
`SHOW_LIBRARY_ITEM_NOT_CURRENT`; without `name` the library is only focused). This is the headless setup for
`ipc_footprint.finalize_focused`. A Harness wiring diagram (`.WirDoc`) takes target `{"kind": "document"}` only:
it is opened as `HarnessWiringDiagram` through the same native show path and focused, nothing is selected
(result `strategy:"document"`, `native_kind`; `SHOW_DOCUMENT_KIND_MISMATCH` if the opened document is another kind).
`workspace.show_document` opens a `.WirDoc` by path too (kind `HarnessWiringDiagram` when `kind` is omitted);
`.LdrDoc` and other unknown kinds are still refused with `UNSUPPORTED_DOCUMENT_KIND`. PCB: a 3D view
is switched to 2D (typed preparation, then `PCB:SwitchTo2D` at animation speed 0; no render
profile; `PCB_SHOW_REQUIRES_2D`), the selection is cleared and the targets selected (a net:
its members and the net object), and the union of `BoundingRectangleForSelection` (at least
2 mm) is framed with a 1.3x margin by `ZoomOnRect`; the target centre must project inside the
editor client area (`PCBLocationToClient`), with one retry at 2.6x, else
`SHOW_TARGET_NOT_VISIBLE`. A DRC row resolves `primitive1/2` by `unique_id` (a pad without
one by owner designator and pad name). When an object is missing, ambiguous, has no
identity, changed type, or its current `BoundingRectangle` differs from the row's stored
`bounds_mm` (moved), the row is stale: the stored bounds (or `fallback_bounds_mm`) are
framed, nothing is selected, `identity_resolved:false`, `selection_strategy:"bounds-only"`
and `stale_reason` says why. DRC is never run. Schematic: the owner component of a pin (or
the component itself) is selected after top-level objects are deselected, then
`Zoom_Selected`; the pin's record, `location_mm` and compiled id are returned with
`pin_selected_directly:false`; no client-area readback exists for schematics
(`center_visible:null`). Selection and camera stay (they are the purpose); the source
SHA-256 (`SHOW_MUTATED_FILE`) and the modified flag (`SHOW_MODIFIED_DOCUMENT`; the flag is
never reset, it stays set) must be unchanged (`ReadOnlyDocumentGuard`, `read_only_unchanged`). No dialog is declared: the host monitor fails any unknown dialog
closed. Objects are returned as object records (at most 64), all units mm.

### Selection snapshots

`altium.selection.get` (`etch selection`) reads what the operator has selected in the
document that owns Altium's current view (`.PcbDoc` or `.SchDoc`; anything else is
`422 SELECTION_DOCUMENT_UNSUPPORTED`, no view `409 ACTIVE_VIEW_MISSING`, a view without a
document `409 ACTIVE_DOCUMENT_MISSING`, an unsaved document `409 SELECTION_DOCUMENT_UNSAVED`).
It is passive: no Show/Open/Compile, no foreground lease, no selection or camera writes and no
declared dialogs (the global monitor fails unknown dialogs closed); a missing SCH server is
`503 SCH_SERVER_UNAVAILABLE`, never started implicitly. PCB authority is Altium's selected-object
list (`GetState_SelectecObjectCount`/`IPCB_BoardHelper.GetState_SelectecObject`), unfiltered, so a
selected board outline appears (as `fingerprint_only`); component children appear only when
their own flag is set. Schematic objects come from `ObjectRecords.SchObjects` plus
`GetState_Selection` (a selected parent suppresses its children's flags). The selection is read
twice; differing records, a changed file SHA-256 or a flipped `Modified` flag fail
`500 SELECTION_READ_MUTATED` (a pre-existing `Modified=true` is kept, never cleared). Every object is
an [object record](#object-records). Schematic records carry `mapping`
`{logical:{nets}, physical:{status, reason, pcb_document, footprint_unique_id, compiled_parts,
footprints, project_pcb_count, loaded_pcb_count}}`, read from the compiler's existing data:
compiled source handle → physical designators → flattened `DM_UniqueId` → PCB `SourceUniqueId`
on the loaded project board, never a designator match. `status` is one of
`mapped|unmapped|ambiguous|no_pcb|unannotated`; v1 maps only single-PCB designs with exactly one
compiled source instance and one footprint (`multiple_pcb_unverified`,
`multiple_compiled_source_instances`, `compiled_source_part_missing`, `pcb_not_loaded`,
`pcb_footprint_missing`, `ambiguous_pcb_footprint` otherwise); non-component rows are
`unmapped`/`logical_only`. A record's `net` is set only when the object maps to exactly one
compiled net, so a recompile that changes it makes a schematic locator stale. The response holds
`snapshot_id`, `utc`, `snapshot_age_s`, `context` (`current_layer` and `viewport_mm` for PCB, null
viewport for schematic, `view_pixels`, `project`, `active_variant`), a `summary` (counts by kind,
net, component = designator or owner designator, identity, schematic component mapping status;
union `bounds_mm`) and one page of objects ordered by kind, unique id, GUID, fingerprint.
Paging: `page` (0-based, default 0) and `page_size` (1..1000, default 200), echoed with
`page_count`/`next_page`; read further pages with `snapshot_id`, which touches nothing in Altium.
Snapshots are immutable and kept in memory (16, least recently used evicted, no TTL); after
eviction or a Worker reload a `snapshot_id` is `404 SNAPSHOT_MISSING`. A fresh call is "use what
is selected now". `altium.selection.validate` takes `snapshot_id` or `objects` (records or bare
locators) and re-finds each object in its already-open document (never opens one,
`409 DOCUMENT_NOT_OPEN`): `unique_id`/`fingerprint`/`guid` must match exactly one object (else `missing` or
`ambiguous`; a changed free primitive is `missing` under `fingerprint`), a legacy `dimension_parent` child is found through its dimension's GUID,
`fingerprint_only` is `unverifiable`; a matched object is `unchanged` or `changed` by fingerprint
(with `changed_fields` and the current record). A document SHA change alone is not stale. Any
object that is not `unchanged` fails `409 SELECTION_STALE` with the per-object diff; mutating
follow-ups use the same internal `SelectionActions.RequireFresh`.

### Reply units (H170 point 4)

`pcb.query` and the MCP `etch_spatial` answers (and `pcb.copper.inspect` for the unit) give the board's display unit as a top-level
`board_unit` (`"mm"`/`"mil"`, null when the source did not record it) and an integer `<base>_nm` next to every
`<base>_mm` number or number array (mm shown -> nm: shortest decimal x 10^6, ties away from zero; equals
`CoordToNm` for coordinates). Every existing field stays byte-identical; keys with `area` or `_per_`, `units`
subtrees and keys whose `*_nm` already exists get no sibling. Other read families follow (U7B/U7C).

### Native queries (`pcb.query`, `sch.query`)

Both run Altium's own query language read-only on one document: params
`{path, expression, limit}` (`limit` 1..5000, default 200). The result
(`org.etch.pcb-query` / `org.etch.sch-query` 1.0.0) carries `match_count`,
`returned`, `truncated`, `source_sha256` and `matches`: each match is an
unchanged object record plus an `extra` object with the query-only values
(PCB `length_mm`/`width_mm` for tracks and arcs, `pin_package_length_mm` for
pads, `net_length {routed_length_mm, pin_package_length_mm, total_length_mm}`
for nets, routed length for from-tos; schematic `length_mm` for pins, wires,
lines and arcs, and `line_width_enum`, the native `TSize` style 0..3, never mm).
Matches that cannot be read as a record are listed in `unresolved` with a reason,
never dropped. `pcb.query` validates with the board expression manager
(`IsExpressionValid`, non-modal; `400 PCB_QUERY_INVALID` with `line`, `char`,
`message`), evaluates through `HighlightByExpression(eHighlight_Select)` and
restores every object's selection flag exactly (`QUERY_SELECTION_RESTORE_FAILED`
otherwise). `sch.query` shows the document without hiding other tabs, rejects
PCB-only identifiers before dispatch (`400 SCH_QUERY_DIALECT` with a suggestion,
table `config/sch-query-dialect.json`), and evaluates the current-document filter
scope 1 with `SchFilterResultSet.Refresh(false)`, which never applies the filter
to the document; results are joined to the SDK objects by native UniqueId. An
identifier the table does not know opens Altium's modal parser prompt
(`#32770` "X2"); the action declares only that prompt's **Cancel**, never
OK/Continue, and fails with `400 SCH_QUERY_INVALID` and the parser message. The
prompt's profile matches any X2 OK/Cancel box; Cancel-only in a read-only action
is fail-safe, and any other dialog fails the action closed. Both actions hash the
source first, restore a clean document's modified flag and fail with
`500 QUERY_MUTATED_FILE` if the bytes changed; nothing is saved.

### Compiled-design questions (`etch ask`, `etch summary`, `etch erc-config`)

These are client-side reads; they add no host action. `etch ask` and `etch summary` read the design export
(`org.etch.design-export` 1.6.0), live, cached, saved or from a snapshot, and run no user code. A query names a
source (`nets`, `pins`, `parts`, `classes`, `diff_pairs`, `sheets`, `variants`) or a preset (`multi-driver`,
`single-pin-nets`, `unconnected-pins`, `rails`, `cross-sheet`, `diff-pairs`, `classes`, `hierarchy`,
`variants`). It can add filters (`FIELD OP VALUE`, all must hold; `= != < <= > >= ~`; `a|b` matches any of them), a
field list, `group_by` (one row per value with `count` and `members`) and a variant. Results stop at `limit`
(default 50) with `truncated` and a refine `hint`. A net's `pins` field joins each pin with its part kind, value
and electrical type. `drivers` counts Output, IO, OpenCollector and Power pins. A variant removes the pins of its
Not Fitted parts from every net and puts each alternate part in `mpn`.

The export reads these fields from the compiled model:

- `schematic.connectivity.inspect` / the `schematic-connectivity` scope: each pin carries `electrical`
  (`INetItem.DM_Electrical`), and the result carries `differential_pairs` (positive and negative net names from
  the flattened document's `DM_DifferentialPairs`).
- `variant.inspect` / the `project` scope: each variant carries `variations` (`designator`, `kind` from
  `DM_VariationKind`, `alternate_part`).
- the same connectivity result carries `sheet_hierarchy`: each logical SchDoc with the file names of the sheets its
  sheet symbols reference (`IDocument.DM_ChildDocuments`).

The export writes these to `components[*].pin_types`, `classes.schematic_differential_pairs`,
`project.variant_variations` and `project.sheet_hierarchy`. `project.compile` (`compiled`, `needs_compile`,
`violation_count`) is written only when a readback carries it; design-state scope values drop these observation
fields, so a live export has none and `etch summary` reports `stale: null`. Older exports lack these keys.
In that case, driver filters and the hierarchy return a note instead of an answer.

`etch erc-config` reads the existing `project.options.pull`, which uses the typed project option getters
`IProject.DM_ErrorLevels` and `IProjectProperties.DM_ErrorLevelsForConnections`. It is read-only, needs no
compile and saves nothing. It returns `org.etch.erc-config`: each violation type with its level (`fatal`, `error`,
`warning`, `no_report`), the disabled types, `severity_counts`, the connection matrix as source -> target -> level,
and the cells that report.

### DRC display (`render.document` `drc`)

`drc: true` (PcbDoc only) runs Altium's batch DRC (`IPCB_Board.RunBatchDesignRuleCheck`, the
board's own rules, no collision pass; report `<stem>-render-drc.html` in `output_directory`) and
then captures the board with Altium's own violation display: the transient violation objects
Altium leaves after a DRC, drawn on the **DRC Error Markers** and **DRC Detail Markers** system
layers (shown for the capture, restored afterwards), e.g. the Net Antennae marker on a stub via.
Colours are Altium's DRC colours; whether Altium draws the detail glyph or the overlay pattern
follows Altium's own *DRC Violations Display* preferences. Combines with `pcb_region_nm`,
`highlight` and `layers`; the capture is never taken from the cache. After the capture the
transient violations and error markers are cleared (`PCB:ResetAllErrorMarkers`), so the render
leaves the board as it found it. The result carries `drc: {display, layers, drc_passed,
violation_count, violations, report, cleared_after_capture}`. A SchDoc fails
`RENDER_DRC_PCBDOC_ONLY`; a layer Altium cannot resolve fails `RENDER_DRC_LAYER_UNAVAILABLE`.
`etch render --violation N` frames violation N (bounds of the objects Altium names, plus
`--margin`) and sets `drc`.

### Highlighted renders and camera tokens (`render.document`)

`render.document` takes three optional, read-only extensions. They render
exactly one `2d` view without `layers`, and they cannot be combined with
`selected_unique_ids` (`HIGHLIGHT_SELECTION_CONFLICT` / `RENDER_FRAMING_CONFLICT`) or with
`resource_*` bindings. Their captures never come from the render cache: PCB frames are
always re-rendered, schematic frames are taken with `force`, and capture names carry a
hash of the request. `highlight:{expression, mode, net_name?, color_bgr?}` emphasises query
matches. PcbDoc modes are `filter` (default), `dim`, `dim-thicken`, `graph-thicken`
(`HighlightByExpression` with `eHighlight_Filter` / `Dim` / `Dim+Thicken` /
`Graph+Thicken`) and `net-color`, which sets the net's colour override (`color_bgr`, Altium
BGR order, default white) plus the three highlight system options. Its net-composite capture
fills the net's copper in that same colour (the colour Altium draws the net in), never an
etch-chosen one. Its `expression`
defaults to `InNet('<net_name>')`. On PcbDoc, matches are enumerated as in `pcb.query`.
Existing native highlights are then cleared, and the baseline is captured at the
requested framing. The mode is applied, and the exact pre-highlight camera is reapplied,
never refitted. After the highlighted capture, the native highlight list
(`SetState_Navigate_HighlightObjectListEx`, clear existing), the net fields, the system
options and the selection are restored. A SchDoc accepts only `filter`: the dialect
preflight and the governed `Refresh(false)` count of `sch.query` run first, then
`SchFilterResultSet(1).Refresh(true)` runs under the same Cancel-only parser-prompt
policy. The filter is disposed, and `Zoom_All` restores the view. On both document kinds,
a fresh capture must equal the baseline byte for byte, or the render fails with
`422 HIGHLIGHT_CLEANUP_UNPROVEN`; cleanup is never claimed without it. On a SchDoc the Schematic editor's
Active Bar (window class `TDxpSideBar`) floats over the canvas; when it overlaps the canvas, the three captures run with
it hidden through Altium's own View -> Toolbars -> Active Bar entry. Altium builds that menu at runtime
(`PLClient:ViewToolsMenuToolbar_N`); the entry is read through the GUI manager (process launcher info, else the Toolbars
menu's action items) and its own process and parameters are dispatched through the process policy (else its action item
is executed); no dialog allow-list is declared, so any dialog meets the global dialog monitor, which blocks unknown
dialogs. The same entry shows the bar again in a `finally` block. Altium 26.12's Schematic Toolbars menu has no
Active Bar entry; there nothing is toggled and the receipt lists the entries seen (the Active Bar is then turned off with
the Advanced Settings key `UI.UseActiveBar`, applied by Altium at its next start). The state is read back (visible bar windows over the
canvas) before, after hiding and after restoring; the capture carries
`active_bar`, and a bar that does not cover the canvas again fails `422 ACTIVE_BAR_RESTORE_UNPROVEN`. The capture's
`highlight` block reports `match_count`, `matched_ids` and `matched_records` (≤64, shared
object records), `truncated`, `applied_methods`, the baseline and restored SHA-256 and
paths, `cleanup_proven` and `pixel_diff {changed_pixels, total_pixels, ratio, bounds}`.
`pcb_region_nm:[x1,y1,x2,y2]` (PcbDoc only) fits that board region with a margin (the shared
fit, then a camera scale that may zoom in: `ZoomOnRect` is inert under the render viewport), and
`camera` reapplies a token with `SetState_Camera` and the up vector, without a fit. The
two are mutually exclusive. Every PcbDoc capture returns a `camera` token
(`org.etch.pcb-camera` 1.0.0: `look_at`, `quaternion`, `zoom`, `up_vector`, `width`,
`height`, `region_nm`, `framing`). The token must be reused at the same width and height
(`RENDER_CAMERA_VIEWPORT_MISMATCH`), and its readback must be exactly equal
(`RENDER_CAMERA_READBACK_MISMATCH`). To compare two revisions, render revision A with
`pcb_region_nm` and revision B with A's token.
Single-layer PcbDoc captures (`layers`) accept the fixed display names (Top Layer, Bottom Layer,
Multi-Layer, overlays, paste, solder, Mechanical 9/11/13/15/16) and every copper layer of the
board's own stack: its stack name (e.g. `GND_L02`; spaces, dashes and underscores ignored),
`Mid-Layer n` / `Internal Plane n`, or `L<n>` = the n-th copper layer from the top. Every rule is
evaluated (pure `RenderLayerResolver`, table-tested by `tools/RenderLayerTests`); when rules match
different layers (a stack layer named `L3` that is the 4th copper layer, two stack names equal up to
case/space/dash/underscore, a stack name reading `Mid-Layer 2` on MidLayer3) the request fails
`400 AMBIGUOUS_LAYER` with `candidates` (name, v6, match, copper_position). An inner target isolates
the stack's other copper layers and keeps Multi-Layer visible. Unknown names fail with
`400 UNKNOWN_LAYER` listing `stack_copper_layers` (position, name, v6) and `fixed_layers`; two names
for one layer fail `400 DUPLICATE_LAYER`. Layers resolve once, before any view is captured, and the
capture uses that resolved layer (never re-resolved by name). The result's `layers_resolved` reports
`name`, `v6`, `match` (the highest-priority agreeing rule: fixed-name, stack-name, v6-generic,
copper-position) and `copper_position`. Board-stack layer PNGs are named `<doc>--layer-<name>-L<n>.png`. `layers` may be combined with `pcb_region_nm` (no `views`,
no highlight, no camera): one capture per layer, each framed on the region.
Pixel mapping: every 2d PcbDoc single-layer capture and every `pcb_region_nm`/`camera` capture
carries `pixel_mapping` (`native-2d-affine`): `mm_to_px` and `px_to_mm` as 2x3 affine rows in
absolute board millimetres (the `pcb.query` `bounds_mm` / `pcb_region_nm` frame, +y up) to PNG
pixels (top-left origin, +y down), `px_per_mm`, `region_px`, `framing` (the fit actually applied:
`pcb-region-fit`, `selected-fit`, `direct-fit`, `native-2d-board-fit`, `camera-token-exact`) and
`check_residual_px` (fit from `PCBLocationToClient` at points ~20000 px apart, `fit_span_mm`,
verified at a fourth). Accuracy is `accuracy_px` = +-1 px: Altium returns whole client pixels and
its rounding-vs-truncation convention is not determined; `check_residual_px` compares Altium's
transform with the fitted affine (Altium against itself), not against PNG content. A framed single capture also
repeats it as the result's `pixel_mapping`; `selected_unique_ids` mappings add it as `affine`. On
those older paths (selection, region/camera framing without layers) a failed affine check is
recorded as `{error, source: "ApiException", message}` instead of failing the render.
A highlighted PcbDoc 2d capture (`etch render --net`, `highlight` on a framed view) carries the same
`native-2d-affine` mapping of its frame; when Altium gives no 2d affine it is
`{error: "PIXEL_MAPPING_UNAVAILABLE", source: "mapping-null", reason}`, a native refusal keeps its own code.

SchDoc whole-sheet canvas capture (a build without the vector sheet export, and every SchDoc highlight frame): before
each capture the capture panels are hidden, the canvas window's client rectangle must read the same three times 60 ms
apart (the docking layout has settled; at most 2 s), and then the whole sheet is fitted to the settled canvas
(`ISchDocument.Zoom_Document`, `Zoom_All` when the build lacks it) and settled once more. The highlight frame is fitted
the same way after the filter is applied (the filter zooms to its results), so baseline, highlight and restored share
one camera. The receipt is `camera_state.canvas_settle` (`fit`, `layout_stable`, `layout_reads`, `settle_ms`).
Nothing is dismissed and no control is pressed. The PNG keeps the canvas's aspect ratio inside `width` x `height`
(the capture's `width`/`height` are the PNG's), so there are no letterbox bands. A covered or clipped canvas still
refuses `RENDER_CANVAS_OBSCURED`; the message and `details.cause` name what the window-stack test saw: the covering
window's class, title (redacted when it names a document or path), owner (`altium` or the other executable's name),
relation and screen rect, or the crop against the canvas's visible client area, plus `monitor_px` and
`virtual_screen_px`. `etch render` keeps the host's `code` and `details` on each failed document in `manifest.json`.

SchDoc region crop: `sch_region_mils:[x1,y1,x2,y2]` (SchDoc only, sheet mils, origin bottom-left, +y up;
exactly one `2d` view, no layers/highlight/camera/resource fields).

Vector first (window independent; no Active Bar, DPI or panel problems): the sheet is exported with
the overlay vector painter export, and the crop is only the root `viewBox` (scene units, y down;
`preserveAspectRatio="none"`, width/height in mm); paths and text are untouched. Sheet size = native
`GetState_SheetSizeX/Y` (`GetState_CustomX/Y` for a custom sheet); the ISO/ANSI style table is used only when the
native extent is unreadable (Altium's own styles are not ISO: "A3" = 15500 x 11100 mil). The scene scale `K`
(units/mil) must agree on both axes. Mapping check (strict): pin hot ends (native Location) and wire vertices of
up to 32 objects in the region, nearest the centre first, mapped through `mils_to_svg`, must each coincide with a
line endpoint drawn in the same object's SVG group (vector painter group id = the bare UniqueId; groups nest,
a line belongs to the innermost group; an object without its own group is checked against every drawn line
endpoint) within 0.5 mil; at least 4 points, all matched. Hidden pins and pins of another part or display mode are
not drawn and are skipped (counted as "undrawn pins skipped" in the scan reason). The sheet size comes from
GetState_SheetSizeX/Y (or GetState_CustomX/Y for a custom sheet), oriented to the drawn sheet rectangle; live Altium
already returns a portrait sheet as portrait (A4 portrait 7600 x 11500 mil = 193.04 x 292.1 mm) and a custom
sheet as TCoord. A plausible side is 10..2000 mm. The capture is an `.svg` with `render_backend`
"<overlay vector backend> (native scene, viewBox crop)" and `pixel_mapping`
`kind:"sch_region_vector"`: `mils_to_svg`, `view_box`, `sheet_mils`, `scene_units_per_mil`, `region_mils`,
`width_mm`/`height_mm` and `mapping_check` (`passed`, `checked_points`, `matched_points`,
`checked_against_own_group`, `checked_against_any_endpoint`, `worst_mils`, `tolerance_mils`, `sheet_size_source`,
`rejected_sheet_sizes`, `sources`, `misses`); the check passes only with >= 4 points matched in their own UniqueId group.
`pixel_mapping.raster` (v -> px) uses one scale, W / view_box width, for both axes; with preserveAspectRatio=none the
true y scale is H / view_box height, which differs by at most the height rounding (<= 0.5 px).
The vector path is refused (canvas fallback, reason in `render_backend`) when a non-text element of the native SVG
carries `transform=`, or when the export/check throws. `etch render` rasterizes the SVG on the client (resvg-py
in-process, a dependency of the etch package, else `rsvg-convert` on PATH; nothing is downloaded at run time; a
timeout or a PNG of the wrong size tries the next backend or is refused with a reason), keeps the SVG and writes the PNG beside it; the manifest entry carries `render_backend`, `mapping_check` and `raster`
(`backend`/`width`/`height`/`file`, or `backend:null` + `reason`).

Canvas fallback (when the vector check fails; `render_backend` then reads "native editor canvas (vector region
crop unavailable: <reason>)", the reason carries the scan counts, drawn group counts and first read error;
`selected_unique_ids` frames with Zoom_Selected, otherwise Zoom_All) crops the native-resolution SchDoc canvas (no resize) to the region and
returns `pixel_mapping` `native-sch-affine`: `mils_to_px`/`px_to_mils`/`mm_to_px`/`px_to_mm` from
`SCHLocationToClient` (argument unit calibrated on the paper at Zoom_All), `crop_canvas_px`,
`clamped_to_canvas`, `client_host`, `dpi` and `position_proof`. `etch render X.SchDoc --part U5`
(`U5@<unique_id>` for one symbol of a multi-part component; the unique id matches case-insensitively; the crop is the
symbol's sch.query bounds united with its designator label (sch.query `IsDesignator`, owner = symbol UniqueId; the
manifest's `selection.part.designator_labels` gives `included` and a `reason` when none was found) plus `--margin`) or `--region x1,y1,x2,y2` (sheet mm) build it.

Position proof (per capture, never cached): pin lines (native Location + PinLength + Orientation), body-rectangle
edges, axis-aligned wire segments and sheet-symbol edges (current part, visible pins, display-mode filtered) are
mapped through the published affine plus the crop origin. A segment matches when a drawn line (one colour,
<= 12 px thick, a different colour on both perpendicular sides, continuous along it; fills, fill/background
boundaries and text do not count) passes through all 5 probes. Segments are checked separately per axis
(vertical ones pin x, horizontal ones pin y; shorter than 10 px or leaving the frame = not checkable; at most 16
per axis, chosen in this order: body and sheet-symbol edges, then the two end segments of every column of >= 3
parallel segments with the same extent, e.g. a connector's pin column, then the rest nearest the region centre
first, so a tall single-column part keeps its aperiodic anchors and scores 16 vs 13 at a one-pitch alias), and the match count is scanned over EVERY perpendicular shift across the whole crop extent
(+-(width-1) px for x, +-(height-1) px for y), so an alias anywhere in the crop (pin pitch, a repeated part, a
grid) is seen. The proof passes only when, for both axes, the peak within +-2 px of the published offset holds
>= 75 % of the checkable segments AND every shift more than 2 px from the peak scores clearly lower (<= 50 % of
the peak, or at least max(2, 15 % of the peak) fewer): a unique peak. A 100 mil pitch below 8 px is refused up
front. `position_proof` evidence: `passed`, `reason` (`verified` | `ambiguous` | `unverified`), `detail`,
`pitch_px`, `method`, `checked_primitives`, `verified_primitives`, `axes_verified`, `primitives[]` (the first
12 checked segments: `source`/`axis`/`verified`/`frame_px` = the 5 probe points in canvas-frame px), and per axis
`axes[]`: `checked_primitives`, `peak`, `peak_offset_px`, `second_best`, `second_best_offset_px`, `window_px`,
`verdict`; plus `background_rgb` (`#RRGGBB`) and `background_source` (text saying which was used: the native sheet
colour when it covers >= 5 % of the crop, else the most frequent colour of the CROP pixels), `dpi` (window/monitor/system DPI,
awareness) and `client_host` (the canvas HWND class and client origin). A refused proof returns the same
evidence in the 422 details.

Refusals (422): `SCH_REGION_MAPPING_UNAVAILABLE` (no native SCH view exposes `SCHLocationToClient`, or the
canvas centre is not covered by an Altium window of this process), `SCH_REGION_MAPPING_UNVERIFIED`
(unit calibration failed, or the position proof failed: `reason` `ambiguous` = a second offset scores nearly
as well, `unverified` = too few segments on drawn lines at the published offset), `SCH_REGION_HOST_MISMATCH`
(window under the canvas centre is not the SchView/TDocumentForm EditorBounds picked or its parent with the
same client origin), `SCH_REGION_CANVAS_OBSCURED` (the crop is not fully inside the canvas's visible client
area = its client rect clipped by every ancestor's client rect, or a visible, uncloaked, non-minimised window
above the canvas in Z-order or a child of the canvas intersects the crop clipped to that area; a layered window
at alpha 0 paints nothing and does not count; a docked side
bar beside the canvas does not count; details `crop_screen_px`, `canvas_visible_client_px`, `covering[]`),
`SCH_REGION_DPI_UNSUPPORTED` (window not rendered at its monitor's effective DPI and not per-monitor aware,
crop off the window's monitor, a DPI-unaware thread above 96 DPI, or a system-aware thread on a monitor whose
DPI differs from the system DPI), `SCH_REGION_NOT_VISIBLE` (region off
the sheet or canvas, or outside int32 native coordinates), `SCHDOC_NATIVE_UNAVAILABLE` (no native SCH document
for the path), `RENDER_DID_NOT_STABILIZE` (no two identical native frames),
`PIXEL_MAPPING_DEGENERATE` (the native view transform is singular) / `PIXEL_MAPPING_NOT_AFFINE` (the
SCHLocationToClient samples fail the affine residual check), `RENDER_FRAMING_*` and `RENDER_REGION_INVALID` (400). Other errors: `HIGHLIGHT_MODE_INVALID`,
`HIGHLIGHT_NET_REQUIRED`, `HIGHLIGHT_NET_NOT_FOUND`, `HIGHLIGHT_QUERY_EMPTY` (404),
`HIGHLIGHT_APPLY_FAILED`, `PCB_QUERY_INVALID`, `SCH_QUERY_DIALECT`/`SCH_QUERY_INVALID`,
`RENDER_REGION_INVALID` and `500 RENDER_MUTATED_FILE` (source hash changed). A clean
document's modified flag is restored, and nothing is saved.

### Primitive distance (`pcb.geometry.distance`)

Read-only copper-edge distance between two PCB primitives through the public typed
`IPCB_Board.PrimPrimDistance` (F3). Params `{path, first, second, rule_check=false}`;
each target is exactly one of `{unique_id}`, `{component, pad}` (designator + pad
number) or `{locator}` (an object-record locator, or a whole record, from
`pcb.query`/`altium.selection.get`). Locators must name the same document, resolve
through the shared selection resolver and still match their fingerprint
(`409 DISTANCE_TARGET_CHANGED` otherwise). Track and text GUIDs regenerate on every
open of an unchanged file, so when a locator's identity no longer resolves (or it is
`fingerprint_only`), the locator's fingerprint (kind, layer, net, owner, bounds and
geometry, no GUID) serves as a reopen-stable geometry key: exactly one primitive of
the same kind with that key resolves, several fail `409 DISTANCE_TARGET_AMBIGUOUS`,
none fail `404 DISTANCE_TARGET_NOT_FOUND` (a moved or edited primitive never matches).
`resolved_by` names the route per target (`locator`, `locator_geometry_key`,
`unique_id`, `component_pad`). Every form must give
exactly one primitive (`404 DISTANCE_TARGET_NOT_FOUND`, `409 DISTANCE_TARGET_AMBIGUOUS`,
which also covers split pads that share a number). Track UniqueIds clear on native save,
so tracks are addressed by locator (public GUID). Only the F3-proven domain is measured:
track/track and track/round pad, where a round pad is a single-layer SMD pad with
`eRounded` shape, equal X/Y size, no hole and no offset (top layer proven, bottom by
symmetry). Arcs, vias, other pad shapes, pad/pad, keepout/polygon/dimension tracks
and regions fail `409 DISTANCE_SHAPE_UNSUPPORTED`; multilayer pads, inner-layer SMD
pads and non-copper layers fail `409 DISTANCE_LAYER_CONTEXT_UNPROVEN`; different
copper layers fail `409 DISTANCE_LAYERS_DISJOINT` before any native call. The cross-layer
value (999990000 on Altium) is never returned. Both argument orders must agree
(`422 DISTANCE_ASYMMETRIC`), and a value that is larger than the diagonal of the pair's
union bounding box fails `422 DISTANCE_NONPHYSICAL`. The result
(`org.etch.pcb-geometry-distance` 1.0.0) carries `first`/`second` as object records,
`layer`, `distance_internal`/`_nm`/`_mm` (2.54 nm units, clamped to 0, so
`touching_or_overlapping` cannot tell contact from penetration), plus
`center_distance_mm` (track midpoint / pad location) and `bbox_gap_lower_bound_mm`
(bounding-rectangle gap), each with its own `authorities` label. With `rule_check` the
dominant clearance rule (`Internal_FindDominantRuleForObjectPair`) is reported with
`enabled`, `in_scope` (`CheckBinaryScope`), `applicable`, `same_net`, `threshold_mm`
(the rule gap, never a measurement) and `violation`; `ActualCheck` runs only when the
rule is enabled and in scope, because the raw call reports disabled and scope-excluded
rules too. An `ActualCheck` that changes the board's violation objects fails
`500 DISTANCE_RULE_CHECK_MUTATED`. No dialog is expected (the global monitor fails any modal closed, as for `pcb.query`); it
restores a clean document's modified flag and fails `500 DISTANCE_MUTATED_FILE` if the
bytes changed; nothing is saved.

Methods and point targets: `method` is `auto` (default), `native` or `geometry`.
`native` is the `PrimPrimDistance` route above with all its limits. `geometry` measures the
smallest copper-edge gap from the copper geometry of each primitive (segments and polygons with
a radius, absolute nm, clamped to 0 when touching or overlapping); it covers every copper
primitive (tracks, arcs, vias, pads of any shape, fills, regions) and is planar, so
`same_layer` says whether the pair shares a copper layer. `auto` tries `native` and falls back to
`geometry` when the native route rejects the pair (`DISTANCE_SHAPE_UNSUPPORTED`,
`DISTANCE_LAYERS_DISJOINT`, `DISTANCE_LAYER_CONTEXT_UNPROVEN`, `DISTANCE_ASYMMETRIC`,
`DISTANCE_NONPHYSICAL`), naming the rejection in `native_rejected`. A target may also be a
point `{point_nm: [x, y]}` (point-to-primitive or point-to-point); points are measured by the
geometry method only (`400 DISTANCE_METHOD_INVALID` with `method: native` or `rule_check`).
A `{component, pad}` target walks only the components and the pad group, not every board
object. The result is compact by default (`method`, `distance_nm`/`_mm`,
`touching_or_overlapping`, brief `first`/`second`, `rule` when asked, `elapsed_ms`);
`full: true` adds the object records and the authority labels.

### Copper desired state (preview)

Copper is being moved from observe-only to editable desired state. This preview
adds the resource model, the normalizer, a scoped pull and the three-way plan.
Nothing here writes Altium yet; apply comes later.

- Resource: one per net at `pcb.copper.net["<net>"]` (net name as a JSON
  string), schema `org.etch.pcb-copper-net` 1. `members` are the net's
  tracks (`layer`, `width_nm`, `start_nm`, `end_nm`), arcs (`layer`,
  `width_nm`, `center_nm`, `radius_nm`, `start_angle_udeg`, `end_angle_udeg`)
  and vias (`at_nm`, `diameter_nm`, `hole_diameter_nm`, `start_layer`,
  `stop_layer`, optional `tent_top` / `tent_bottom`: solder-mask tenting per
  side, boolean, default false = untented; only `true` is written, so an IR
  without them is unchanged; a tent change is an `update` op on the net and
  `design.pcb.copper.apply` sets the via's native tenting; a non-boolean or a
  tent field on a track/arc fails with `COPPER_VIA_TENT_INVALID`; a requested tent that does not read back after save/reopen fails with `COPPER_VIA_TENT_NOT_PERSISTED`, rolled back). `summary` gives `length_nm` per layer, `track_count`,
  `arc_count`, `via_count` and `hash` (of the members). Footprint-owned
  primitives are left out and counted in `footprint_owned_excluded`.
- Folded pieces (PULLTINY1): the pull's `copper` object carries
  `folded_native_count` and, when nonzero, `folded_native` (capped at 200,
  `folded_native_truncated`): one row per native piece merged into a longer
  member (`native_index` in the net's route row, `kind`, `layer`, `net`,
  `length_nm`, `width_nm`, raw geometry, `reason` `folded_collinear_track` /
  `folded_contiguous_arc`, `into` member id, `offset_nm`, `covered`,
  `joint_lost`). `fold_warnings` lists rows not covered within `grid_nm`
  (`COPPER_FOLD_OFFSET`) or whose end lies outside the member's copper
  (`COPPER_FOLD_JOINT_LOST`). Members, hashes and plans are unchanged. The
  apply receipt carries `pull_folded` (`count`, `warnings`).
- Normalization: coordinates round to `grid_nm` (default 10), arc angles to
  0.001 degree; track endpoints are ordered; touching collinear tracks (and
  contiguous arcs on one circle) of the same layer and width merge when
  nothing else (another member or a via) meets the joint. Splitting a track or
  arc in the editor, reordering, reversing endpoints and new object ids give
  the same hash; a width, layer or end-point change does not.
- Scoped pull: `etch pull Board.PcbDoc --bundle DIR --scope pcb.copper
  [--select 'pcb.copper.net["GND"]' ...] [--members] [--grid-nm N] [--full]`,
  MCP `etch_pull` with `scope`, `select`, `members`, `grid_nm`, `full`. The
  reply carries `copper.resources` (summary only unless `members`) and
  `copper.missing` (selected nets without copper). The board-wide
  `dirty_addresses` list is replaced by `dirty_address_count` unless `full`
  (which also adds members). Bad addresses fail with
  `SELECT_ADDRESS_INVALID`; an older host plugin fails with
  `SCOPED_PULL_UNSUPPORTED`. Net names match case-insensitively, as in
  Altium (`pcb.copper.net["gnd"]` selects `GND`); replies carry the board's
  spelling. A name that matches two board nets differing only by case fails
  with `SELECT_AMBIGUOUS` (`net`, `matches`).
- Sparse PcbDoc pull and patch plan: `etch pull Board.PcbDoc --bundle DIR
  --select ADDR|NAME|GLOB [--select ...] [--only FILE]` (MCP `etch_pull`
  `select`, `only`) lists just the selected dimensions (C03), keepouts, text,
  fills and regions (C04), board-setup layers (B09) and rules, classes and
  xsignals (B14), matched by resource address or `spec.name` (globs allowed),
  and placed components (OWN-7), also matched by designator (`--select C14`;
  one designator on two components is `SELECT_DESIGNATOR_AMBIGUOUS`). A
  component patch changes placement only: `at` (`["23mm", "14.5mm"]`, unit
  strings, bare numbers `BARE_LENGTH`) or `at_nm`, `rotation` (degrees) or
  `rotation_udeg`, `side` (`top`/`bottom`); any other changed field is
  `PATCH_FIELD_NOT_WRITABLE`, a locked component `PATCH_COMPONENT_LOCKED`,
  a component under `delete` `SELECT_FAMILY_UNSUPPORTED`. The merge makes a
  moved component managed for that write (no hand edit of `ownership`); the
  plan shows one `update` op for it, and the plan reply lists the footprint
  copper that moves with it (rows or route segments tagged with its
  correlation key) under `component_follow_ops`, one `follows-component` row
  each with the old and new component position. Apply moves the part through
  the component writer (`design.pcb.apply`) and fails on any other change
  (`UNRELATED_BOARD_CHURN`). Copper on a moved part's pad nets is expected
  rework: segments Altium drags with the pads, and segments away from the
  moved pads that it re-segments with a small drift, when every changed
  segment matches one old segment of the same kind, layer and width within
  0.05 mm (track ends, arc centre, radius and ends, via centre) and the total
  length agrees within 0.05 mm. A larger drift, a length change or a change
  on any other net stays churn. The apply receipt and reply list each
  accepted pad-net change under `dependent_changes` (`address`, `net_name`,
  `change_kind` `dragged`/`pad_drag`/`re_id`, `max_deviation_nm`, `dragged`,
  `added`, `removed`); `pad_net_changes` is kept unchanged. When Altium
  re-cuts a run n:m (for example, it replaces one of two small fillet arcs
  with an arc next to the other, so the removed and added counts differ),
  the one-to-one match is followed by a union check for each layer and width
  group (tracks and arcs together, vias apart). The removed and added copper
  must lie within 0.05 mm of each other (Hausdorff distance, checked
  `union_geometry`), every free end must have a free end on the other side
  within 0.05 mm (`free_ends`), and the total length must agree within
  0.05 mm (`total_length`). A group that exists on one side only fails as
  `attributes`. Each refused row in the `UNRELATED_BOARD_CHURN` detail
  carries `failed_check` (`attributes`, `union_geometry`, `free_ends`,
  `total_length`, or `pad_net` when the change is not pad-net rework at all).
  In local mode `DIR` must be readable on the client (`PATCH_BASE_UNREADABLE`,
  checked before the host pull). In remote mode the client mirrors the host
  root over the artifact route into `<patch stem>.base/` beside the patch
  (without `--only`: `<state dir>/pcb-roots/`); the manifest is fetched under
  its host hash, objects under the hash their reference carries and only when
  missing locally, unreachable objects are removed. Reply key `mirror:
  {objects, downloaded}`: the first pull of a big board downloads every object,
  later pulls only the changed ones. `--only` writes an `org.etch.design-patch` file bound to that
  root (relative base path, manifest `content_hash`, native sha256). Set
  `ownership: managed` on the rows you edit; `etch release plan Board.PcbDoc
  FILE` / `etch_plan desired_bundle_path=FILE` (and apply) merge the patch onto
  its base into `<patch stem>.desired/` (deterministic, so apply binds the same
  root): resources it does not name keep their observed rows and plan as no-op,
  never as delete. A changed base is `PATCH_BASE_STALE`, a missing one
  `PATCH_BASE_NOT_FOUND`, a plan touching an unnamed address
  `PATCH_SCOPE_VIOLATION`, other resource types `SELECT_FAMILY_UNSUPPORTED`.
  A patch is additive: to delete, list addresses under a top-level
  `"delete": ["pcb/region/...", ...]`. Each must be a managed resource of the
  base root (`PATCH_DELETE_NOT_MANAGED` for an observed one,
  `PATCH_DELETE_UNKNOWN` for an address the base lacks, `PATCH_RESOURCE_INVALID`
  when it is also under `resources`); the merge leaves it out and the plan
  shows a `delete` op, applied and read back as usual. Setting
  `ownership: managed` on an observed text, fill, region, keepout or
  dimension without other edits is an adopt: the plan shows one `adopt` op
  (change `/ownership`, approval as usual) and apply stores ownership only (the
  etch UnionIndex, set in place on the existing primitive, no geometry write and
  no remove/recreate), so the re-pull reads `managed` at the same address. A
  keepout or dimension that already belongs to a union etch does not own (a
  user union) is refused with `ADOPT_UNION_FOREIGN` (nothing is written). Other
  families cannot store an adopt and plan a blocker `ADOPT_NOT_STORABLE`, whose
  message names the family and the reason. Components, polygons and the
  polygon manager are the exception: their ownership is declared, not stored
  (the pull reads them all as `observe`), so `managed` on one only lets the
  writer change it, and one with no other change plans nothing (converged, no
  blocker).
  A remote-mode patch also records `host_base` (the host `DIR`); plan/apply
  then compare the host manifest hash with the mirrored one (`PATCH_BASE_STALE`
  when it changed) and upload the merged root (objects first, manifest last,
  files the host already has skipped) to `DIR.<patch stem>.<12 hex of the root
  hash>.desired` on the host, which is what the host plans and applies; each
  merge result gets its own folder, plan and apply reuse the same one.
  `--select` on other pulls (local SchDoc, host MbaDoc/OutJob/...) is
  `SELECT_UNSUPPORTED`.
- Plan: `etch plan-copper --desired D.json --actual A.json
  [--prior-state L.json] [--resolve 'ADDRESS=adopt|revert' ...] [--full]
  [--output P.json]`, MCP `etch_plan_copper` (`desired`, `actual`,
  `prior_state`, `resolve` list, `full`, `output`) and `altium-ir
  plan-copper` (same flags) are one route with the same reply; no Altium
  (Python: `etch_for_altium.copper_ir.plan_files` / `plan`). The CLI exits 1
  while the plan is not applicable; a bad `resolve` item fails with
  `RESOLUTION_INVALID`, a missing file on MCP with `PATH_NOT_FOUND`. Inputs are
  lists of copper resources (or `{"resources": [...]}`) with `members`; every
  input is normalized again on load (same rules as the pull), so a
  hand-written desired with split pieces equals the pulled copper. Unknown
  member kinds or a summary-only resource fail with `COPPER_RESOURCE_INVALID`.
  Per address:
  equal desired and actual is a no-op (or `state_refresh` when last applied
  differs); actual equal to last applied gives `add`, `update` or `remove`
  with `add_members` / `remove_members`; anything else is `drift` with
  `reason` (`out-of-band`, `conflict`, `unmanaged-actual`), `choices`
  `adopt` (desired takes the actual copper) or `revert` (Altium returns to
  desired), the out-of-band delta and the revert delta. Drift is never
  silent: the plan has `applicable: false` until every drift op has a
  resolution (exit code 1). Nets absent from desired and last applied are
  unmanaged and only counted. Output is compact by default (member counts);
  `--full` prints the member lists. `writes` is always `none` in this preview.
- Apply, DRC modes, accepted violations, restore and hand edits: [COPPER-WORKFLOW.md](COPPER-WORKFLOW.md).

### Fanout (`pcb.routing.fanout.plan`, `pcb.routing.fanout.apply`)

`pcb.routing.fanout.plan` is read-only. Give `path`, `components` (1..16 designators, never the whole board), optionally
`nets` (1..32) and the options (`style`, `direction`, `bga_direction`, `via_placement`, `pads_without_nets`,
`outer_two_rows`, `escape_routes`, `diff_pairs_first`, `no_blind_vias`). Per component and net it returns `pads`,
`with_copper` (a same-net track, arc or via touches the pad) and `poured` (a same-net polygon, region or fill on the pad
layer covers the pad; bounding-box test), plus `pads_without_copper`, `pads_poured`, the Fanout Control rules in force
and the dialog profile. The status is `noop` when every selected pad has copper or a pour, else `ready`.

`pcb.routing.fanout.apply` refuses before any change with `FANOUT_APPLY_NO_COPPER` (422). In live Altium 26.10 runs, the
fanout command on a native component selection ran, the declared Fanout Options dialog was matched and confirmed, and
Altium created no copper, also for a pad without copper. The full path stays in the code (scoped rule override restored
before save, the dialog, the net filter, readback, DRC delta) and is switched on again once a live apply creates copper.
Until then, place fanout tracks and vias with `pcb.routing.topology.apply`.

### Routing helpers: un-route, via fence/shield, unused pad shapes

Three plan/apply pairs on the public object API. Each apply is hash-bound
(`expected_sha256`, and `expected_selection_sha256` where the plan returns one), backs up
the file, saves, closes, reopens and reads back, restores the file on a readback mismatch,
and an applied plan re-plans as a no-op. `drc: true` adds a DRC delta, `full: true` lists
every item instead of counts. The CLI form is `etch call <action> --params ...`.

`pcb.unroute.plan` / `pcb.unroute.apply` `{path, scope, ...}`: `scope` is an object
`{kind: all | net | connection | component | room}` with `nets: [names]` (net),
`from`/`to: {component, pad}` (connection: the copper islands that touch both pads; a
warning names other pads the same copper reaches), `component: designator` (copper
touching that part's pads; designators are the board designators, `physical_designator`
in `pcb.query`, which differ from the source designator on multi-channel or re-annotated boards) or `room: rule name` (copper whose bounds lie inside the room),
plus `include_unions` (false). Only free track, arc and via copper with a net is
selected; component-owned primitives, copper without a net and native smart-union members
(unless `include_unions`) are counted under `skipped`. Errors: `UNROUTE_SCOPE_REQUIRED`,
`UNROUTE_SCOPE_KIND_INVALID`, `UNROUTE_NETS_REQUIRED`, `UNROUTE_NET_NOT_FOUND`,
`UNROUTE_PAD_NOT_FOUND`, `UNROUTE_PAD_AMBIGUOUS`, `UNROUTE_CONNECTION_NETS_DIFFER`,
`UNROUTE_ROOM_NOT_FOUND`, `UNROUTE_SELECTION_CHANGED`, `UNROUTE_READBACK_MISMATCH`.

`pcb.via_fence.plan` / `pcb.via_fence.apply` `{path, managed_prefix, generators, ...}` is
the one action for via fences and via shields. A generator is
`{id, kind: fence | shield, net, via: {diameter_nm, hole_nm}, pitch_nm, offset_nm,
start_layer (Top Layer), stop_layer (Bottom Layer)}` plus, for a fence,
`along: {net, layer}` and `sides` (`both` | `left` | `right`), or, for a shield,
`region_nm: [[x, y], ...]` (at least 3 points). Sites are deterministic: a fence places
vias at `offset_nm` beside each segment of the along-net copper, `pitch_nm` apart; a shield
spaces them evenly on the region outline grown by `offset_nm`; sites closer than 0.75
pitch to an earlier site merge. Each site is checked before apply: outside the board,
too close to the board outline, a clearance conflict with other copper (Altium's
clearance check on a detached probe via), a hole-to-hole or solder-mask-sliver conflict
with a via or pad of any net (Altium's rules, `hole_to_hole` / `mask_sliver`; against a via
also by geometry: round mask openings of diameter/2 plus the solder mask expansion rule, a gap
above 0 and below the minimum sliver is `mask_sliver`, since Altium's pair check misses a
detached probe against a board via; in `etch pcb stitch apply` this covers the grid vias
written just before the fence, and those sites show as skipped in the fence's apply rows), a conflict
with a site of an earlier generator of the same plan (same-net sites closer than 0.75 of
the smaller pitch merge into the earlier one: `merged <id>`), or no same-net copper at the
site (a via needs same-net pour copper, a region/fill, an internal plane of the net, or
same-net copper on at least two of its layers; a multi-layer pad counts as all layers:
`no_net_contact` / `dead_end <kinds>`, which would be Net Antennae violations; pour the
polygons first) skips it with the reason. A site that fails hole-to-hole or the mask sliver only against an
earlier site of the SAME generator (a segment joint) is moved along its path (the segment's
offset line, or the shield outline) by the smallest shift up to a quarter pitch (steps of
1/40 pitch, away from that site first) that passes every check above; only if none passes is
it skipped. The row reports `moved` (count per reason), `moved_count` and `moved_sample`
(`<reason> [x, y] -> [x, y] (<shift> nm)`).
Every site (new or shifted) also needs a copper edge-to-edge gap, to every accepted site and every
board via of ANY net (same net included), of at least the pair's dominant DRC-enabled clearance rule
gap, else the board's smallest clearance rule gap; touching copper always fails (`copper_gap <via>` /
`copper_gap site <id>`; a same-generator `copper_gap site` is a joint conflict and tries the shifts).
Poured polygon copper counts as contact (its net is the polygon's). With `drc: true` the DRC
baseline runs before planning and the after-DRC before the readback re-plan, so the detached
probe vias of the site checks never reach either DRC.
`pcb.via_fence.apply` takes the route-apply guard: `repour` `none` (default) | `touched` (the
poured, unshelved pours an added or removed via overlaps, on every layer) | `all`;
with `drc: true`, more new DRC rows than `drc_allowed_new` (default 0) restore the file
byte-exactly and refuse with `VIA_FENCE_DRC_REGRESSION` (inside `PCB_VIA_FENCE_ROLLED_BACK`).
The result carries `repour` and `drc` receipts (it no longer has `drc_delta`). `etch pcb stitch apply` sends `touched` and `drc: true`.
Vias owned under `managed_prefix` are no obstacle for the plan that regenerates them. The vias carry the
generator id and the SHA-256 of its parameters under `managed_prefix`, so a re-plan
regenerates the same set and an applied plan re-plans empty. `strict: true` fails the
apply with `FENCE_SITES_SKIPPED` when any site was skipped. `full: true` on the plan adds
the site list (`sites_nm`). Errors: `FENCE_GENERATORS_REQUIRED`, `FENCE_DUPLICATE_ID`,
`FENCE_KIND_INVALID`, `FENCE_NET_NOT_FOUND`, `FENCE_VIA_REQUIRED`, `FENCE_ALONG_REQUIRED`,
`FENCE_REGION_REQUIRED`, `FENCE_PARAMETER_INVALID` (non-positive sizes, hole not smaller
than diameter, pitch below diameter), `FENCE_READBACK_MISMATCH`.

`pcb.pads.unused.plan` / `pcb.pads.unused.apply` `{path, mode, objects, nets,
include_outer, ...}` removes or restores the unused inner-layer pad shapes of vias and
through-hole pads through the pad stack on the object API. `mode` is `remove` (default) or
`restore` (re-adds the shapes), `objects` is `vias` (default), `pads` or `both`, `nets`
limits the set, `include_outer` (false) also treats top and bottom. A layer counts as
used when copper of the same net touches the shape there; a neighbouring via or
through-hole pad alone is no connection. Errors: `UNUSED_PADS_MODE_INVALID`,
`UNUSED_PADS_OBJECTS_INVALID`, `UNUSED_PADS_SELECTION_CHANGED`,
`UNUSED_PADS_READBACK_MISMATCH`.

### PCB collision authority (`pcb.drc` collision pass, `pcb.collision.check`)

Altium's Component Clearance rule (kind 24) is the PCB collision verdict. A board whose
batch DRC rule set omits kind 24, or whose violation limit (often 500) is used up by
other rules, used to pass `pcb.drc` silently. `pcb.drc` therefore runs a dedicated
kind-24 pass by default (`collision_check`, default `true`). The pass changes the
board's DRC options in memory only: rule set `[24]`, limit `collision_max_violations`
(default 10000), report and violation objects on, external netlist and PCB health off.
It does not save. After the setters it reads the options back and fails
`DRC_COLLISION_CONFIGURATION_NOT_ADOPTED` unless exactly kind 24 and the limit are
active. Then it runs native batch DRC into a fresh text report `<report>-collision.txt`.
It reads the typed violations as object records and requires the report's violation
total to equal their count (`DRC_COLLISION_REPORT_MISMATCH`). Report warnings are
returned separately. Finally it restores every option and re-reads them
(`500 DRC_OPTIONS_RESTORE_FAILED` on any difference) and clears its own markers. The
main pass then runs unchanged on the board's own options. Its markers are the ones
left for `design.show`. The result adds `options_census` (batch/online rule kinds,
limit, report/objects/health/netlist/plane-warning flags), `main_pass`
(`checked_kinds`, `component_clearance_in_batch`, `truncated` = at the native limit,
`native_pass_result`, `max_violations` = the limit the pass ran with,
`board_max_violations` = the board's own limit) and `collision` (`kind_checked`, `rules` with gap/horizontal/vertical
gap, mode, boundary and missing-body flags, `warnings`, `violations` with
`first`/`second` object records, rule and descriptor, `truncated`, `report_*`).
`drc_passed` is false if either pass fails. Top-level `violations`/`violation_count`
stay main-pass only.

Native batch DRC checks only the kinds in the board's batch rule set (`options_census.batch_rule_kinds`); a
rule of another kind (for example `differential-pairs-routing` or `vias-under-smd`) is never tested.
`enable_kinds: [kind, ...]` (kind names as in `pcb.rules.apply`, case-insensitive) adds those kinds for the
main pass only: typed `IPCB_DesignRuleCheckerOptions.SetState_RuleSetToCheck`, read back
(`DRC_ENABLE_KINDS_NOT_ADOPTED`), then the board's own set is restored and read back
(`DRC_ENABLE_KINDS_NOT_RESTORED`). Nothing is saved and the PcbDoc hash guard still applies. Unknown kinds give
`RULE_KIND_UNSUPPORTED` with `valid_values`; `component-clearance` gives `DRC_ENABLE_KIND_COLLISION_PASS` (the
collision pass checks it). `main_pass` then reports `checked_kinds` (the set the pass ran with),
`board_batch_rule_kinds`, `enabled_kinds` (kinds added), `enabled_kind_names` and `batch_rule_kinds_after`.
To keep a kind in the board's batch set, use `pcb.rules.apply` `batch_check` (saved, read back after reopen).

The DRC delta of a route or copper write (B15) runs its passes with the violation limit raised to
100000 for that pass only, then restores the board's limit and reads it back
(`DRC_MAX_VIOLATIONS_NOT_ADOPTED` / `DRC_MAX_VIOLATIONS_NOT_RESTORED`). If a pass still hits the limit, the
delta compares every non-unrouted row plus the unrouted rows on the plan's nets, the receipt reports
`max_violations`, `capped: true` and `excluded_count`, and the write is always refused and rolled back.

When the main pass already checks the authored kind-24 rules (`collision_rule_policy`
`as-authored`, kind 24 in the board's batch rule set, violation objects on, at least
one enabled kind-24 rule), no separate pass runs: `collision` is built from the main
pass's kind-24 violations (same object records, count and `passed`), with
`source: "main-pass"`, `report_path`/`report_sha256` of the main report,
`report_violation_count` from its Component Clearance rows and
`report_warning_count: null`; no `<report>-collision.txt` is written (an old one is
removed). This needs a main pass that is not truncated, kind-24 violations under
`collision_max_violations` and a main-report kind-24 count equal to the typed count;
otherwise the separate pass runs as before (`source: "dedicated-pass"`) and the main
pass runs again after it.

`violations` and `collision.violations` come in a stable order: by rule name and id,
then the unique ids of the two objects, then the short descriptor and description.
The violation's own `name` (which starts with a row number Altium assigns per run) and
its `unique_id` are not part of the order, so the same violations come in the same
order in every run and in both collision sources.

By default (`collision_rule_policy: "as-authored"`) rules are never changed. With no
enabled kind-24 rule, the pass reports `kind_checked: false` with
`MISSING_NATIVE_COMPONENT_CLEARANCE_RULE` or `NATIVE_COMPONENT_CLEARANCE_RULES_DISABLED`;
`pcb.drc` never creates rules. `"enforce-body"` also enables every kind-24 rule in memory,
in body mode with `CheckComponentBoundary` and `DoNotCheckWithout3DBody` off. Afterwards
it restores each rule by UID and re-reads it (proven on a genuinely disabled fixture).
An enabled rule with boundary mode, a mode other than component body, or the
missing-body skip is reported in `warnings`.

`pcb.collision.check` (read-only, schema `org.etch.pcb-collision-check` 1.0.0) returns
native per-pair verdicts for component pairs. It takes `path`, optional `pairs` as
`[[designator, designator], …]`, `scope: "aabb"`, `max_pairs` (default 20000) and
`artifact_path`. Without `pairs`, it plans candidates conservatively. It takes the
bounding rectangles of each component and its bodies, expands them by the largest
enabled horizontal kind-24 threshold, and keeps every pair whose rectangles come that
close. More candidates than `max_pairs` fail `COLLISION_SCOPE_TOO_LARGE`; no partial
verdict is returned. Each pair goes through the same dominant-rule gate as
`pcb.geometry.distance` (`GeometryDistanceActions.GatedActualCheck`):
`Internal_FindDominantRuleForObjectPair(eRule_ComponentClearance)` and
`CheckBinaryScope`, with native `ActualCheck` only when the rule is enabled and in scope.
Rows carry `first`/`second` object records, the dominant rule (gaps, mode, flags),
`binary_scope`, `verdict` and, on a violation, the native 3D contact points
(`points_internal`, `points_nm`; `penetration_mm` is always null). The overall `verdict`
is `collision`, `clear`, or `incomplete` (a candidate pair has no dominant rule).
Declared pairs fail instead: `COLLISION_COMPONENT_NOT_FOUND|AMBIGUOUS`,
`COLLISION_DOMINANT_RULE_MISSING`. The action does not start an action dialog policy,
hashes the source first, restores a clean modified flag and fails
`500 COLLISION_MUTATED_FILE` if the bytes changed.

`pcb.mechanical.validate` takes collision authority from the `pcb.drc` collision block
only. It adds `NATIVE_COLLISION_KIND_NOT_CHECKED` when no pass ran,
`NATIVE_COMPONENT_COLLISION` per violation and `NATIVE_COLLISION_TRUNCATED` at the limit.
`collision_authority` is null unless the pass ran. In `pcb.rules.apply` (and the design
state rule path), Component Clearance `collision_mode` accepts only `"component-body"`;
integers and other names fail `400 RULE_COLLISION_MODE_UNSUPPORTED` before the document
opens, because Altium ignores modes 0–2. The rule also gains `horizontal_gap_nm`,
`check_component_boundary` and `do_not_check_without_3d_body`; omitted flags are written
as `false`. Readback reports the mode by name.

### Design-rule import (`pcb.rules.import`)

`pcb.rules.import` imports an Altium-authored `.RUL` file exactly as a user would in
the Rules and Constraints Editor: public `IUIManager.RunDesignRulesDialog` (force
dialog), All Rules selected in the rules tree, its context menu *Import Rules...*
(`MenuItemMouse`), Import File (exact path, *PCB Rule Files* filter, *Open*), Select
Design Rules (every row of the file shown and checked, target *Default Rule Set*,
*Import*), the Rule Set Already Exists choice, then the editor's *OK*. Each dialog is
declared with its audited structure; the editor title carries the document unit
(`[mil]` or `[mm]`). Anything else fails closed. The detached RUL engine is not used:
its import modes do not reproduce the three UI choices.

Parameters: `path` + `expected_sha256` (PcbDoc), `rules_file` +
`expected_rules_file_sha256`, `mode` = `replace-all` (default, *Replace all*),
`add` (*Add to existing rules*) or `add-replace` (*Add and replace matching
rules*), optional `expected_rule_names` (exact post-import primary rule names) and
`artifact_path` (full before/after census). The expected selector rows come from a
read-only projection of the input file (OPTIONAL-RE; unknown record kinds or another
file dialect are refused before any dialog opens).

After *OK* the document is saved natively, closed and reopened, and a full census is
read: every primary rule with every exported parameter, every clearance matrix root
with its object/layer values and every different-/same-net cell, and the custom rule
sets. Oracle: `replace-all` leaves exactly the file's rules (plus the
SilkToBoardRegionClearance rule Altium recreates); `add` keeps every existing rule
and clearance matrix unchanged apart from Altium's priority renumbering;
`add-replace` keeps every existing rule whose name is not in the file and replaces
same-name rules, also across rule kinds. A clearance root named like a file rule is
replaced with its whole matrix (only `add` keeps it). Any failure closes without
saving, restores the backup bytes and requires the cold census to equal the
pre-import census (`PCB_RULES_IMPORT_ROLLED_BACK`, else `ROLLBACK_FAILED`). Custom
rule sets in the file are flattened into the Default Rule Set, as in the UI. Whole
board export still needs the native writer; the UI export selects only one category.

### Design-rule export (`pcb.rules.export`)

`pcb.rules.export` (`path`, `rules_file`, optional `expected_sha256`, `overwrite`) writes the board's rules to a
`.RUL` file through Altium's own Rules Editor, the same declared-dialog route as `pcb.rules.import`: the board is
shown in 2D, the PCB Rules and Constraints Editor opens, *All Rules* is focused in the rules tree (the export
pre-checks the rules under the focused node) and the tree's context menu *Export Rules...* opens *Select Design
Rules*. That selector must show every rule, all checked (nothing is clicked in it), and *Export* opens the Windows
save dialog *Export Rules to File* (file type *PCB Rule Files (\*.rul)*), which gets an exact temporary file name next
to `rules_file`; then *Cancel* closes the editor, so nothing in the board changes. Each of the four windows is
declared with its audited structure and one control; anything else (and any sign-in window) fails closed. The
file is read back with the same projection `pcb.rules.import` uses and kept only when its rule names equal the
board's native rule names, except Altium's own *SilkToBoardRegionClearance* rule: the editor never lists it and
does not write it (`not_exported`). The PcbDoc must be byte-unchanged and not left modified. Result:
`rules_file_sha256`, `rule_count`, `rule_names`, `exported_rule_names`, `not_exported`, `projection`, `dialogs`.
Altium's typed rule-file writer (`IPCB_BoardEx.SaveRulesToFile`) is not used: on 26.12 its selector lists no rule.

### Rule system: classic rules and the Constraint Manager (`pcb.constraints.inspect`, `project.constraint_manager.migrate`)

A PcbDoc keeps its design rules either as classic rules or in the Constraint Manager; a project carries its own
switch. etch reads both through Altium's typed interfaces (`IPCB_BoardEx.GetState_UseConstraintManager`,
`IProjectProperties.DM_ConstraintManagerFlow`) and never changes either on its own.

- `pcb.inspect` and `pcb.board_setup.inspect` report `rule_system` (`classic` or `constraint_manager`) for the board.
  In `pcb.inspect` it sits outside `native_state_hash`, so existing hashes are unchanged.
  `project.scaffold.apply` reports the new project's `rule_system`; a scaffold keeps what Altium gives it.
- `pcb.constraints.inspect` (`path` of a PcbDoc, optional `project_path`, `include_data`) is read-only: the
  board's `rule_system`, its classic rule count, the board's constraint data (`length`, `sha256`; the text itself
  with `include_data`, capped at 1,000,000 characters), and with `project_path` the project's `rule_system`, its
  documents and, where Altium exposes one, the project's constraint sets, constraints (name, kind, scopes,
  attribute string), net, differential-pair, xNet and xSignal classes, and creepage, z-axis clearance and other
  constraints (`IDocument.DM_GetSchConstraintsManager`). `board_migration_pending` is true when the project uses
  the Constraint Manager but the board still keeps classic rules. The PcbDoc must stay byte-unchanged, and the
  action never saves or clears a modified flag.
- The classic rule writers refuse a Constraint Manager board with `409 PCB_RULE_SYSTEM_CONSTRAINT_MANAGER`
  (details: `action`, `path`, `rule_system`, `read_with`) before anything is changed: `pcb.rules.apply`,
  `pcb.routing.constraints.apply`, `pcb.rules.import`, `pcb.rules.export` (its route is the classic Rules Editor)
  and `design.pcb.apply` when the plan writes rules (there the refusal comes back inside
  `DESIGN_PCB_APPLY_ROLLED_BACK`, with the PcbDoc restored byte-exact). A board that still keeps classic rules is
  written as before, even when its project already uses the Constraint Manager; the writers do not change the rule
  system. There is no constraint writer yet: the public constraint interfaces have add/update calls, but no write
  was proven live, so constraints are edited in Altium's Constraint Manager.
- `project.constraint_manager.migrate` (`project_path`, `expected_sha256` of the project file,
  `confirm_migration: true`) runs Altium's own one-way project migration
  (`IDXPProject.DM_MigrateToConstraintManagerFlow`). Without `confirm_migration: true` it fails with
  `400 MIGRATION_CONFIRM_REQUIRED`; a changed project file fails with `409 NATIVE_STATE_STALE`; a PcbDoc with
  unsaved changes fails with `409 UNSAVED_DOCUMENT_CHANGES`. The project folder is backed up under
  `.etch-backups/constraint-migration-<time>` first and restored if the migration or the save fails
  (`422 CONSTRAINT_MIGRATION_ROLLED_BACK`). Result: `status` (`migrated`, `not_migrated`,
  `already_constraint_manager`), `before` and `after` (project and per-board rule system), `boards_pending`,
  `files_changed`, `files_removed`, `backup`. On 26.12 the call switches the project only: each PcbDoc keeps its
  classic rules (`boards_pending`) until it is migrated with `scope: "board"` (below). Altium has no way back
  to classic rules. In restricted mode `confirm_migration` makes the call a user step. `scope` is `project`
  (the default) or `board`; anything else, or a `path` without `scope: "board"`, fails with `400 SCOPE_INVALID`.
- `project.constraint_manager.migrate` with `scope: "board"` (`path` of the PcbDoc, `project_path`,
  `expected_sha256` of the PcbDoc, `confirm_migration: true`) moves one board of a Constraint Manager project to
  the Constraint Manager. Altium has no typed call for this step (the public `IPCB_BoardEx.SetState_UseConstraintManager`
  only flips the flag and imports nothing, so etch never uses it). etch runs Altium's own registered Constraint
  Manager commands through `IProcessLauncher.SendMessage`, the same ones its menus run:
  `ConstraintsManager:OpenPcbConstraintsManager` on the shown board opens its Constraint Manager document
  (`<board>.CmPcbDoc`), and `ConstraintsManager:Save` writes it into the board. On 26.12 neither command shows a
  dialog. Both run inside an action dialog session that declares no usable dialog, so any dialog that appears
  (and every sign-in, account or licence window) is closed without pressing anything and fails the action.
  Guards, all before anything changes: `400 MIGRATION_CONFIRM_REQUIRED`; `403 CANDIDATE_TARGET_REQUIRED` unless
  the PcbDoc is a candidate target (below `<work root>\canaries\` or the daily work root, never a release root;
  the same anchored rule as `design.pcb.apply`); `409 NATIVE_STATE_STALE`; `409 BOARD_NOT_IN_PROJECT`;
  `409 UNSAVED_DOCUMENT_CHANGES` (board or project); `409 PROJECT_NOT_CONSTRAINT_MANAGER` (migrate the project
  first). A board that already uses the Constraint Manager returns `already_constraint_manager` and changes
  nothing. Otherwise the project folder is backed up under `.etch-backups/constraint-board-migration-<time>`,
  the two commands run, the board is saved (and the project, if Altium marked it changed), the Constraint
  Manager document is closed with its own File » Close command (`WorkspaceManager:CloseObject`,
  `ObjectKind=Document`), then the board (with any Constraint Manager view left), and
  the board is read back from a fresh open: it must use the Constraint Manager, carry constraint data, keep exactly
  the classic rules it had (the `pcb.rules.apply`-shaped rule list, hashed, including the kinds etch cannot
  write) and every rule the constraint data records (`RuleData` names of its `ConstraintDocument`) must exist on
  the board. Reopening the board marks the project changed again, so the project file is saved once more and
  must then be unchanged in Altium. One dialog session covers every step from the first command to that last
  save. Any failure or mismatch restores the folder byte-exact and fails with
  `422 CONSTRAINT_BOARD_MIGRATION_ROLLED_BACK` (inner `code`, `details`, `phase`, `project_modified`, `dialogs`,
  `dialog_absorbed`).
  Known Altium 26.12 behaviour: after the board's Constraint Manager document closes, Altium can show its own
  error dialog (class `TShowException`, title `Error`, "The given key 'Advanced' was not present in the
  dictionary.") at a varying moment, in two forms: with a Close button, or as a crash report whose only button is
  "Send and Close". Each form is an operator-approved entry of the dialog-policy registry
  (`altium-constraint-manager-advanced-key-error-close`, `altium-constraint-manager-advanced-key-error-send-variant-close`)
  and these two are the action's only declared dialogs: each is admitted only from the moment etch starts closing
  the Constraint Manager document (and in the rollback after it), only when its full content fingerprint (class,
  title, the complete message text and every control) equals the registry's recorded one. The first form is closed
  with its Close button; the crash-report form is closed with `WM_CLOSE` to the window, and its "Send and Close"
  button is never pressed (no report is sent). The recorded fingerprints are read from the installed registry next
  to the host plugin (the file the dialog monitor loads), never from the worker's shadow copy or a lane folder; a
  missing registry fails closed with `CONSTRAINT_DIALOG_POLICY_MISSING`. Each such dialog is reported in
  `dialog_absorbed` (`policy_id`, `fingerprint_sha256`, `phase`); it does not trip the dialog hard stop. The
  fresh-open readback and the project save after the reopen still decide success. Any other dialog, or this one
  at another moment or with any other text, class or title, is closed unpressed and the folder is restored. Result: `status: migrated`, `before` and `after` (`rule_system`, `rule_count`, `rules_sha256`,
  `constraint_data_length`, `constraint_data_sha256`), `rules_equal_classic_rules`, `advanced_constraint_rules`,
  `constraint_data_read`, `project_modified`, `dialogs`, `dialog_absorbed`, `files_changed`, `files_removed`, `backup`, `sha256`. Observed on 26.12 with a default rule set:
  while the Constraint Manager document is open Altium hides the `SilkToBoardRegionClearance` rule from the
  board; after the save and a fresh open the board has all its classic rules again, and the constraint data
  records the four fanout rules as advanced constraints.

- `pcb.constraints.schematic.plan` (`path` of a PcbDoc, `project_path`, `constraints`: the full desired set of
  etch-managed rows `[{net, kind}]`, kind `width` only): read-only. Opens the schematic Constraint Manager view as the
  schematic probe does and diffs the flattened manager's rows whose comment is `etch-schematic-constraint` against the
  request: `add`, `change` (a managed row whose attributes differ from the board's default Width export: removed and
  added again), `remove` (managed rows not requested, duplicates), `keep`. Rows etch does not manage are never touched.
  Returns `state_hash` (project file + `Constraints.xml` hashes) and `missing_nets`. Live proof pending.
- `pcb.constraints.schematic.apply` (same params plus `if_hash` = the plan's `state_hash`, optional `baseline`):
  `400 IF_HASH_REQUIRED` / `409 SCHEMATIC_PLAN_STALE` before anything opens. Backs up the project folder, writes all
  steps in one manager transaction in the host exporter order, re-plans on the same manager (must be empty, else
  `SCHEMATIC_APPLY_READBACK_MISMATCH`), checks the row counter and saves the project. When `Constraints.xml` did not
  exist the reply carries a `baseline`; an apply of `[]` with that baseline removes the managed rows, `Constraints.xml`
  and restores the pre-add project file (the CSTRSCH28/29 route), reopening the operator's project documents, listed
  in `reopened`. Any failure restores the folder byte-exact (`422 SCHEMATIC_APPLY_ROLLED_BACK`). Live proof pending.
- `pcb.constraints.clearance.plan` (`path` of a PcbDoc, `project_path`, `rule_name`, `minimum_mm`): read-only. Reads the
  named clearance constraint of a Constraint Manager board and reports `planned` or `unchanged`, the current minimum,
  the board hash for the apply and the refusals the apply would raise.
- `pcb.constraints.clearance.apply` (same params plus `expected_sha256` of the PcbDoc): sets the single minimum of one
  named clearance constraint. It sets the gap on the board's `IPCB_ClearanceConstraint` (Altium keeps the rule objects on
  Constraint Manager boards too), saves, closes and checks the gap on a fresh open; then it opens the board's Constraint
  Manager (`ConstraintsManager:OpenPcbConstraintsManager`) and saves it (`ConstraintsManager:Save`) so the constraint data
  follows the rule, saves, closes and reopens again. The gap must hold, the board must still use the Constraint Manager
  and its constraint data must have changed, else `CONSTRAINT_MANAGER_SYNC_REVERTED` and the folder is restored. The
  result's `model` reports the gap after each step (`first_reopen_nm`, `cm_live_nm`, `cm_reopen_nm`) and `still_cm`.
  Refusals before any change: `PROJECT_NOT_CONSTRAINT_MANAGER` / `BOARD_NOT_CONSTRAINT_MANAGER` (etch never converts;
  see `project.constraint_manager.migrate`), `CANDIDATE_TARGET_REQUIRED`, `NATIVE_STATE_STALE`, `UNSAVED_DOCUMENT_CHANGES`;
  an equal minimum returns `unchanged` without touching the file. A per-object-type clearance matrix is refused
  (`CONSTRAINT_CLEARANCE_MATRIX_UNSUPPORTED`). Any later failure restores the project folder from the backup
  (`CONSTRAINT_WRITE_ROLLED_BACK`). Altium's "given key 'Advanced'" error box is admitted only after the Constraint
  Manager document closes, under the same registry policies and fingerprint as the board migration (`dialogs` in the result).
- `pcb.constraints.rule.plan` / `pcb.constraints.rule.apply` (`path` of a PcbDoc, `project_path`, `rule_name`, optional
  `kind`, `values`; the apply also needs `expected_sha256`): the same plan/apply flow, backup, readback, restore and
  refusals as the clearance pair, for one named rule of these kinds, with millimetre values keyed by field (fields not
  named stay as they are):
  - `clearance`: `gap_mm`.
  - `width`: `min_mm`, `preferred_mm`, `max_mm` (written on every signal layer).
  - `routing-via-style`: `min_diameter_mm`, `preferred_diameter_mm`, `max_diameter_mm`, `min_hole_mm`,
    `preferred_hole_mm`, `max_hole_mm`.
  - `differential-pairs-routing`: `min_width_mm`, `preferred_width_mm`, `max_width_mm`, `min_gap_mm`, `preferred_gap_mm`,
    `max_gap_mm` (written on every signal layer) and `max_uncoupled_mm`.
  - `hole-size`: `min_mm`, `max_mm` (a rule in percent mode is refused with `CONSTRAINT_RULE_MODE_UNSUPPORTED`).
  - `plane-connect`: `expansion_mm`, `relief_width_mm`, `air_gap_mm` (the connect style itself is not written).
  - `plane-clearance`: `clearance_mm`.
  - `polygon-connect`: `relief_width_mm`, `air_gap_mm` (the connect style itself is not written).
  - `solder-mask-expansion`, `paste-mask-expansion`: `expansion_mm` (from -100 to 100; zero and negative values allowed).
  - `max-min-length`: `min_mm`, `max_mm`. `matched-lengths`: `tolerance_mm`.
  - `hole-to-hole-clearance`, `silk-to-solder-mask-clearance`, `silk-to-silk-clearance`: `gap_mm`.
  - `minimum-annular-ring`: `minimum_mm`. `minimum-solder-mask-sliver`: `sliver_mm`.
  The plan reports the rule's kind, its current values in nm (per signal layer where they differ) and the writable
  fields. min <= preferred <= max (min <= max where a kind has no preferred value) is checked after merging with the
  current values (`CONSTRAINT_VALUES_ORDER`). Values must be above 0 except for the mask expansions
  (`CONSTRAINT_VALUE_INVALID`). Other
  refusals: `CONSTRAINT_VALUES_REQUIRED`, `CONSTRAINT_VALUE_UNKNOWN`, `CONSTRAINT_KIND_INVALID`,
  `CONSTRAINT_RULE_KIND_MISMATCH` (the given `kind` differs from the rule's), `CONSTRAINT_RULE_KIND_UNSUPPORTED`,
  `CONSTRAINT_RULE_NOT_FOUND`. Altium stores lengths on its internal coordinate grid, so a read-back value can differ
  from the requested one by one grid unit (for example 0.3 mm reads back as 299999 nm); plan and apply treat a value
  within one grid unit as equal, so a re-plan after the apply says `unchanged`. The "given key 'Advanced'" error
  box is admitted under the same registry policies as for `pcb.constraints.clearance.apply`. The clearance pair stays
  available with its own params.
  Optional `op`: `edit` (default) changes an existing rule; `create` adds a missing rule of the given `kind`
  (`CONSTRAINT_KIND_REQUIRED` without one) through Altium's public rule factory, named `rule_name`, scope All on both
  sides, DRC enabled, fields not named keep the factory defaults (the plan lists them as `factory_defaults`). The rule
  joins the board inside the same PreProcess/PostProcess, backup, save, Constraint Manager sync and fresh-open
  readback as an edit; output says `operation` and `created`. A rule of that name that already holds the values
  answers `unchanged` (so a repeated create is safe); with other values it is refused with `CONSTRAINT_RULE_EXISTS`
  (use `op` `edit`), never replaced. `op` `delete` is refused with `CONSTRAINT_DELETE_CM_UNSUPPORTED` (422) on
  Constraint Manager boards, before anything is written: live (2026-12-09) `RemovePCBObject` + save left the rule in the
  board's constraint data and it came back on the next open, and no public API removes a rule from that data (the
  `Remove*` members of the schematic constraint manager act on schematic constraints). `values` with `op` `delete` are
  still refused with `CONSTRAINT_DELETE_VALUES_FORBIDDEN`. Remove such a rule in the Constraint Manager UI; on classic
  boards `pcb.rules.apply` creates and removes rules. Other `op` values: `CONSTRAINT_OP_INVALID`.

### OutJob outputs (`outjob.outputs.plan`, `outjob.outputs.apply`)

Both take `project_path`, `path` (the `.OutJob`) and `outputs`: a list of `{kind, name?, container?}` with `kind`
one of `schematic-pdf` (Schematic Print of every physical sheet, container `PDF`), `step` (ExportSTEP), `pick-place`,
`gerber`, `gerber-x2`, `nc-drill`, `odb` (ODB++), `ipc-2581` (IPC-2581 rev. B, metric), `bom` (Altium's Simple BOM:
text and CSV), `bom-report` and `bom-report-xlsx` (container `Folder Structure` by default). `bom-report` and
`bom-report-xlsx` are the assembly BOM: Altium's BOM report (`BOM_PartType`, output name `Bill of Materials` /
`Bill of Materials (Excel)`, source the whole project, ActiveBOM data when the project has a BomDoc) in CSV or Excel
(.xlsx). A new `BOM_PartType` outputer has no report settings and writes nothing, so etch writes them as the
outputer's named parameters (`Filter`, `General`, `GroupOrder`, `SortOrder`, `VisibleOrder`): columns Designator,
Quantity, Comment, Value, Footprint, Manufacturer, Manufacturer Part Number, Manufacturer 1, Manufacturer Part 1,
Description; one line per Comment, Footprint and part number; the file is never opened and no export dialog is
shown. The readback row of a BOM report carries `report` (`format`, `batch_mode`, `group_columns`, `columns`,
`parameters`). The report reads back as generator `BOM`. An existing BOM report of the same name is matched,
not trusted: when its `General` settings differ in `BatchMode`, `OpenExported` or `ShowExportOptions`, the plan
lists `set-report` (`changes`: field, expected, current) and apply sets only those three fields (every other
setting stays); a report that does not read back as written fails with `OUTJOB_BOM_REPORT_READBACK_MISMATCH`
and rolls back. `outjob.run` returns `bom_report_outputs` (the names of the run's BOM report outputs). `ipc-2581` is created with a warning: `outjob.run` skips it with `IPC2581_EXPORTER_BROKEN` while Altium's
installed exporter cannot run and refuses boards with negative planes, so give it its own container. A new `gerber`
output plots the board's own copper layers: the stock record's copper entries are replaced by the board's signal
layers and internal planes, read from its native layer stack (Altium's stock numbering: top `0x01000001`, mid layer n
`0x01000000+n`, bottom `0x0100FFFF`, plane k `0x01010000+k`); the overlay, paste, mask and mechanical layers stay as in
the stock record. The apply result lists them in `gerber_copper_layers`.
The plan lists `create-outjob`, `attach`, `bind-project`, `add-container`, `add-output`, `set-source` and
`enable-output` operations and their `plan_sha256`; it is empty when the OutJob already carries every output, matched by generator
and output name. `outjob.outputs.apply` (`expected_project_sha256`, `expected_sha256` when the OutJob exists,
optional `expected_plan_sha256`) performs exactly those operations: a missing OutJob is made by Altium
(`IClient.OpenNewDocument` and a native save-as) and added to the project; outputs come from the registered
outputer factory with their source and Altium's stock configuration record (Gerber, STEP, pick and place, IPC-2581,
Simple BOM) or the BOM report settings above. A PCB
output's source is Altium's project-relative `[PCB Document]` (the project's one PcbDoc, stored as an empty
document path like Altium's stock OutJobs), so the OutJob keeps working after the project folder is moved or
copied; schematic prints take `[Project Physical Documents]`. A bare board file name made Altium plot a new, empty
board of that name, and a full path keeps pointing at the old folder: an existing output whose stored source names
the project's board that way is planned as `set-source` (`current`, `source`) and re-pointed by apply. Other stored
sources are left alone; a missing container is cloned from a container of the same
kind. Native save, close, reopen, readback of every output and an empty re-plan; any failure restores the project
and the OutJob (a created OutJob is removed). With nothing to do it returns `status: unchanged` and writes nothing.
A project with more than one PcbDoc (a board and its panel) refuses the project-relative source
(`PROJECT_PCB_AMBIGUOUS`); give the PCB output an explicit `source` (the full path of a PcbDoc in the project,
`OUTPUT_SOURCE_NOT_IN_PROJECT` otherwise). It is stored as that full path and kept by the re-plan.

#### Output families (`kind: netlist | report | validation | print | mcad | export`)

An `outputs` entry `{kind: <family>, type, name?, container?, settings?}` creates one of Altium's registered
outputers by its stock registration (category, generator and default output name), so the OutJob looks as if the
output had been added in Altium's OutJob editor. `type` picks the member; an unknown type fails with the list of
supported ones.

- `netlist` (19, container `Folder Structure`, source the project): `edif`, `pads`, `orcad-pcb2`, `protel`,
  `protel2`, `multiwire`, `wirelist`, `cadnetix`, `calay`, `eesof`, `intergraph`, `mentor-boardstation`, `pcad`,
  `pcadnlt`, `pcad-pcb`, `rinf`, `scicards`, `tango`, `telesis`.
- `report` (3, `Folder Structure`): `single-pin-nets`, `hierarchy` (project) and `test-points`
  (the board; typed `settings`: `units` `metric|imperial`, `formats` list of `csv|text|ipc|spreadsheet`, `sides`
  list of `top|bottom`, written into the outputer's record over Altium's stock record and read back; drift is planned
  as `set-settings` with field, expected and current).
- `validation` (7, `Folder Structure`): `drc`, `erc`, `differences`, `footprint-comparison`,
  `configuration-compliance`, `component-states`, `bom-checks` (writes `BOM Checks-<project>.html`). A run of exactly one of them returns its findings as
  `validation_findings` of `outjob.run` (rules in the `outjob.run` section above; footprint-comparison logs
  differences as `[Fatal Error]`, so such a run fails with `fatal_error_row` and keeps the report). One validation output per
  container: Altium's validation outputs in one folder overwrite each other's `<project>.html` report, so `plan` and
  `apply` refuse a second validation output in a container (new ones or an existing one enabled there) with 422
  `OUTJOB_VALIDATION_CONTAINER_SHARED` (`details.containers`); give each its own `container`.
- Files written twice: netlist and listing-report outputs (`single-pin-nets`, `hierarchy`) write
  `<project>.<ext>` into their container's folder (`writes` per member, e.g. `NET`, `PRT`, `EDF`, `REP`), so two of
  them in one container that write the same extension overwrite each other and only the last file survives (live: the
  `.REP` reports in one container left only the hierarchy report). `plan` and `apply` refuse such a container
  with 422 `OUTJOB_OUTPUT_FILE_SHARED`, `details.containers` = container -> extension -> output names (wanted outputs
  plus existing ones enabled in a wanted container, one entry per outputer); give each its own `container`.
- `print` (9, container `PDF`; run it with `output_kind: pdf`): `assembly-drawings`, `pcb-prints`, `composite`,
  `drill-drawings`, `composite-drill-guide`, `final`, `mask-set`, `pcb-3d-print` (the board) and
  `harness-wiring-diagram` (the harness project's `.WirDoc`). Netlists need a PCB project: the wire list netlist
  wrote its `.NET` on a PCB project but no file on a harness project. A print run fails with `NATIVE_MESSAGES_ERROR`
  when compiling the project adds errors to Messages even though the PDF is written (live: SpiritLevel's two
  duplicate-net-name compiler errors with `pcb-3d-print`); that is the design's state, not the print.
- `mcad` (4, container `Folder Structure`): `parasolid` (`.x_t`), `vrml` (`.wrl`), `idf` (`.brd` + `.pro` and an
  `IDFReport_<board>.html`) and `dxf` (the board as `.DWG`/`.DXF`). Altium 26.12 reads a new Parasolid or VRML output
  back as `ExportSTEP` and a DXF output as `AutoCAD PCB`; both count as the same generator. `pcb.export` with
  `format` `parasolid`, `vrml` or `idf` plus `project_path`, `outjob_path`, `output_directory` and `output_medium` runs
  such an OutJob (`dxf` keeps its own route with a DXF readback).
- Not offered (refused by plan/apply with 400 `OUTJOB_OUTPUT_NOT_RUNNABLE`, the message naming the reason,
  `details.type` the requested type): `save-as-export-pcb` and `save-as-export-schematic` (`Save As/Export PCB` /
  `Save As/Export Schematic`, Altium's Universal Exporter: a new one stores no export format, and run live it
  generated no file and raised a native error), `gost-bom` (`GOSTBOM`) and `ansys-edb` (`AnsysEDB`). `outjob.run`
  refuses a container holding any of them, also one an existing Altium OutJob already carries (below).

Not offered: the board stack report and BOM checks (Altium 26.12's outputer factory refuses both registrations;
`bom.validate` covers the BOM checks), and two outputs Altium accepts but that wrote no file live (`Files Generated: 0`
in the status report, each in its own container): the Racal netlist and the component cross reference report. Also
not offered: the power-plane print set, the harness layout drawing print and the 3D PDF (`PDF3D`). Run live, each in a
PDF container, all three raised an Altium `Error` message box that blocks Altium until its process is restarted (the dialog monitor
records a `DIALOG_POLICY_UNKNOWN` incident and hard-stops the instance; etch never clicks the box). Nor GOST BOM
(`GOSTBOM`/`GOST BOM`: its run failed in Altium's output batch with COMException "Interface not supported") or Ansys
EDB (`AnsysEDB`: its run opened Altium's modal "Select Folder" window and the job failed). `outjob.run` (also
through `bom.export`, `change_set.apply`, `design.state.apply`) refuses a container that holds one of them in the saved
OutJob (native type `Plane`, `Harness Layout Drawing Print`, `PDF3D`, `GOSTBOM`, `GOST BOM` or `AnsysEDB` with a non-zero `OutputEnabled{n}_OutputMedium{m}`, whatever
its global enable flag) with 422 `OUTJOB_OUTPUT_NOT_RUNNABLE` before it compiles or runs anything; `details.output_medium`
and `details.outputs` (`index`, `name`, `native_type`, `type`, `reason`). Remove the output from that container, or move it to a
container of its own and run that one in Altium by hand.
Several outputs for one missing container plan one `add-container`.

### Uniform declared moves

`state.moves.capabilities` returns the provider-independent identity and writer
route for every managed resource kind. `state.moves.plan` consumes stamped
observed/desired resource catalogs plus an exact-root-bound declared move set.
It rejects undeclared identity changes, semantic payload changes, collisions,
stable-identity mismatches, incomplete continuity surfaces, and address rekeys
for kinds whose native identity is address-stable.

`state.moves.verify` accepts only a blocker-free plan and a post-writer mirror
whose complete catalog root equals the desired root. Checking only the moved
rows is intentionally insufficient: any unrelated resource churn fails the
verification. `state.moves.commit` then advances the continuity state. It
requires exactly one binding for each of `history`, `blessing-ledger`,
`receipt`, and `cache` for every moved stable identity, preserves each binding
hash, and appends plan/verification-bound lineage. Continuity never advances on
an unverified or partially observed move.

The native writer routes are `library.state.apply` for symbols/footprints,
`design.annotation_swap.apply` for component designators,
`pcb.eco_from_schematic` for net labels, `design.pcb.apply` for classes/rooms,
`design.variant.apply` for variants, and `design.outjob.apply` for output
media. Sheets and output generators fail closed because the installed native
model makes their path/tuple the identity and exposes no exact rename setter.

### Explicit schema migrations

`schema.inspect` is the default loader gate for versioned IR. It accepts only
the registered current version and returns typed `OUTDATED_SCHEMA_VERSION` for
an older registered document. It never rewrites the input and never invokes a
migration implicitly.

The only upgrade path is:

1. `schema.migration.preview` writes a dry-run plan bound to the source file
   hash, source semantic hash, source schema/version, target schema/version,
   ordered migration IDs, registry fingerprint and migrated semantic hash.
2. `schema.migration.compatibility` independently replays the plan and proves
   that reverse projection exactly reproduces the source with no dropped
   paths. It performs no write.
3. `schema.migration.apply` requires the exact saved plan and compatibility
   hashes, writes only a separate candidate destination, strictly reloads the
   current schema, and emits a durable apply receipt plus rollback asset.
4. `schema.migration.rollback` accepts only the exact apply receipt and exact
   current destination hash, then restores the prior bytes or removes a newly
   created destination and emits its own receipt.

The standalone .NET CLI exposes the same lifecycle as `schema-inspect`,
`schema-migration-preview`, `schema-migration-compatibility`,
`schema-migration-apply`, and `schema-migration-rollback`; all canonical
serialization, migration IDs, plan hashes, proof logic, and receipt formats
come from the same shared source. Python remains a separately implemented
cross-check. Migrations are source-controlled code; every registered historic
version has a checked-in old/current fixture pair. Schema and version remain
inside every semantic hash, so migrated state cannot impersonate its source.

### Altium preferences

`altium.settings.get` reads a reviewed catalog of Altium preferences through
public typed interfaces: 89 Advanced Settings keys (`IClient.Internal_GetInternalOptions`
→ `IInternalOptions`: type, value, default, visible, beta stage), PCB editor options
(`IPCB_SystemOptions`) and schematic preferences (`ISch_Preferences`). Names
matching license, account, sign-in, Workspace, Altium 365, credential and similar
patterns are denied before any value is read; string-valued options are never read.
There is no preference-file or registry access. The result carries a fingerprint of
all values and an `engine_fingerprint` over the settings that change geometry, rule
evaluation or multi-board behaviour (rule sets, advanced/dynamic pour, true-arc
rendering, zero solder-mask expansion, Z-axis clearance, OpenCASCADE MBA engine,
polygon repour mode). `etch upgrade check` records the engine settings in its receipt.

`altium.settings.apply`, `system.fault_canary` and `system.upgrade_gate.run` run only on an instance whose `server.json` lists them in `ownerApprovedActions` (default: none); otherwise the job is refused with 403 `OWNER_APPROVAL_REQUIRED` before it is queued.

`altium.settings.apply` takes `{section, key, from, to}` changes. Each `from` must
equal the current value (`SETTINGS_STALE` otherwise), every write is read back,
and a value Altium does not adopt (`SETTINGS_WRITE_NOT_ADOPTED`; for example
`PCB.Routing.ShowPreview`) rolls back every change of the request. Writes are
refused while another Altium process runs (`SETTINGS_OTHER_ALTIUM_RUNNING`),
because Altium writes preferences to disk when it exits and a later exit would
overwrite them. `allow_other_altium: true` lifts that refusal for one request; the
result then reports `other_altium_processes` and a `shared_preferences_warning`.
Some engine settings take effect only after an Altium restart.

Measured on 26.12: an Advanced Settings write through `IInternalOptionsWriter` is
stored at once for the Windows user (it survives a forced Altium kill), so every
Altium process of that user reads it at its next start. `UI.UseActiveBar=false`
removes the schematic Active Bar from the canvas for documents opened after the
write, so schematic highlight captures are no longer refused for that bar.

`altium.settings.census` is a read-only machine census of the preference surface:
every Advanced Settings name from `IInternalOptionsReader.GetOptions()`, checked
against a fail-closed deny filter (account, licence, sign-in, Altium 365,
workspace and server connections, credentials, proxy/SSL/connectivity,
publishing) before anything else about it is read; scalar values and defaults
(string values are never read); the public getter/setter pairs of the typed PCB
and schematic preference interfaces (values only from the global receivers); and
`IOptionsManager` key names for a fixed set of section names per server module.
Each entry has domain, owner, key, value type, read and write route and a risk
tier; the result carries the Altium build stamp.

`altium.settings.backup_probe` (diagnostic) calls Altium's own
`IServerInternalOptionsManager.SaveSettingsToFiles` with one file in a new folder
under the instance work root and, with `load_verify`, `LoadSettingsFromFiles` on
the same file, comparing a value fingerprint before and after. Dialogs fail fast
through the global dialog policy. On 26.12 the save returns without a dialog but
writes no file for a caller-supplied list, so it is not a backup route yet.

```text
etch settings get [--engine] [key ...]
etch settings set [section/]key=value ... [--dry-run]
```

`etch settings set` runs `altium.settings.apply`, which is refused (`OWNER_APPROVAL_REQUIRED`) until the instance opts in. To enable: `windows\set-server-json-keys.ps1 -Path <instance config>\server.json -Json '{"ownerApprovedActions":["altium.settings.apply"]}' -Apply` (list only the actions you need); the host re-reads server.json, no restart needed.

### Enclosure bodies (`pcb.enclosure.plan`, `pcb.enclosure.apply`, schema `org.etch.pcb-enclosure` 1.0.0)

An enclosure STEP model goes onto a board as a free 3D body (a component body with no owning component), so
Altium's Component Clearance rule checks every part against the housing. Route: `PCBObjectFactory(eComponentBodyObject)`,
`IPCB_ComponentBodyHelper.ModelFactory_FromFilename` + `SetModel` (no import dialog), `IPCB_Model` origin and
`SetState(rx, ry, rz, dz)`, `SetEmbed(true)`, `SetState_FromModel`, then the standoff; `IPCB_Board.AddPCBObject` /
`RemovePCBObject`. Ownership: identifier `enclosure:<id>` plus the MCAD union-index tag of kind `enclosure`;
`pcb.mcad.apply` never touches these bodies and enclosure apply never touches other bodies.

Desired body: `id` (1-32 chars), `step_path` (`.step`/`.stp`, inside an allowed root and inside the board's
folder; no reparse points), `at_nm` `[x, y]` from the board origin (default `[0, 0]`), `rotation_deg`
`[rx, ry, rz]`, `z_nm` (model dz), `standoff_nm`, `layer` (default `Mechanical 13`), `opacity` (0..1). The model's
own frame is used as is: z = 0 is the board surface of the body's layer side.

`pcb.enclosure.plan {path, bodies}` is read-only (read guard; the modified flag is never reset) and returns
`ops` (`create`, `replace` with `differences`, `remove`), the current `bodies` readback (layer, `at_nm`,
`rotation_deg`, `z_nm`, `standoff_nm`, `overall_height_nm`, `opacity`, model `checksum`/`embedded`/`file_name`,
`bounds_nm`), `changed` and `plan_sha256` (canonical hash of the board hash, the ops and the desired rows). The
STEP identity is the native model checksum of a headless load into a detached body; the file SHA-256 is reported
too. `bodies: []` plans the removal of every etch-owned enclosure body.

`pcb.enclosure.apply {path, bodies, expected_sha256, plan_sha256}` re-plans, refuses `NATIVE_STATE_STALE`,
`UNSAVED_DOCUMENT_CHANGES` and `ENCLOSURE_PLAN_STALE`, returns `status: "unchanged"` without saving when the plan
is empty, and otherwise writes a backup, applies, saves, closes and reopens, and requires an empty re-plan
(`ENCLOSURE_READBACK_MISMATCH`, then `PCB_ENCLOSURE_APPLY_ROLLED_BACK` with the original bytes restored).

Collision: `pcb.collision.check {include_free_bodies: true}` (aabb mode only; `COLLISION_FREE_BODIES_NEED_AABB`
with declared pairs) adds `free_body_count`, `free_body_candidate_count`, `free_body_pairs` (component record,
body record, `body_identifier`, gated native verdict) and `free_body_collisions` (`designator`,
`body_identifier`); colliding free-body pairs count in `colliding_pair_count` and `verdict`. The dedicated
Component Clearance pass of `pcb.drc` reports the same part-versus-body violations. A board whose batch rule set
leaves Component Clearance out shows no violation in `render.document drc: true`; use `pcb.drc` for the verdict.

#### `settings.*` umbrella

- `settings.inspect {sections?, keys?}` returns the reviewed values with `risk` (R0 cosmetic, R1 editor behaviour,
  R2 engine or output), `tier` (`low` for R0/R1, `approval` for R2), `effect` (`live` or `restart`), the
  fingerprints and the routes of project/document settings (`delegated`).
- `settings.plan {changes: [{section, key, to}]}` returns a plan bound by `content_hash`, with `from`, `to`,
  risk, tier and effect per item. A denied name refuses `SETTINGS_KEY_DENIED` before anything is read; an
  unreviewed key refuses `SETTINGS_KEY_UNREVIEWED` (read-only); `project`/`document`/`workspace` sections refuse
  `SETTINGS_DELEGATED` with the owning typed writer (`project.options.*`, `project.parameters.*`, `pcb.grids.*`,
  `schematic.document.set-sheet`, `design.pcb.*`, `design.outjob.*`, `design.draftsman.*`, `design.workspace.*`).
- `settings.apply {plan, approval_path?, attribution_ledger_path?, allow_other_altium?, accept_restart?}` checks
  the plan hash and Altium build, writes a typed backup of every reviewed key, writes each item against its
  expected value, reads it back and rolls every written key back on any mismatch, then stores a receipt under
  the instance work root (`settings/receipts`). R2 items need a sealed operator approval of the plan hash
  (`SETTINGS_APPROVAL_REQUIRED` otherwise). Restart-effect items need `accept_restart`; the receipt then
  carries `restart.pending`. etch does not restart Altium itself.
- `settings.restore {receipt_id}` writes the receipt's prior values back from its backup (the current values
  must still be the applied ones, otherwise `SETTINGS_STALE`), with readback, and stores a restore receipt.
- `settings.export {sections?}` stores a portable profile of every reviewed, writable scalar;
  `settings.import {profile | profile_id}` turns one into a plan and never writes. Unknown or unreviewed keys
  are listed in `skipped`.
- Persistence (measured on 26.12): Advanced Settings are stored at once and survive a forced kill. PCB and
  schematic editor preferences live in the process's memory: a forced kill loses them, and Altium saves them
  when the process exits normally. Receipts mark this per change (`persistence`). With other Altium processes
  of the same Windows user running, apply needs `allow_other_altium`, and the receipt carries the write-back
  warning: one of them that exits normally later can write its older editor preferences back.

### Multi-board collision validation 3.0.0 and enclosure STEP parts

Design rule: `multiboard.assembly.validate` gates `passed` on an
etch-side cross-board check (`MultiBoardBrepCheck.cs`) and runs Altium's
native Check Collisions (command 27, about 700 s, misses same-component overlaps)
only with `native_cross_check: true`. Both lists appear side by side in `findings`
(`source: "etch-native-brep" | "native-check-collisions"`), and any unwaived native
collision also fails `passed`. A native collision is never overruled. The check is
read-only. The MbaDoc and every referenced PcbDoc must be saved
(`MBA_INPUT_UNSAVED`). Their hashes, the MBA part matrices and mate count, and the
PCB 3D-exporter options must be unchanged afterwards. The check opens no dialog
and saves nothing.

How the check works (see `MultiBoardBrepCheck.cs`):

- **World frame.** MBA's own `Export3DStep` world STEP is the frame reference and
  the default component body source. Each PCB part's world assembly is a STEP
  assembly with as many children as the part has SDK components whose children
  coincide solid for solid with the world STEP solids (same distinct-vertex count,
  bidirectional vertex error at most `frame_tolerance_mm`, default 1e-4), either
  as stored (non-identity poses: MBA bakes the part placement into the assembly)
  or placed once with the SDK part matrix (`SetValues(m00,m10,m20,m30, m01,…)`,
  row-vector, translation m30–m32, mm; identity poses). The assembly whose every
  child resolves to an identity (below) wins; identical boards therefore map to
  their own assemblies. No common recentering is applied. If no assembly
  qualifies the result is `cross_board.status: "frame-unqualified"`
  (`MBA_OCC_FRAME_UNQUALIFIED`) and `passed` is false.
- **Identity.** MBA STEP component labels carry NAUO numbers, not designators.
  A world child is identified by geometry: a native PCB BREP label
  (`ExportBoard3DModelToOCCDoc`) named like an SDK component that coincides with
  it under the part matrix, or else the single PCB component whose 3D-body XY
  bounds equal the child's in the PCB frame (inverse part matrix, 0.05 mm). Both
  must agree when both exist. Duplicate or missing identities are reported
  (`MBA_OCC_GEOMETRY_UNSUPPORTED`) and fail `passed`.
- **Component bodies.** A component's body is the native PCB BREP label only when
  exactly one label (after merging labels that are the same body) coincides with
  the world child; otherwise it is the world STEP child itself.
- **Board bodies.** The board is the native PCB BREP label whose XY bounds equal
  the PCB outline (0.01 mm) and whose Z range equals the world STEP board child
  (label `0:1:1:2`; the unplaced definition `0:1:1:3` sits at +Z and a
  component model also carries a `Board` label, so names are never used). The
  MBA world board is not used as a body (its shell is invalid).
- **STEP parts.** A STEP part is loaded from its own file, placed with its part
  matrix and must coincide with the world STEP. The body is attributed like native
  Check Collisions does: Altium lists two `$BOARD$` components for a STEP part and
  the native finding uses the higher one (`77551b0d…61df` = Board-A/U1 against
  STEP component 1); any other component shape is an error, not a guess.
- **Broadphase.** Only pairs of different parts are checked; PCB DRC kind 24 owns
  same-board pairs. The check filters them on MBA part bounds, then on body and
  solid AABBs expanded by `clearance_mm` (default 0). Above `max_components`
  (default 400) it stops with `MBA_OCC_SCOPE_TOO_LARGE` before any export.
- **Lower bound.** A constituent pair is skipped when its boxes are farther apart
  than the clearance in either part's own source frame. The check maps the other
  solid's world box into that frame; rigid frames preserve distance, so this is a
  lower bound and skipped pairs are provably clear. It mainly prunes rotated
  boards, whose world boxes are loose. Source-frame boxes are used for a body only
  when each one, mapped back to the world, encloses its world solid
  (`bodies[].local_bounds`). The skipped count is `lower_bound_skipped_solid_pairs`.
- **Pair checks.** Per constituent-solid pair (never a whole compound), ordered by
  box overlap, the installed OCC kernel first runs `BoolShape_Common` on copies
  (`MakeCopy`); the first real overlap decides the pair. `MinDistance` runs only
  when no Common decided it, and stops at an exact 0.
- **Classification.** In order: `overlap` (a Common with a solid);
  `unresolved` (a failed status, `MBA_OCC_GEOMETRY_UNSUPPORTED`, or only
  numerically tiny Commons whose bounding box is at most 1e-6 mm³,
  `MBA_OCC_NUMERIC_SUSPECT`); `contact` (distance 0) or `below-clearance`;
  `clear`. Volumes are never summed and an empty Common is never read as
  clearance.
- **Gating (design rule).** `overlap`, `unresolved` (suspect Commons
  included), `below-clearance` (only possible with `clearance_mm` > 0) and every
  native collision fail `passed`. A `contact` (distance 0, no overlap) is reported
  as a finding with `gating: false` and counted in `unwaived_contact_count`, but it
  does not fail `passed`. Every finding row carries `gating`.
- **Kernel limits.** `IPCB3D_ShapeTool` has no `BRepCheck_Analyzer` /
  `BRepAlgoAPI_Check`, no volume, no fuzzy value and no non-destructive flag (the
  OCP research used all four). An invalid Boolean input is therefore detected only
  when the kernel reports a failed status; `penetration_mm` stays null; the Common
  bounding box (`common_bounds_mm`) bounds its volume.
- **Native cross-check.** With `native_cross_check: true`, each native cross-part
  collision is looked up in the etch verdicts (`cross_board.native_agreement`). A
  native collision the etch check calls clear (or never examined) marks the etch
  frame unqualified and discards its findings; `contact`/`unresolved` verdicts are
  listed as not confirmed. The native collision fails `passed` either way.

Finding IDs come from the same `{part_id, component_id, identity}` shape as native
IDs, so one waiver covers both views of a pair. `waivers.apply` additionally
accepts `engine` and `source` as provenance.
`waivers.apply` accepts only collision IDs that the last
`multiboard.assembly.validate` of the same MbaDoc (same sha256) reported: an
unknown ID is refused with 409 `COLLISION_ID_UNKNOWN` (`unknown_count`,
`waiver_indexes`), and without such a validation every waiver is refused with
409 `COLLISION_VALIDATION_REQUIRED`. Validate keeps the reported IDs in the
instance state folder (one file per MbaDoc hash, IDs only).

Engine handling:

- The MBA engine (`System.MBAEngine.UseOpenCascade`) is read, never written. It is
  reported in `engine` and tagged on every finding.
- `expected_engine` (`opencascade` | `c3d`) refuses a mismatch with
  `MBA_ENGINE_MISMATCH` before any native work.

`multiboard.assembly.plan`/`apply` accept add-only `step_parts: [{step_path,
step_sha256, matrix}]`. The matrix is an explicit homogeneous 4×4 and is part of
`plan_hash`. Plans without STEP parts keep version 2.0.0 and their hash.

Apply with STEP parts:

1. A BREP preflight (`ENCLOSURE_STEP_NOT_BREP` for a file without solids, such as a
   CSG `BLOCK` placeholder) runs before the backup.
2. `AddSTEPPart` adds each part and `SetPartTransformByPartId` places it. The
   MbaDoc document is saved, closed and reopened. The PrjMbd container is never
   saved.
3. The cold readback checks:
   - one new `ptSTEP` part per entry with the same file name;
   - the transform within setter quantisation;
   - axis-aligned bounds equal to the transformed preflight bounds within 1e-3 mm;
   - prior part transforms unchanged.

   A mismatch raises `MBA_STEP_READBACK_MISMATCH`, which restores the backup.
4. Any failure restores the backup byte-exact, then reopens it cold. Parts, types,
   paths, all 16 matrix values and mates must equal the state read before the
   mutation, otherwise the result is `ROLLBACK_FAILED`. `MBA_APPLY_ROLLED_BACK`
   reports `restored_sha256` and `cold_readback_equal`. The proof hook
   `fault_after: "save" | "readback"` raises `MBA_FORCED_FAULT` after the native
   save or after the reopen readback; it is not part of `plan_hash`.

Removing or replacing a STEP part is not offered. To re-apply, restore from the
backup and add the part again. Writes stay behind `MultiboardWritesEnabled`.

## Altium surface manifest

Every build of `Etch.Plugin.dll` and `Etch.Worker.dll` records which Altium API items each action uses. Later
Altium versions are checked against this record per action, so a change in Altium hides only the actions that
really use the changed item.

**Where it lives.** The record is embedded in each assembly as the resource `Etch.AltiumSurface.json.gz`.
An uncompressed copy, `Etch.AltiumSurface.json`, is written next to the build output. Both are deterministic:
sorted, no timestamps, and the gzip header has no name and mtime 0.

**How it is made.** `src/AltiumSurface.targets` runs `tools/AltiumSurface` before `CoreCompile`. The tool reads
the same sources, references, defines and language options that csc compiles, so a build with the private
overlay includes the overlay's actions. It uses the Roslyn assemblies of the .NET SDK that runs the build (no
NuGet package). After `CoreCompile`, a parity check fails the build if csc compiled other source files than the
tool read. `-p:EtchAltiumSurface=false` skips the manifest (no resource is embedded then).

**Entry points.** The constant arms of `ManagedActions.Dispatch` and of the host's `job.Action` switch
(`system.worker.*`, only in `Etch.Plugin.dll`). The tool follows calls, property and field accesses,
constructors, method groups, operators, conversions, `foreach` enumerators, and interface and virtual dispatch
to every source implementation. Overlay handlers are followed per action through the overlay's action table.
`ManagedActions.Execute` with an action that is not a constant is not followed; it is recorded as
`composite` `*`, and each sub-action is checked when it runs.

**Format** (`schema` `org.etch.altium-surface`, `version` 1):

```json
{"actions": {"pcb.inspect": [0, 5, 17]},
 "compiled_against": {"altium_version": "26.10.1.5", "modules_sha256": {"Altium.SDK.dll": "…"}},
 "host": [3, 4],
 "items": [{"asm": "Altium.SDK.Interfaces", "k": "method", "name": "GetState_Text",
            "params": [], "ret": "System.String", "type": "PCB.IPCB_Text"}],
 "overlay_only": [],
 "schema": "org.etch.altium-surface", "version": 1}
```

- `actions`: for each action, the indexes into `items` that its code reaches.
- `host`: items that the plugin needs in order to load at all: Altium base classes (`ServerModule`), the
  members those classes override, and the Altium interfaces that the plugin implements, with all their members.
- `items[].k`: `method`, `ctor`, `property`, `field`, `const` (with `value`), `enum-name` (type and member name,
  no value; enum values are looked up by name at run time: literal `AltiumEnum.Value`/`TryValue`/`Is`/`IsAny`
  names and the string cases compared with `AltiumEnum.NameOf(x)`), `type`, `qi` (interface cast, with `iid`), `reflect`,
  `binding`, `process`, `pinvoke` or `composite`. If a field does not apply to a kind, it is left out. `arity` is
  written only for generic methods. `via` names the reflection call.
- Type names use the CLR format: namespace, `+` for nested types, `` `N `` for generic arity, `[]`, `&` for
  by-ref parameters.
- `name` `"*"` means that the name is only known at run time. Such items, like `reflect`, `binding` and
  `process`, cannot be checked statically: the action is then compatible but unverified.
- `overlay_only`: in a build without the private overlay, the actions that only the overlay implements.

**Reflection names.** If code reflects on Altium with a name that is not a compile-time constant, the member
that contains the call must name its targets with `[AltiumSurface("Type", "Member")]` (`"*"` for an untyped COM
object or for a name taken from a reviewed list). Otherwise the build fails. A stale annotation also fails the
build. Constant names, including names passed through etch helper methods, are recorded without an annotation.

**Gates at build time.** The build fails in these cases:
- a catalogue action has no dispatch arm, or a dispatch arm is missing from the catalogue;
- an overlay build has an overlay-only action without a handler;
- the tool could not bind the compilation exactly as csc does.

**Reading it.**
- `jq '.actions["pcb.inspect"] | length' Etch.AltiumSurface.json` counts an action's items.
- `dotnet run --project native/managed-plugin/tools/AltiumSurface -c Release -- check --manifest
  Etch.AltiumSurface.json --altium-system "<other Altium>\System"` lists the actions that another Altium would
  hide, with the reasons, without loading Altium (`member-missing`, `signature-changed`, `enum-member-missing`,
  `const-changed`, `iid-changed`, `type-missing`).
- `… -- selftest` runs the fixture table (`tests/test_altium_surface_manifest.py`).

## Altium surface probe

The plugin checks the embedded manifests against the running Altium at host load and once per worker generation
(after a hot reload), cached by worker hash, Altium version and module hashes. Worker actions use the worker's
manifest; the host-handled `system.worker.*` actions and the `host` items use the plugin's. It takes well under
0.3 s (about 0.1 s for both manifests against the static AD26 copies).

- Rules (as `tools/AltiumSurface check`): interface members bind on the exact referenced interface, class members
  on the base chain, constructors on the exact type; property and field types, parameter lists and generic arity
  must match; `enum-name` needs the member; `const` its value; `qi` the `GuidAttribute` IID. Only the accessible
  API counts (public and protected members; nothing is invoked). `pinvoke` exports are not checked in the plugin
  (the public tree carries no native export lookups); such items count as compatible, as in the offline `check`.
  `reflect`, `binding`, `process` and `composite *` items make an action `compatible-unverified`, never hidden. A
  reflection error while checking one item also counts as unverified.
- Interfaces etch implements and the Altium base class of the plugin are also checked for abstract members the
  manifest does not list (`why` `interface-member-added`): Altium added a member etch does not implement, so the
  CLR would refuse etch's type. Any incompatible `host` item means "this etch does not support this Altium
  version; update etch": the plugin serves only `/v1/health`, `/v1/ready`, `/v1/altium-compat` and
  `/v1/openapi.json` and answers everything else with 409 `ALTIUM_HOST_INCOMPATIBLE`.
- `GET /v1/capabilities` marks an incompatible action `maturity` `unavailable-altium-incompatible` with `reasons`.
  The MCP tool list stays static; such actions answer with the 409 and its hint.
- A probe that cannot run (a build without manifests, an unreadable resource) hides nothing and reports
  `probe_error` in `/v1/altium-compat`.
- New-version notice: on the first dispatcher-timer tick at least 5 s after load, with no job running or queued
  and no dialog hard stop latched, the plugin decides once per process (`AltiumCompatNotice.Decide`: probe
  summary + qualification records + shown-state). A running build (version and every module hash known) that no
  record applies to and that was not announced before gets one `[Warning]` line in Altium's Messages panel
  (source `etch`) and the same line in the etch status panel:

  ```text
  etch: Altium <ver> is new — API surface compatible for <compatible>/<total> actions, <n> hidden; writes in <families> families wait for a check: run `etch upgrade check` (self test), `etch upgrade qualify --manual`, or wait for the maintainer list (`etch update check`)[. Hidden: <up to 5 actions>[ and <m> more]; see `etch doctor`]
  etch: Altium <ver>: this etch does not support this Altium version; update etch (`etch update check`)
  ```

  Counts are those of `/v1/altium-compat` (unverified counts as compatible). The second, shorter line replaces
  the first when the host floor fails, records or not. Nothing is shown without a main window or Messages manager, for a qualified build, or
  for an unknown build. The plugin never runs the check and never opens a dialog; it registers no notification
  handler of its own (the existing timer tick drives it). Shown builds are kept in
  `upgrade-gate\altium-notice-shown.json` (schema `org.etch.altium-notice-shown` v1, `shown[{key, kind
  (new-build|host-floor), altium_version, modules_sha256, at}]`, newest 64, temp file + rename); an unreadable
  file counts as nothing shown. The status-panel line disappears once a record qualifies the build.
- Native bindings (`config/native-bindings.json` and the overlay's table) are not in the manifest; they keep their
  own exact-build checks (`system.native_bindings.status`).
- Tests: `tests/test_altium_compat_probe.py` runs `tools/AltiumSurfaceProbeTests`, which compiles the plugin's own
  `AltiumSurfaceProbe.cs`, `AltiumCompatCore.cs` and `AltiumCompatNotice.cs`, probes the built Plugin and Worker manifests against
  local folders with the Altium reference assemblies of 26.10.1.5 and 26.12.2.9 (reference sets, see
  [BUILDING.md](../BUILDING.md); metadata only, 0 incompatible) and checks that mutated manifests
  hide exactly the affected actions.

## Mutation promotion gate

Every mutating family must pass on an isolated copy:

1. inspect initial native state;
2. produce a hash-bound plan;
3. create a file backup and begin an owned transaction;
4. apply only stable-ID-owned resources;
5. native safe save, close and reopen;
6. exact read-back and semantic diff;
7. compile/DRC and native rendering where applicable;
8. rollback on any failed postcondition;
9. cold-start repetition before capability promotion.

## Altium correctness invariants

- Geometry conversions use the runtime `EDP.Utils` scale measured over
  1,000,000,000 coordinates (`2.54 nm/coordinate` in the validated runtime). The unsafe
  `MilsToCoord`/`CoordToMils` helpers and one-coordinate `CoordToMMs` sampling
  are not used. Every converted value is checked against the signed native
  coordinate range.
- PCB bound subtraction is widened before arithmetic. Board outlines must be
  closed, simple, nonzero, and at least 0.1 mm; dimensions over 1000 mm require
  an explicit opt-in. Board-shape and impedance mutations require exact native
  close/reopen semantic readback.
- PcbLib fills are persisted through `X1/Y1/X2/Y2`; their reported center is
  derived from those corners. Altium's rotation-dependent anchor is exposed
  separately and is not mislabeled as the center.
- SchDoc and SchLib polygon/wire vertices are 1-based in Altium. Writers and
  inspectors iterate `1..VerticesCount`; index zero is invalid sentinel data.
- Wire and polygon locations are derived from their vertices, so redundant
  `at_internal` input is rejected. SchLib pins use their persisted electrical
  identity because Altium regenerates their UniqueIDs during ownership attach.
- Inspection preserves the document's preexisting modified state even when
  traversal or artifact creation throws. Mutations reject unsaved documents,
  and iterator/property failures are errors or structured incomplete results,
  never empty collections presented as proof.
- IPC CSV input has an exact header/column contract, requires nonblank
  `FootprintName`, preserves source line numbers, and rejects duplicate headers,
  duplicate footprint names, malformed quoting and unterminated fields.
- Completed jobs publish result/error, timings and completion timestamp before
  their terminal status. A result over 16 MiB is written to
  `<work root>\_results\job-<id>\result.json` and the job reply carries its
  reference (`result_spilled: true`, `artifact` with path, bytes and sha256);
  the client downloads it. Retained job results are bounded by both 512 jobs
  and a 64 MiB aggregate budget.

## Schematic unions

`schematic.unions.inspect` (`path`, optional `all_objects`, optional `artifact_path`) is read-only: it
iterates the SchDoc's top-level objects through the typed ISch container, reads each object's `UnionIndex`
(and `Locked`) record field from `ExportToParameters()`, and returns `union_count` and `unions[]`
{`union_index`, `member_count`, `members[]` {`object_id`, `object_kind`, `identifier`, `description`,
`unique_id`, `union_index`, `locked`}} with the file `sha256`; `all_objects: true` adds `objects[]` with
the same record for every top-level object (`union_index` 0 = in no union). Hash and modified flag are
checked before and after (`READ_ONLY_INSPECTION_MUTATED_FILE`).

`schematic.unions.plan` (`path`, `create` [[unique ids]], `break_indexes` [union indexes]) is read-only and
returns `source_sha256`, `if_hash`, `created`, `broken`, `assignments[]` {`unique_id`, `object_id`,
`from`, `to`}, `unions_before` and `unions_after`. Breaks run first, so members of a union broken in the
same request may join a new one; a new union takes the next index above the document's highest; broken
indexes are not reused. Refusals: `UNION_REQUEST_EMPTY`, `UNION_CREATE_TOO_SMALL` (fewer than two ids),
`UNION_MEMBER_REPEATED`, `UNION_MEMBER_NOT_FOUND`, `UNION_MEMBER_AMBIGUOUS`,
`UNION_MEMBER_ALREADY_IN_UNION`, `UNION_MEMBER_LOCKED`, `UNION_INDEX_INVALID`, `UNION_BREAK_REPEATED`,
`UNION_NOT_FOUND`, `UNION_CREATE_INVALID`. The old param name `break` (a Python keyword) is refused with
`UNKNOWN_FIELD` and a `hint` naming `break_indexes`. The `if_hash` covers the source hash, the whole membership
snapshot and the assignments.

`schematic.unions.apply` takes the plan's `path`/`create`/`break_indexes` plus `expected_sha256` (the plan's
`source_sha256`) and `if_hash`; it refuses `SHA256_MISMATCH`, `UNSAVED_DOCUMENT_CHANGES` and
`IF_HASH_MISMATCH`, then backs the SchDoc up and sets each assignment through a typed setter. The SDK
iterator hands out COM RCWs (`System.__ComObject` on 26.12.2.9) and the SDK `SCH.ISch_*` projection has no
union member, so the setter is resolved per object in order: the COM-visible
`SCHInterfaces.IGraphicalObject.SetState_UnionIndex`, then the engine class
`Altium.Sch.DataModel.EngineObjects.SchGraphicalObject.SetState_UnionIndex` (owning public interface
`Altium.Sch.Interfaces.Objects.ISchDataGraphicalObject.SetUnionIndex`); the reply names the `route` used. It
then safe-saves, closes, reopens and compares the `ExportToParameters` membership with
`unions_after`. Any failure restores the backup byte-exactly (`SCH_UNION_APPLY_ROLLED_BACK`, else
`ROLLBACK_FAILED`) and reloads the SchDoc from the restored file (Altium keeps a project document
loaded after a close); a SchDoc that was closed before the job is closed again and any modified copy the
project still holds is reloaded and discarded; the rollback details carry `rollback_verified` (disk restored,
no held copy modified, open state as before the job; false when not provable); an object without the typed setter is refused before any change
(`SCH_UNION_WRITE_UNAVAILABLE`); `fault_after: "save"` is a test-only failure after the save
(`SCH_UNION_FAULT_INJECTED`, rolled back). No `Sch:ManageUnions` process call, no union manager, no
dialog. Status: code; live proof pending.

## Reusable block actions

The released managed surface includes `schematic.block.inspect`,
`schematic.block.apply`, `pcb.room.inspect`, `pcb.room.apply` and
`pcb.room.verify`. They are hash-bound, backup-first and verified after native
save/close/reopen. `pcb.room.apply` preserves locked components unless the
caller explicitly sets `allow_locked_components`; owned layout replacement
similarly requires `allow_replace_owned`. `pcb.room.inspect` can limit geometry
to `managed_addresses`, which are resolved to deterministic native ownership
indices. See `REUSABLE-BLOCKS.md` for the complete lifecycle and contracts.

`pcb.layout.replicate.plan` (read-only; CLI twin `etch call pcb.layout.replicate.plan`) copies a source room's
layout to the other channels of a multi-channel board. Parts are matched across channels by the last segment of their
source unique id; each target keeps the source's relative layout, translated by the difference of the rooms'
lower-left corners. Parameters: `path`, `source_room`, optional `target_rooms` (default: every room that shares a
channel part with the source), `placement` (default true), `room_shape` (default true) and `copper` (default false).
The reply carries `status` (`planned`, `blocked` or `no-op`), `expected_sha256`, a per-target summary (matched,
moved, locked, copper copied and skipped nets, unmatched parts) and a `pcb.room.apply` plan; `apply_with` names the
exact apply call. Conflicts block the plan: `target-room-has-copper` (copper on the target's mapped nets that a
replication did not create), `component-without-source-id`, `channel-key-ambiguous`. Placement operations carry the
target part's own `source_hierarchical_path`. The document lease checks only parameters the catalogue declares as
file paths, so such hierarchy strings are not treated as paths.

### Schematic hierarchy (sheet symbols and child sheets)

| Action | Mutating | Parameters | Result / refusals |
| --- | --- | --- | --- |
| `schematic.block.plan` | no | `path` (SchDoc), `instances` (same shape as `schematic.block.apply`), optional `deleted`, `allow_update` | per sheet symbol `create`/`update`/`unchanged`/`conflict` with field differences, `counts`, `converged`, `expected_sha256` for `schematic.block.apply`. Read-only guard: `READ_ONLY_INSPECTION_MUTATED_FILE`. |
| `schematic.block.from_sheet` | no | `child_path`, `stable_id`, `at_nm`, optional `name`, `mode` | a block `instance` whose entries are the child sheet's ports (outputs right, the rest left, 100 mil grid), `port_count`, the child's SHA-256. Feed the instance to `schematic.block.plan/apply`. |
| `schematic.block.sheet_from_symbol.plan` | no | `project_path`, `path` (parent SchDoc), `stable_id` (sheet symbol) | `child_path` from the symbol's file name, one port per distinct entry name, `state` `create`/`add_to_project`/`unchanged`/`conflict`, port `differences` for an existing child, `expected_sha256` of the parent. |
| `schematic.block.sheet_from_symbol.apply` | yes | as plan + `expected_sha256` | `applied` (new child made by Altium, ports placed through the typed factory, added to the project, close/reopen port readback, `child_sha256`, `parent_sha256`, `project_backup`) or `unchanged`. Refusals: `NATIVE_STATE_STALE` (parent changed), `CHILD_SHEET_EXISTS_DIFFERENT` (409, with the plan), `SHEET_SYMBOL_NOT_FOUND`, `SHEET_SYMBOL_FILE_NAME_INVALID`; a failure after the write returns `SHEET_FROM_SYMBOL_ROLLED_BACK` (new child deleted, project file restored from the backup) or `ROLLBACK_FAILED` with the backup path. |
| `schematic.block.sync.plan` | no | `path` (parent SchDoc), `stable_id` (sheet symbol), optional `direction` (`both` default, `to_sheet`, `to_symbol`), `io_from` (`entry`/`port`; default entry for to_sheet, port for to_symbol, required for both when I/O types differ), `renames` (`[{entry, port, keep: entry\|port}]`) | `state` (`unchanged`/`sync`/`conflict`), `operations` (`add_port`, `add_entry`, `rename_port`, `rename_entry`, `set_port_io`, `set_entry_io` with positions), `conflicts`, `unmatched_entries`/`unmatched_ports` (the side the direction leaves alone), `new_height_nm` when new entries pass the bottom edge, `expected_sha256` + `expected_child_sha256`; the child must exist (`CHILD_SHEET_NOT_FOUND` points to `sheet_from_symbol`) |
| `schematic.block.sync.apply` | yes | as plan + `expected_sha256`, `expected_child_sha256` | `applied` (typed setters/factory on the parent symbol and the child ports, only changed files saved and backed up, close/reopen re-plan must be `unchanged`), `unchanged` (nothing saved); refusals `NATIVE_STATE_STALE`, `BLOCK_SYNC_CONFLICT`, `UNSAVED_DOCUMENT_CHANGES`; a failure restores both files (`BLOCK_SYNC_ROLLED_BACK`). Nothing is deleted |

The `sheet_from_symbol` and `sync` actions close every sheet they opened before returning and list them in
`job_opened_sheets` (`closed`, `load-transient-cleared-closed`, `kept-modified` + reason). Loading the project can
flag a sheet modified without any edit; such a flag is cleared without saving only when the sheet was not open
before the call and its file hash and loaded contents are unchanged since the call opened it. Otherwise the sheet
stays open and modified, and the job lifecycle refuses it. Sheets that were already open are never touched.

## Reusable design blocks (etch reuse)

`etch reuse capture|plan|apply` (`src/etch_for_altium/etch_reuse.py`) is a client-side planner over existing
actions; it adds no host action. A block (`org.etch.reuse-block`, sealed by `block_sha256`) is captured from a
sheet-book page plus three read-only reads of the source board (`pcb.room.inspect`, `pcb.copper.inspect`,
`pcb.routing.topology.inspect`; both inspections must report `read_only_unchanged: true`). It holds the page, its
sheet symbol and netlist slice, the parts relative to an anchor part (position, rotation, side, lock) and the block's
own copper: tracks inside the block region (pad bounds plus `--margin-mm`, default 1.5 mm), tracks that leave it cut
at the last same-net block pad they pass, vias that kept copper reaches; loose stubs are trimmed back to the last pad
or dropped.

`plan` (`org.etch.reuse-plan`, sealed by `plan_sha256`) takes a placement list (`instance`, `sheet_at` = bottom-left
corner of the sheet symbol in book units, `at_nm` = anchor position, `rotation` 0/90/180/270, `nets`
block-net -> target-net, optional `designators`, `no_erc`). Per instance it derives a child sheet
(`<doc>_<INSTANCE>.SchDoc`, object ids suffixed `_<INSTANCE>` because Altium keeps them unique per project; ports
and power ports renamed by the net map), a sheet symbol with a wire and net label per
entry, the netlist rows, next
free designators (book and board; an instance already in the book keeps its own) and `pcb.room.apply` operations
(component placements and copper, addresses `reuse/<block>/<instance>/...`). Sheet and board overlaps are conflicts
and make the plan not applicable. The book merge is order-preserving and idempotent. With an unchanged book the plan
runs `pcb.room.verify`; a passing verify makes the plan `empty`. The ECO compiles with every sheet of the project loaded (the host loads them, also when the project is not open, and
closes again only the sheets it loaded): when one apply adds two child sheets from the same template, Altium's view
of the second sheet stays stale while that sheet is not loaded (no parts, no ports), so a compile against that view
reports "Missing child sheet" for it and the ECO would plan to remove its parts. Each placed part keeps the centre of its source designator text (read
with `pcb.query IsDesignator` at capture); the plan turns these into `pcb.silkscreen.apply` placements (rotated with
the block, never upside down).

`apply` checks both seals and that the target PcbDoc and book are the ones planned against. A changed book is bound
to the project's managed state (`etch sheets plan` state hashes; the stored book must then plan empty) and applied
through `schematic.sheet_book.apply`, followed by the ECO. Then `pcb.room.apply` (backup-first, close/reopen readback,
`allow_replace_owned`; `allow_locked_components` only for parts the plan's ECO created, or with `--allow-locked`),
`pcb.maintenance.run repour-all` and `pcb.room.verify`. The instance's component class is the one Altium's ECO made
for the instance's child sheet (a component class with exactly the instance's parts, the one named like the instance
first): `pcb.room.apply` adds no `BLK_<instance>` class beside it (the ECO comparator would list it as an "Extra
Component Class" in every later ECO), removes the `BLK_<instance>` class an earlier apply made, and moves every room
scoped `InComponentClass('<sheet class>')` that the ECO made for that sheet onto the placed parts (a rectangle around
the parts' own primitives, designator and comment text excluded, plus 0.5 mm). Whether the ECO makes such rooms is the
project's per-sheet class-generation option; etch makes none. `pcb.room.verify` then checks the sheet class (members,
no `BLK_` class beside it) and that each of its rooms encloses the parts. Only an instance without such a class (no
sheet, or class generation off) gets etch's own `BLK_<instance>` class, as before. Every step is one hash-bound native write with its own
verified rollback; when a later step fails, the earlier ones stay applied and a new plan resumes. A project file
changed after the last sheet apply (for example a PcbDoc added) blocks the book with `PLAN_STALE`. The apply never
accepts it: it stops with `REUSE_PROJECT_ACCEPT_REQUIRED` and names the person-only
`schematic.sheet_book.accept` (`project: true`, pages untouched) as the step to take before applying again. `scripts/build_demo_board.py` accepts its own project completion (PcbDoc/PcbLib added after the
sheets), as `etch project complete` does. After the verify, `pcb.silkscreen.apply` puts the new designators where the
source had them (`silk` step); the room plan itself writes no text (Altium repositions it on reopen). Copper joins
from the block to the rest of the board (shared power nets) are not part of the block.

## Read-only document guard

Read-only actions that open or reuse a live document share `ReadOnlyDocumentGuard`
(decision core `ReadOnlyGuardCore` in ProviderData, testable without Altium via
`ProviderDataCli read-only-guard`). Before the read it records the document
modified flag and the on-disk SHA-256; before the result is returned or written
as an artifact it compares both. The flag is **never reset**: if the file bytes
changed, or the flag became set during the call, the action fails `500` with its
`*_MUTATED_*` code and leaves the flag as found, so the change stays visible in
Altium and nothing is saved. Otherwise the result carries `read_only_unchanged`:
`true`, or `"unverified_document_already_modified"` when the document was already
modified before the call (only the file hash is then verified, never claimed clean).
`read_only_unchanged` is observation-only for design-state hashing.
Exception: for the restore actions (`ReadOnlyFlagsCore.RestoreActions`) a flag set
only by Altium's own refresh (connectivity, DRC markers) is cleared when the file
hash and the in-memory design fingerprint are both unchanged; the success reply
then lists the document under top-level `read_only_restored` (an array of paths,
also covering the job-level `resource_actuals.read_only_modified_flags.restored`
documents; absent when nothing was cleared), so a restore is visible, not inferred.
`pcb.readouts.inspect` is a restore action: its board group refreshes connectivity for the unrouted count,
which sets the flag on a board with open connections (RO-BOARD4B).
If the guard cannot hash the file it fails typed before or after the read:
`404 FILE_NOT_FOUND` (file gone) or `409 DOCUMENT_LOCKED` (another process holds
it open or read access is denied; `details.reason`). The flag is not touched.
If a read throws after it dirtied the document, the flag stays set and the
original error is returned; the guard never resets it.
`pcb.import` readback runs the guarded `pcb.inspect`: a flag flip during that
readback now fails the import with `PCB_IMPORT_ROLLED_BACK` (original restored)
instead of passing silently. This fail-closed behaviour is intentional.

| Action | Error code |
| --- | --- |
| `pcb.copper.inspect` | `READ_ONLY_COPPER_INSPECTION_MUTATED_FILE` |
| `pcb.components.inspect`, `pcb.component_primitives.inspect` | `READ_ONLY_COMPONENT_INSPECTION_MUTATED_DOCUMENT` |
| `pcb.jumpers.inspect` | `PCB_JUMPERS_INSPECT_MUTATED_FILE` |
| `pcb.inspect`, `pcb.room.inspect`, `pcb.room.verify`, `pcb.rooms.inspect`, `pcb.connectivity.inspect`, `pcb.component_links.inspect`, `schematic.inspect`, `schematic.unions.inspect`, `schematic.block.inspect`, `schematic.component_links.inspect` | `READ_ONLY_INSPECTION_MUTATED_FILE` |
| `pcb.connectivity.plan`, `pcb.component_links.plan` | `READ_ONLY_INSPECTION_MUTATED_FILE` (target validation only; the hash-bound plan output has no `read_only_unchanged` field) |
| `library.inspect` (SchLib) | `READ_ONLY_INSPECTION_MUTATED_FILE` |
| `render.document` with `highlight` / `pcb_region_nm` / `camera` / `sch_region_mils` | `RENDER_MUTATED_FILE` (verified after the native selection is restored) |
| `schematic.refresh`, `schematic.project.refresh` (per sheet, `null` on an observe-cache hit), `schematic.pin.terminal.hunt` / `.svg.hunt` (per sheet), `altium.selection.validate` (per target) | `READ_ONLY_INSPECTION_MUTATED_FILE` / `SELECTION_READ_MUTATED` |

Every guard mutation error carries `details.read_only_guard: true` (shared marker,
`ReadOnlyGuardCore.IsReadOnlyViolation`). `design.state` never absorbs a read-only
violation into `failed_scopes`: the marker identifies guard failures whatever their
code; legacy hand-rolled checks are matched by a `*_MUTATED*` / `*_MODIFIED_DOCUMENT` code.

`pcb.connectivity.inspect` runs `IPCB_Board.ConnectivelyValidateNets` in memory;
if that ever sets the flag on a clean document the read now fails instead of
hiding it. The successful result has no such error, so the refresh evidence goes
into the error details instead: `details.evidence.connectivity_refresh` carries
`modified_flag_before_refresh`, `modified_flag_after_refresh`,
`on_disk_file_unchanged` and `flag_flipped_by` (`before_refresh`,
`connectivity_refresh`, or `null` = flipped after the refresh). Altium on a 4-layer test board
(clean copy): the refresh leaves the flag clear.

### Netlist editing and object conversion (`pcb.connectivity`, `pcb.convert`)

`merge-nets`: every member of the `from` nets moves to `into`, then the `from` nets are removed. The plan effect
lists `members`: the unique id of each moved primitive, or a geometry key (object type, layer, bounding
rectangle) when it has none. The apply receipt returns this list as `applied[].former_members`. A re-plan with
`former_members` is an empty plan (`already_merged`) once every listed member is on `into`. Without the list,
or when a member is on another net or gone, the re-plan fails with `NET_NOT_FOUND`.

`assign-copper-nets` gives each free island of copper the net of the netted copper it touches (copper touching two
nets is a `conflict` and stays without a net). It assigns tracks, vias and pads. Free shapes (arcs, fills) still
conduct in the flood, but their assignments go to `unsupported_free_shape` (`{id, family, net}`) instead of
`assignments`, and `assigned_count` counts only `assignments`. While `unsupported_free_shape` is not empty the apply
refuses the job with `ASSIGN_COPPER_FREE_SHAPE_UNSUPPORTED` (409, first 16 rows in the details) before it takes a
backup or writes. Give such a shape its net another way, or limit the job with `nets`.

`pcb.convert` names each source by exactly one of `unique_id`, `guid` or `fingerprint`
(`CONVERT_SOURCE_IDENTITY`, `CONVERT_SOURCE_GUID_INVALID`, `CONVERT_SOURCE_FINGERPRINT_INVALID`). On AD26, free
vias have no unique id, and their guid changes on every open (a guid from `pcb.query` no longer resolves on the
next call). The reopen-stable `locator.fingerprint_sha256` is the identity to use for them. Readback after
close/reopen finds created objects by unique id, or by family, layer and geometry within 10 nm (vias lose their
unique id on save). Removed objects are checked by unique id or geometry key. A re-plan after via-to-pad or
outline is an empty plan (`already_applied`). After pad-to-via the new via has lost its derived unique id: pass the
receipt's `created_geometry[].geometry_key` back as the op's `applied_geometry` and the re-plan is `already_applied`
(no key: `PRIMITIVE_NOT_FOUND`; two matches: `PRIMITIVE_ID_AMBIGUOUS`).

Explode: `explode-component` (op fields `kind` plus one source locator) adds a free, board-registered typed copy
(`Internal_Replicate`) of every child primitive and removes the component (`IPCB_Group.FreePrimitives` raised "Dead
primitive" live and stays an internal `explode_route` option only). `explode-polygon` is refused in plan and apply with
501 `CONVERT_EXPLODE_POLYGON_UNSUPPORTED` (`tested_routes`: `free-primitives`, which crashed Altium at close and was
rolled back; `untested_routes`: `free-primitives-unwrapped`, `typed-copy`); the polygon fields below describe the plan
shape kept for a later route. No process
command runs, so no dialog policy starts and any window fails closed. The plan effect lists `freed[]` (`family`,
`layer`, `geometry_key`, `net`) and, for polygons, `pour_style` (hatch style; solid pours free regions, hatched pours
tracks and arcs); `freed_count` sums them. Refused: another object kind (`CONVERT_SOURCE_KIND`), a locked group
(`CONVERT_SOURCE_LOCKED`), a group without children such as an unpoured or shelved polygon (`CONVERT_GROUP_EMPTY`).
Readback after reopen: the group is gone and every freed geometry key is present as a free primitive (a free twin
that existed before does not count; `CONVERT_READBACK_MISMATCH` with `missing`, then rollback). A re-plan after
explode finds no source (`PRIMITIVE_NOT_FOUND`). polygon-to-region and region-to-fill stay
`CONVERT_OPERATION_NOT_PROMOTED`.

Via mask round trip: via-to-pad records the removed via's solder mask in the plan effect and the receipt
(`created_geometry[].via_mask`: `mode` rule|manual|none, `expansion_nm` for manual, `tenting_top`, `tenting_bottom`,
`from_hole_edge`). Pass it back as the pad-to-via op's `via_mask` and the new via gets that mask and tenting
(readback after reopen compares it; invalid: `CONVERT_VIA_MASK_INVALID`). Without `via_mask` the new via uses the
rule expansion. The pad created by via-to-pad keeps Altium's default pad mask (an opening), not the via's tenting.

No-op apply: when every operation changes nothing (`pcb.convert`: all `already_applied`; `pcb.connectivity`:
`assign-copper-nets` with no assignment, `remove-empty-nets` with no empty net), apply returns `status: "unchanged"`,
takes no backup and does not save; `output_sha256` equals `input_sha256`. An apply with an empty operation list
still saves (unchanged behaviour).

### Schematic DWG export (`schematic.export`)

`schematic.export {format: dwg, path, project_path, outjob_path, out_dir, output_medium, variant_name?}` writes a
schematic as AutoCAD DWG through a project OutJob's `AutoCAD dwg/dxf Schematic` output (add it with
`outjob.outputs.apply` kind `mcad`, type `schematic-dxf`). `output_medium` is required: the name of the OutJob's output
container to run (e.g. `Folder Structure`); without it the call is refused 400 `FIELD_REQUIRED` before any job starts. Altium's other route, the SchDwgUtility File > Export filter,
is an interactive save dialog and is not used. Only `dwg` is accepted: the output's DWG/DXF choice has no typed or
settings route, so `dxf` is refused with 400 `SCH_EXPORT_FORMAT_UNSUPPORTED` (`details.reason`). `path` (the `.SchDoc`)
is hashed before and after the run (500 `SCH_EXPORT_MUTATED_FILE` on change). Altium names the file after the output's
source, e.g. `[Project Physical Documents].dwg` (the run's Status Report.Txt names it whole, inner brackets included,
when the action checks that every reported file was written: 422 `REPORTED_OUTPUT_MISSING` otherwise); every fresh `.dwg` under `out_dir` must carry an AutoCAD header (AC10xx,
else 422 `SCH_EXPORT_NOT_DWG`), is read back with the Altium.Dxf parser and is listed with `bytes`, `sha256`,
`acad_version`, `layers` and `model_space_entities`. Documents the OutJob run opens under the project folder or `out_dir`
are declared and closed by the action. The outputer also opens its virtual source document (server `SCH`, name exactly
`[Project Physical Documents]`, no file), which no path lease matches, and leaves the OutJob document open; the action
closes both itself when the run opened them and they are unmodified (exact server + name, exact OutJob path; a modified
one stays for lifecycle reconciliation, which fails closed). Errors: 400 `SCH_EXPORT_FORMAT_UNSUPPORTED`, 400 `SCH_EXPORT_PATH_NOT_SCHDOC`,
409 `SCH_EXPORT_NEEDS_OUTJOB` (no `project_path`/`outjob_path`; `details.route`), 422 `SCH_EXPORT_MISSING`, 422
`SCH_EXPORT_FORMAT_MISMATCH` (the output wrote DXF only), 422 `SCH_EXPORT_NOT_DWG`, 422 `SCH_EXPORT_EMPTY`. The DWG
version is the output's own setting. Not yet proven live.

### Port cross references (`schematic.port_refs.*`)

`schematic.port_refs.inspect {project_path}` lists every port (sheet, name, cross_ref) and returns `sheets_sha256`.
`schematic.port_refs.apply {project_path, mode: add|remove, expected_sheets_sha256}` runs `Sch:CrossReference`
(`Action=AddToProject` / `Action=RemoveFromProject`), saves the sheets Altium marked modified (so no unsaved state is
left) and checks the in-session readback (remove: no port keeps a cross reference; add: every port whose name is on more
than one sheet has one). Refusals: `NATIVE_STATE_STALE` (sheet set changed), `UNSAVED_DOCUMENT_CHANGES` (an open sheet
has unsaved edits), `FOREGROUND_BUSY` inside `PORT_CROSS_REF_ROLLED_BACK` when another instance holds the shared
foreground (retry).

**Port cross references are session-only.** Live on 26.12 with default preferences
(`Schematic.UseAutomaticCrossReferences` = true): after add + save, a fresh job that reloads the sheets from disk reads
every `ISch_Port.CrossRef` empty, and Altium's own render of the reloaded sheet draws no cross reference text. Altium does
not keep them in the saved sheet; they exist only in the session that ran the command. Both actions say so in the result
(`cross_ref_scope: "session"`, apply also `cross_refs_persisted: false` and a `note`). Consequences: `inspect` in a later
job shows none; a repeated add (later job) rewrites the sheets and reports `changed_port_count` = every referenced port;
`remove` in a later job has nothing to remove. etch does not write cross references into the files itself.

### Sheet numbering, title-block parameters, template reference (`schematic.sheets.*`)

`schematic.sheets.inspect {project_path, [order, sheet_order, document_number, parameters, template_path]}` lists every
project sheet (project order) with its document parameters, `template_file_name`, `show_template_graphics` and SHA-256,
plus `sheets_sha256`. With a spec it also returns `plan` (per sheet and parameter: create/update/noop; template:
update/remove/noop) and `converged`. Read-only: hashes are checked before/after and the modified flag is restored.

`schematic.sheets.apply {project_path, expected_sheets_sha256, order?, sheet_order?, document_number?, parameters?, template_path?}`:
- `order`: `project` (project document order), `name` (file name, case-insensitive) or `explicit` (`sheet_order` = every
  sheet file name exactly once). Writes `SheetNumber` = position and `SheetTotal` = sheet count, the result of Number
  Schematic Sheets computed by etch through the API (no dialog).
- `document_number`: pattern for `DocumentNumber`, `{n}` = sheet number (needs `order`).
- `parameters`: shared document parameters (title-block fields such as `Revision`, `Title`) written to every sheet;
  names match case-insensitively; SheetNumber/SheetTotal/DocumentNumber are refused there when the order rule sets them.
- `template_path`: an existing local `.SchDot` inside an allowed root (`""` removes the template).
- `template_mode` (default `reference`): `reference` sets only the file reference (`ISch_Document.TemplateFileName`); the
  drawn template and sheet size stay as they were. `redraw` makes the drawn template follow: set/replace runs Altium's
  `Sch:ChangeCurrentTemplate` (`FileName=..|TemplateSource=Local|Silent=True`, this document only, no dialog), which
  redraws the title block and sheet size, keeps existing parameters and adds the template's new ones
  (`processes[].parameters_added_by_template`); requested `parameters` are written afterwards and win. Removal deletes the
  drawn `ISch_Template` objects through the object API and clears the field (Altium's `Sch:RemoveTemplate` always asks for
  a document scope; it and `Sch:UpdateCurrentTemplate` are refused before invocation by the process policy with
  `DIALOG_BOUND_PROCESS_EXCLUDED`). In redraw mode a sheet converges only when the field and exactly one drawn
  template object match (`template_objects` in inspect). `INVALID_TEMPLATE_MODE`, `TEMPLATE_PATH_REQUIRED`.
- `fault_after` (test-only): `template` or `save` raises `INJECTED_FAULT` after the template step or after the first
  sheet save, to prove the rollback (`SHEETS_ROLLED_BACK`, sheets restored byte-exact from the backups).

Only sheets with a pending change are backed up and saved; then every sheet is closed, reopened and re-planned
(`SHEETS_READBACK_MISMATCH` + byte-exact rollback inside `SHEETS_ROLLED_BACK` if not converged). A converged spec
returns `status: noop`. Refusals: `NATIVE_STATE_STALE`, `UNSAVED_DOCUMENT_CHANGES` (table-tested, not live),
`SHEET_ORDER_MISMATCH`, `SHEET_ORDER_CONFLICT`, `INVALID_SHEET_ORDER`, `NUMBERING_FIELD_CONFLICT`,
`DOCUMENT_NUMBER_NEEDS_ORDER`, `SHEET_TEMPLATE_NOT_FOUND`, `EMPTY_SHEET_SPEC`.

### Mechanical layers and component layer pairs (`pcb.mechanical_layers.inspect`, `pcb.mechanical_layers.apply`)

`inspect` (read-only, hash-guarded) lists the board's mechanical layers (`layer` = native identity `Mechanical N`,
`name`, `enabled`, `kind`) and the component layer pairs (`top`, `bottom`, `kind`); `all: true` also lists unchanged
default layers. The identity comes from the V7 layer id (`0x0102nnnn` = Mechanical n, 1..1024), so a legacy layer
reports its user-visible number (Mechanical 15), not the V6 number (71).

`apply` takes `path`, `expected_sha256` and any of `layers` (`{layer, enabled?, name?, kind?}`), `pairs`
(`{top, bottom, kind?}`) and `remove_pairs` (`{top, bottom}`); a layer is addressed by identity or current name. A
`Mechanical N` that the mechanical iterator does not list (disabled) is resolved through the layer stack (legacy
Mechanical 1..16 by V6 layer, others by `LayerObject_V7`), so it can be enabled, named, given a kind and paired in one
call. A Mechanical N above 16 that the board has never had comes back as a plain layer object that refuses the
mechanical interface: refused with `MECHANICAL_LAYER_NOT_CREATABLE` (add it in the Layer Stack Manager first).
`dry_run: true` returns the plan (`changes: []` when converged); a converged spec applied returns `status: unchanged`.
A Top/Bottom layer kind (for example `mlAssemblyTop`, `mlComponentOutlineBottom`) persists only on a layer that is in a
component layer pair (live, AD26): give the pair in the same call; a kind change to a Top/Bottom kind on a layer that
is not paired after the call is refused at plan time (`MECHANICAL_LAYER_KIND_NEEDS_PAIR`, nothing written). So is a `remove_pairs` entry that leaves a layer with a Top/Bottom kind (kept, or set in the same call) outside
every pair (`cause: remove_pair`): set a kind without a side or pair the layer again in the same call. A layer kind other than
`mlUndefined` lives on one mechanical layer only (live, AD26: a second layer given the same kind comes back
`mlUndefined` after reopen), so a kind change to a kind another layer holds after the call is refused at plan time
(`MECHANICAL_LAYER_KIND_DUPLICATE`, `held_by`). A converged
spec plans `status: "unchanged"` with `change_count: 0`. Setting an assembly kind may rename the layer to Altium's default (`Top Assembly`). Writes use the object API
(`SetState_MechLayerEnabled`, `SetState_LayerName`, `IPCB_MechanicalLayerHelper.SetState_Kind`,
`IPCB_MechanicalLayerPairs.AddPair/RemovePair/SetState_LayerPairKind`) inside PreProcess/PostProcess, then save,
close, reopen and re-plan (`MECHANICAL_LAYERS_READBACK_MISMATCH` + rollback inside `PCB_MECHANICAL_LAYERS_ROLLED_BACK`
if not empty). Refusals: `MECHANICAL_LAYER_NOT_FOUND`, `MECHANICAL_LAYER_NOT_CREATABLE`, `MECHANICAL_LAYER_KIND_NEEDS_PAIR`, `MECHANICAL_LAYER_KIND_DUPLICATE`, `MECHANICAL_LAYER_UNREADABLE`, `MECHANICAL_PAIR_SAME_LAYER`, `MECHANICAL_PAIR_LAYER_IN_OTHER_PAIR`
(remove the other pair first), `MECHANICAL_PAIR_ADD_FAILED`, `MECHANICAL_LAYERS_NOTHING_REQUESTED`. Layer sets (view
configuration) are not part of this action: they are `layer-set` resources of `design.pcb` (pull/plan/apply). A layer
given a `mlAssemblyTop`/`mlAssemblyBottom` kind is what `pcb.assembly_designators.apply` finds when no `layer_top` /
`layer_bottom` is named.

## Project groups (`workspace.project_group.import`, `workspace.project_group.export`)

Both actions work on the live native workspace (`IWSM_Workspace`): no click input, no text writes.

`workspace.project_group.import` `{path}` opens a saved `.DsnWrk` as Altium's current workspace
(`Import_FromFile(path, true)`), then checks `DM_WorkspaceFullPath` equals `path` and returns `members`
(member project paths, sorted). It refuses with 409 `PROJECT_GROUP_UNSAVED_CHANGES` (`unsaved` lists them) when an
open document is modified, the current workspace has no saved file, or its live members differ from its file.
Other codes: 400 `PROJECT_GROUP_PATH_REQUIRED` / `PROJECT_GROUP_EXTENSION_INVALID`, 404 `PROJECT_GROUP_NOT_FOUND`,
422 `PROJECT_GROUP_OPEN_PATH_DRIFT`, 500 `PROJECT_GROUP_MUTATED_FILE` (the file's bytes changed during the open).

`workspace.project_group.export` `{out_path, if_hash?}` writes the current workspace with `Export_ToFile(out_path)`,
reopens it with `Import_FromFile(out_path, true)` (it becomes the current workspace: Save As semantics) and compares
path and members with the state before. `if_hash` is the sha256 of the current workspace file; a mismatch is 409
`PROJECT_GROUP_HASH_STALE`. An existing `out_path` is refused (409 `PROJECT_GROUP_OUT_EXISTS`) unless it is the
current workspace and `if_hash` is given. Readback differences are 422 `PROJECT_GROUP_READBACK_MISMATCH`.

## Backups: retention and cleanup (`work.backups.run`, `etch clean --backups`)

Every native write first copies the documents it changes into `.etch-backups` beside them (mostly
`<file>.<yyyyMMddHHmmssfff>.bak`; constraint migration and annotation swap write a folder). Etch never deletes a
backup on its own after a successful write: it is the undo source for `etch restore-copper --receipt`, receipt
restores and `etch rollback-copper` (checkpoints). Only a verified rollback removes the backup it just restored from
(`RollbackBackupCleanup.AfterRollback`, reply `backup_cleanup`). Per write path (from
`git grep -l 'EtchSidecars.Backups\|AfterRollback' -- '*.cs'`, 45 rows):

| Write path (source) | After a successful write | After a failed write |
| --- | --- | --- |
| `ActiveBomActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `AnnotateTransaction.cs` | kept (undo source) | kept |
| `AnnotationSwapActions.cs` | kept (undo source) | kept |
| `BomActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `ConnectivityActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `HarnessWiringActions.cs` | kept (undo source) | kept |
| `LibraryModelActions.cs` | kept (undo source) | kept |
| `LibraryModelPreview.cs` | kept (undo source) | kept |
| `LibraryMutationActions.cs` | kept (undo source) | kept |
| `LibrarySchemaActions.cs` | kept (undo source) | kept |
| `LibraryStateActions.cs` | kept (undo source) | kept |
| `LibraryTransferActions.cs` | kept (undo source) | kept |
| `LibraryUpdateActions.cs` | kept (undo source) | kept |
| `LogicalConnectivityActions.cs` | kept (undo source) | kept |
| `McadActions.cs` | kept (undo source) | kept |
| `MultiBoardAssemblyActions.cs` | kept (undo source) | kept |
| `OutJobActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbAdvancedActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbBoardConstraintMigration.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbConstraintRuleWrite.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbConstructionActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbCopperApplyActions.cs` | kept (undo source) | kept |
| `PcbDrillActions.cs` | kept (undo source) | kept |
| `PcbEcoActions.cs` | kept (undo source) | kept |
| `PcbExchangeActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbGridActions.cs` | kept (undo source) | kept |
| `PcbRuleActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `PcbRuleSystem.cs` | kept (undo source) | kept |
| `PcbStackupActions.cs` | kept (undo source) | kept |
| `PcbTopologyActions.cs` | kept (undo source) | kept |
| `Program.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `ProjectParameterActions.cs` | kept (undo source) | kept |
| `ReusableBlockActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `RoomActions.cs` | kept (undo source) | kept |
| `SchematicActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `SchematicComponentLinkActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `SchematicCoordRoundActions.cs` | kept (undo source) | kept |
| `SchematicDocumentActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `SchematicPinSwapGroupActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `SchematicUnionActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `SchLibMutationActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `SnippetActions.cs` | kept (undo source) | removed after a verified rollback (`AfterRollback`) |
| `SwapOptimizerActions.cs` | kept (undo source) | kept |
| `VariantActions.cs` | kept (undo source) | kept |

Cleanup is explicit only:

```
etch clean --backups <path> [--keep N] [--protect FILE ...]        # list
etch clean --backups <path> [--keep N] [--protect FILE ...] --yes  # delete
```

(host action `work.backups.run` with `path`, `keep` (default 1, minimum 1), `delete` (default false), `protect`;
restricted mode: user step `clean`). It keeps the newest `keep` `<file>.<17-digit>.bak` per document and lists or
deletes the older ones; folders, other names and links are listed under `other` and never touched. A backup that a
receipt, checkpoint index or journal still names is never deleted, whatever its age: the host reads every `*.json`
in the folder's `.etch-backups`, `.etch-change-sets`, `.etch-library-transactions` and `.etch-staging`, and
`--protect` adds receipts and copper states kept elsewhere (a state also brings its `<state>.checkpoints/index.json`).
Those backups are listed under `kept_referenced` (per document and in total). A sidecar JSON that cannot be read
refuses a delete with `BACKUPS_REFERENCE_SCAN_FAILED`. Other refusals: `BACKUPS_KEEP_INVALID`,
`BACKUPS_TARGET_INSIDE_BACKUPS`, `BACKUPS_TARGET_MISSING`, `BACKUPS_ROOT_LINK`, `BACKUPS_OUTSIDE_ROOT`,
`RELEASE_ROOT_PROTECTED`.

Warning: a deleted backup cannot come back. A receipt or checkpoint that is not beside the design and not passed with
`--protect` (for example a receipt in an `--out-dir` of yours) does not protect its backup; after the cleanup that
`restore-copper` / `rollback-copper` fails with the backup missing (`COPPER_CHECKPOINT_BYTES_MISSING` for a
checkpoint). Run without `--yes` first and read the list.
