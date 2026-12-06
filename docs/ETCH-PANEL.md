# The etch panel in Altium

etch adds a panel named **etch** to Altium, next to Properties, Messages and the others. The first time
Altium starts with etch installed, the panel opens once by itself, as a floating window (Altium opens every
panel it has not placed before that way), without taking the focus from your document. Dock it anywhere you
like (drag it by its title or tab), pin it, or leave it floating.

etch never opens, moves or docks the panel again after that first time: Altium keeps the spot you chose
when it exits normally (**File ▸ Exit** or closing the window). If Altium is killed or crashes, the layout
of that session is lost and the panel comes back where it was at the last normal exit. A small
`etch-panel-placement.json` in the plugin folder records the first open; delete it to get the first open
once more.

Open it any time from **View ▸ Panels ▸ etch** or the **Panels** button at the bottom right. The
**etch status** command (`ShowEtchStatus`, see [IN-ALTIUM-SYNC.md](IN-ALTIUM-SYNC.md)) opens and focuses it.

The panel follows Altium's light or dark theme: colours come from Altium's active UI theme and change with
it, in Altium's panel font. Like Properties, it is made of sections with a small caret: click a section
header to collapse or expand it. Small coloured dots show state (green ok, amber needs attention, red
error, grey idle).

If this Altium cannot host the panel, the plugin still runs and the command opens the small floating
etch window with the same content.

## What it shows

**Running (top, only while a job runs or waits).** One row per job: the action, the client (`cli`, `mcp`,
`panel`, with its label, and `local` or `remote`), a flat progress bar in the theme's accent colour, what the job
is doing now ("Reading footprints", "Rendering R12 top"), "123 / 456", the elapsed time and the estimate
("about 2 min left"). Steps without a count (opening, compiling, capturing) show a moving bar; a count without a
known total shows "123 done" and no estimate. The estimate comes from a smoothed rate and appears once there are
at least 3 samples over 2 s; when the count stops moving for much longer than the rate predicts, the row says
"waiting" instead of guessing. Queued jobs show "queued (n ahead)" (the first three; the header counts all of them). When a job ends its row fades out (about
1.5 s) and the job appears in the access log. The section refreshes once a second while the panel is visible
and costs nothing while it is hidden; during a long action, which holds Altium's UI thread, it is repainted
directly at most 4 times a second. The same numbers are in `GET /v1/jobs/{id}` (`progress`), the CLI and MCP.

**Status (top section).** etch version, Altium version, plugin and worker state with the engine warm-up after
Altium start ("Warm-up: engines ready (2.1 s)", "waits for Altium to be idle", or "off"), and the MCP access mode
(`full`, `restricted` or `read-only`) as the MCP server reported it with its last request. Below that the
Altium compatibility summary: "API surface compatible for N/M actions, K hidden" (a static check of names and types, not of behaviour) (click it to list the hidden actions) and
the write qualification per family (`maintainer`, `selftest`, `manual`, `unqualified`). The one-time
new-Altium-version line shows here too. When a family is unqualified, the panel lists the commands to run,
each with a **Copy** button:

```sh
etch upgrade check
etch upgrade qualify --manual --all --reason "..."
etch update check
```

The panel never runs these itself.

**Connected clients (under Status).** Who has talked to this Altium recently. HTTP has no open connections,
so a client counts as connected while it sent a request in the last 5 minutes; it then shows as idle for 30
more minutes and drops off. One row per address and client: `local` (this machine, by loopback or one of its own addresses) or `remote` (any other address, with an amber dot (the theme's warning colour) and its host name when the network can name it quickly), the address, the client
kind (`cli`, `mcp` with its access mode, or `other`) and label, the last request time, the number of
requests, and whether it changed anything. Remote clients are listed first. A request with a missing or
wrong token, or from an address server.json does not allow, gets its own red `refused` row per address, so you can see someone knocking. The section
header counts them, for example "2 clients (1 remote)" (in amber while a remote client is active), and while a remote client is active the Status
header says so too, so it shows even with the sections collapsed. The table lives in memory only.

**Agent access: Pause changes by agents.** A checkbox. While it is on (the section header shows "paused"):

- every job that changes something is refused with HTTP 409 `ETCH_PAUSED` and the hint
  "etch changes are paused by the user in Altium's etch panel; reads still work";
- self-test jobs (`etch upgrade check`) are refused too;
- changing routes (file upload, qualification records, self-test cleanup, dialog dismiss, sync and
  user-save requests) are refused the same way;
- reads keep working, and a job that is already running finishes; queued changes are refused when their
  turn comes;
- `etch doctor` shows one `pause` line, `GET /v1/health` reports `etch_pause`, and `etch` and the MCP
  tools show the hint on refused jobs.

Every change records how it was made (`mouse`, `keyboard` or `code`) in `etch-pause.json` (`changed_via`)
and as an access-log row (client `panel`, action `panel.pause.on` / `panel.pause.off`).

Only the panel can turn the pause off. There is no HTTP, MCP or CLI route for it, so an agent cannot unpause
itself. The setting survives Altium restarts (`etch-pause.json` in the plugin folder). If that file is
damaged, etch treats it as paused until you untick the box.

**Documents.** The same as the old status window: one line per tracked document with a state dot
(fresh, stale/queued/running, failed), the **Export on save** checkbox and **Sync to etch** (double-click a
row does the same). The section header counts the fresh documents. See
[IN-ALTIUM-SYNC.md](IN-ALTIUM-SYNC.md).

**Access log.** The newest 500 requests, newest first, live: time, client (`cli`, `mcp` or `other`, with
its label if it sent one; `panel` for the pause switch), action, `read` or `change`, target files (file names; hover for the full
paths), result with a state dot (`ok` or the error code) and duration. Above the list: a **Search** box
(every word must appear in the client, action, kind, result or target paths), the **All / Changes /
Errors** filter, and **Open log folder** (folder icon). Select a row to see it as JSON in a details box
under the list, with a **Copy row details** button (copy icon); deselect it or press Esc and the box goes
away, so the list gets the space. In a narrow panel the less important columns (Kind, ms, Targets, Client,
in that order) are dropped rather than cut to a stub; their values stay in the tooltip and the details.

The panel refreshes at most once a second, and only while it is visible.

## The access log

The plugin writes one row for every job that ran or was refused, every changing request, and every refused
request (wrong token, 409s and so on). Rows go to `logs\access\access-YYYYMMDD.jsonl` (one file per UTC day,
the newest 30 files, at most 30 days). A row holds the action name and file paths only: never the token,
never other parameter values, never document contents. Each row also holds the client's IP address
(`remote`), so remote access can be checked later; addresses stay in this local log and are never sent
anywhere. See [PRIVACY-AND-LOGS.md](PRIVACY-AND-LOGS.md).

Read it from a client with `etch log [--limit N] [--since TIME] [--json]` or `GET /v1/access-log`
([MANAGED-API.md](MANAGED-API.md)). Nothing writes or clears it over HTTP.

Clients name themselves with the `X-Etch-Client` header: `etch` sends `cli`, `etch-mcp` sends
`mcp; mode=<access mode>`. Set `ETCH_CLIENT_LABEL` to add a label (letters, digits and ` ._:/@+-`, up to 64
characters), for example the name of an agent.
