# Profiling etch

etch can record where its time goes inside Altium: in the dispatcher, in each action and in the Altium calls it
makes. Profiling is **off by default**. While it is off, each hook costs one flag read. While it is on, the plugin
keeps spans in memory only. Nothing is written to disk, and nothing leaves the machine unless a client reads it.

## Quick start

```sh
etch render Parts.PcbLib --profile          # run one command profiled; the report goes to stderr
etch render Parts.PcbLib --profile-trace render.json   # same, plus a Chrome trace of the plugin and the client

etch profile start                          # profile everything from now on
etch profile start --scope render.library --scope pcb.drc   # only jobs of these actions
etch profile report                         # top spans by self time, per-action breakdown
etch profile trace --out trace.json         # Chrome trace-event JSON
etch profile stop                           # stop recording; the data stays readable
etch profile clear                          # stop and drop everything
```

`--profile` works on any command that talks to the host. If no session is running, it starts one, runs the
command, stops the session and prints the report for the jobs that command submitted. If a session is already
running (for example, one that someone else started), it leaves that session running and reports only this
command's jobs. If the host cannot be reached, the command runs without profiling and prints a note.

`etch profile status` prints the first two lines of the report. Add `--json` to any `etch profile` command for the
raw JSON. `--top N` sets how many rows to show, and `--job ID` (repeatable) limits the report or trace to those
jobs.

## Remote profiling

Profiling uses the same authenticated HTTP API as every other client. From another machine, use the usual remote
setup (`etch --remote ...`, TLS, signed requests). The profile routes appear in the access log and in the panel's
"Connected clients" table like any other request. Starting, stopping and clearing are signed changing routes.
Reading is a plain authenticated GET. The etch pause never refuses them, because profiling is not a design write.

| Route | What it does |
|---|---|
| `POST /v1/profile/start` | Starts a session and clears the previous one. Body: `{"scope": "all" \| ["action", ...], "max_events": 1000..2000000, "include_details": false}` |
| `POST /v1/profile/stop` | Stops recording. Events and aggregates stay readable. |
| `GET /v1/profile?top=1..500&job=id,id` | Returns the status and the aggregate table. |
| `GET /v1/profile/trace?job=id,id` | Returns Chrome trace-event JSON of the retained events. |
| `DELETE /v1/profile` | Stops recording and drops every event and aggregate. |

MCP: `etch_profile` is read-only (status/report). `etch_profile_control` (start/stop/clear) needs full MCP access.
In restricted mode it is the user's step, and in read-only mode it is hidden.

The panel's Status section shows `Profiling on: N events` while a session records.

## What is recorded

- **Jobs.** For each job there is a `job.queue_wait` span: the time from accepted until the Altium main thread
  picked the job up. This includes the dispatcher's wait for Altium to be idle. There is no separate UI-thread
  hop: the job then runs on the main thread. Next comes a `job` span (the detail is the action name) with one
  child per dispatcher stage: `job.messages_before`, `job.preflight` (pause, compatibility, document lease and
  lifecycle census), `job.writer_lease`, `job.action` (the action itself), `job.lifecycle_finish`,
  `job.messages_after` and `job.finalize` (leases released). The job span carries the GC collections
  (`gc0`, `gc1`, `gc2`) and the allocated bytes during the job (`alloc_bytes`; this counts every thread).
  The rest of a job runs on the background completion lane, while the main thread already starts the next job:
  `job.complete` (terminal journal, event, access-log row) with `job.serialize` (result JSON and the result file
  of a large result) inside it.
- **Speed features.** `dispatch.visit` is one visit of the main thread (the jobs it ran nest inside; the
  `dispatch.visit_jobs` counter counts them); `dispatch.coalesce_join` (and the `dispatch.coalesced` counter) marks
  a read that joined an identical queued read; `render.write_flush` is the wait for background render writes at
  the end of a job (the detail is the number still pending); `quiet.enter` / `quiet.exit` (detail `process` or
  `messages`) bracket quiet batch writes; `warmup.start_server` (detail the engine) is one engine of the engine
  warm-up after Altium start.
- **Shared choke points.** These are recorded for every action that uses them: Altium process calls
  (`altium.process`, with the process name, plus an `altium_process_calls` counter that rolls up into every
  enclosing span), document open/show/close, view setup, screen capture, PNG encode, UI pumping and idle waits,
  atomic file writes, artifact upload and download, and each HTTP request (`http.request`, with the route
  template).
- **Hot actions.** Library render: per PcbLib/SchLib, per component and capture stage. Model preview, PcbDoc and
  SchDoc render, library inspect, DRC, `bulk.execute` (one span per operation), `change_set.plan/apply` and
  `outjob.run`.
- **Long jobs.**
  - Library to IR (`library.refresh`, `library.import`, the observe step of plan and apply): `library.observe`
    with `.hash`, `.setup`, `.models` (3D model pass), `.inspect_codec` (one `library.codec.pcb_component` or
    `library.codec.sch_component` per component, after `library.codec.open`), `.spec`, `.shard_write`,
    `.bundle_write` (the detail is the component count) and `.release` (the counter
    `library.observe.collect_skipped` marks a release that skipped the second forced collections). The counter `library.observe_cache_hit`
    marks a reused observation.
  - IR to library (`library.state.apply`, `library.converge`): `library.apply` with one child per stage
    (`library.apply.read_desired`, `.observe`, `.plan`, `.journal_prepare`, `.close_backup_stage`,
    `.prepare_operations`, `.native_mutation`, `.readback`, `.verify_close_publish`, `.publish_observed_cache`,
    `.second_plan`, `.receipt_state`, `.final_hash`, and `.rollback` after an error). Inside them:
    `library.plan.create`, `library.canonical_hash`, `library.mutation` (PcbLib) or `library.mutation.schlib`
    with `.capture_seeds`, `.operation` (one per component), `.save`, `.batch_release` (releasing and reloading the
    PcbLib between batches, with `.collect`, `.destroy` and `.reload`; the counter
    `library.mutation.batch_collect_skipped` counts batches that skipped the collections after the release),
    `.readback` and `.census`, and
    `library.readback` (the detail is the change count) with `.models` and `.component`.
  - `library.package.compile`: `package.source_hash`, `package.dm_compile`, `package.verify`.
  - `outjob.run`: `outjob.fingerprint_before`, `outjob.compile`, `outjob.fingerprint_project`, one
    `outjob.generate_output` per generator (or `outjob.generate_medium` for a PDF/print container) and
    `outjob.collect`. `release.run` adds `release.validate`, `release.generate` and `release.ledger`.
  - Project compile: `project.compile` with `project.dm_compile`, `project.compile.census` and
    `project.compile.diagnostics`. `design.check`: `design_check` with one child per stage
    (`design_check.project_compile_snapshot`, `.pcb_inspection`, `.eco_sync`, `.pcb_drc`,
    `.cross_document_validation`, `.messages_collection`, `.report_assembly`).
  - ECO: `eco.apply`, `eco.compare` (detail `compile` or `compiled`), `eco.build_plan`, `eco.backup`,
    `eco.execute` (the detail is the number of selected differences), `eco.save`, `eco.post_compile`.
  - PCB: `pcb.board_walk` (each whole-board object walk; the counter `pcb.board_walk_shared` counts walks a shared
    read took from the job's cache instead), `pcb.snapshot` with `.layers`, `.rules`,
    `.stack_profiles`, `.bounds` and `.outline`, `readonly_guard.hash` and `readonly_guard.to_node` (the
    read-only proof of every PCB read), `pcb.repour_all`, `design_pcb.apply` with `design_pcb.save_reopen` and
    `design_pcb.readback_pull`, and `design_pcb.pull`. MCAD: `mcad.inspect`, `mcad.apply`, `mcad.export_step`
    with `mcad.step_generate` and `mcad.step_hash`.
  - Draftsman: `draftsman.pull`, `draftsman.capture`.
  - `library.initialize` with `.clear`, `.reopen` and `.readback`. `design_pcb.pull` with `.snapshot`, `.project`,
    `.build_bundle` and `.verify_bundle`. `pcb.connectivity.inspect`: `connectivity.components`, `.refresh`,
    `.copper_stats`, `.nets`, `.classes` and `.assignments`. `pcb.copper.inspect`: `copper.objects`. The counters
    `bounds.visited`, `bounds.counted` and `bounds.rect_us` on `pcb.snapshot.bounds` give the objects walked, the
    objects inside the content bounds and the microseconds spent in Altium's BoundingRectangle.
  - `pcb.maintenance` with `.open`, `.select` and `.restore_selection` (gloss only), `pcb.repour_all` or `.command`, `.do_events`, `.save`, `.close` and `.reopen`.
    `schematic.project.refresh`: `schematic.observe_sheet` (with `schematic.observe_native` and
    `schematic.observe_write` on a cache miss), `schematic.close_sheet` and `schematic.captures` (the detail is the
    sheet count).
- **DRC.** Inside `pcb.drc`: `drc.open` (finding or opening the board), `drc.hash` (the PcbDoc and report
  hashes), `drc.polygon_preflight`, `drc.clear_violations`, `drc.collision` (the separate Component Clearance pass,
  with `drc.collision.configure`, `drc.collision.run`, `drc.collision.readback` and `drc.collision.restore`),
  `drc.main` (Altium's batch DRC), `drc.readback` (the violation objects, their stable order and their details) and
  `drc.collision.from_main_pass` when the main pass already covered the Component Clearance rules. The
  `drc.collision_fallback` counter counts runs where it did not and the separate pass ran after all.
- **Messages panel.** The counters `messages.capture_reused`, `messages.capture_appended` and
  `messages.capture_full` count how each Messages read at a job boundary was done (`job.messages_before` and
  `job.messages_after` hold the time). `messages.delta_unchanged` counts jobs whose panel was provably unchanged,
  so the row-by-row comparison was skipped.
- **Library render and model preview detail.** Each frame splits into `frame.alloc_clear` (taking a pooled bitmap
  and clearing it), `frame.render_to_dc` (Altium's RenderToDC) and `frame.copy_hash` (one copy of the pixels and the
  equality checksum). Around a PcbLib render: `pcblib.open` (open, focus, wait for the editor), `pcblib.hash`,
  `render.display_scope_setup` / `render.display_scope_restore`, `render.viewport_setup` / `render.viewport_restore`,
  `pcblib.selection_remember` / `pcblib.selection_restore`, `render.screen_thaw` and `job.report_activity` (each
  progress report). Per footprint: `pcblib.select_footprint` with one `pcblib.select` per Altium call (detail
  `get_component`, `set_current`, `set_board` or `refresh_view`), `pcblib.clear_active`, `pcblib.view_update`,
  `render.fit2d_bounds`, `render.fit2d` (the 2D pixel fit; the phase counters `fit.optimistic`, `fit.underfill`
  and `fit.fallback` tell which way it went), `render.margin_check` and `render.fit_scan`. The model preview adds `render.pcblib_states`,
  `model.copy_library`, `model.inspect_component` (counter `inspect.reused` when the CLI's inspect was reused),
  `model.open_live`, `model.live_set`, `model.live_probe`, `model.live_apply` and `model.close`. Showing a document
  splits into `document.open_show_or_hide`, `document.set_shown`, `document.foreground` and `document.end_load`.
  The phase counter `capture.seeded` counts captures that started from the fit's last frame. Library renders encode
  their PNGs off Altium's UI thread. That thread runs outside the job, so its `image.encode_png_lane` spans do not
  show in a job's report or trace. The job shows `image.encode_join` where it waited for an encode (at the end of
  the batch), and `image.encode_png` only where the UI thread still encodes: cold verification, the batch's first
  PNG (encoded both ways and compared) and other renders.
- **Phases.** The existing per-action phase timers (`JobPhases.Mark`, for example `render2d.fit`) and the progress
  steps (`JobProgress.Phase`, recorded as numbered `progress.step` segments) go on a separate "phases" track per
  thread. They never change a span's self time.
- **Client.** With `--profile`, the client records its own spans: `client.http` (each request round trip, with
  byte counts), `client.download`, `client.upload` and `client.wait_job` (polling). `--profile-trace` merges
  them into the trace as a second process, "etch client". The report compares the server's job time with the
  client's wall time. The difference is the network, the queueing outside jobs and the client's own work.

Storage: a ring of the newest events (200,000 by default, 1,000 to 2,000,000) plus running aggregates per span
name and per action: count, total, self time, p50/p95 (from up to 2,048 samples per name) and max. The aggregates
cover every span, even after the ring has dropped old events. A `--job` report is computed from the retained
events, so `events.dropped` tells you whether part of it is missing.

## Reading a trace

Open the JSON in <https://ui.perfetto.dev> (drag the file in) or <https://www.speedscope.app>. Timestamps are
Unix microseconds, so the plugin track (pid 1) and the client track (pid 2) line up. Across machines, they line
up only as well as the two clocks agree. The Altium main thread carries the job spans. The HTTP threads carry
`http.request` and artifact spans. Each span's `args` hold its job id, action, self time (`self_us`) and
counters.

In `etch profile report`, sort by **self time** to find where the time really goes. A span's self time is its
duration minus that of its child spans.

## Overhead

The profiler measures its own cost at each start: `overhead.ns_per_span` (one empty begin/end pair, about
0.2-1 µs) times the recorded spans gives `overhead.estimated_ms` and `estimated_pct_of_wall` in every report. While
off, a hook is one flag read. The test tool checks that this costs under 50 ns and allocates nothing (measured
about 3 ns).

## Privacy

Span names are fixed strings in etch's code. Details are dropped unless the session started with
`include_details` (`etch profile start --details`). Even then, a detail is only an enumerated word (a view, an
Altium process name, an action name, a route template), a number, or a hashed path tag such as `.pcbdoc#1a2b3c4d`
(the extension plus 8 hex digits of SHA-256 over the lower-cased path). It is never a component, net, parameter or
file name. Progress labels are never recorded. `tests/test_etch_profile.py` checks every call site. See
[PRIVACY-AND-LOGS.md](PRIVACY-AND-LOGS.md).

## Adding spans

In plugin or worker code:

```csharp
using var profSpan = Prof.Span("render.capture");          // a literal name
using var profSpan = Prof.Span("altium.process", process); // an enumerated word
using var profSpan = Prof.SpanN("render.batch", count);    // a number
using var profSpan = Prof.SpanPath("document.open", path); // a hashed path tag
Prof.Count("altium_process_calls");                        // a counter on the innermost span
```

The worker runs in its own load context, so it binds to the host's profiler through BCL-only delegates in
AppDomain data (`Etch.Profiler.v1`). Its spans nest in the host's job spans on the main thread.
