# Saving in Altium: sync, the etch panel and the Sync button

You can keep editing in Altium while etch works with the same files. The plugin notices when you save,
keeps a per-document freshness state, and gives you the etch panel and a **Sync to etch** command to
export the current state for etch on demand.

## What a save does

**Short answer: with export-on-save on (the default), a save in Altium starts the same background
export that Sync to etch runs, for libraries and designs. With it off, a save only marks the document
stale.**

When export-on-save is on:

- each save schedules one background export after a short pause (0.75 s); several saves in a row give
  one export, not one per save;
- the export waits while etch is running or has queued a job (that job may hold the document), while
  etch is writing, and while you are still typing or clicking (up to 10 s of continuous input), so it
  never fights a job or interrupts you;
- it only reads: it never saves or changes a document; files etch wrote itself never trigger it
  (`self-write-suppressed`);
- failures show as `failed` with the error in the panel and in `etch status`; no dialog appears;
- if you edit the document again before its export starts, the export is skipped and the document shows
  `stale` with the reason (it no longer matches the saved file); the next save exports it;
- while it waits, `etch status` shows why (`debounce`, `job running or queued`,
  `self-write in progress`, `operator typing`, `previous pull of this document running`).

Libraries open in Altium are exported in place: an open, saved `.PcbLib` or `.SchLib` is read from the
open document (right after a save it equals the file) and stays open. If an open library cannot be read
that way (for example it is open under a different path spelling), it shows `stale` with the reason
instead of being closed.

The export reads the document through Altium's object model, which runs on Altium's main thread; that
is why it waits for a pause instead of starting in the middle of your work.

When export-on-save is off, nothing is regenerated on save: the export runs when you press **Sync to
etch** or when an etch command next reads the document (`etch pull`, `etch apply`, a plan), which sees
the new file hash and re-reads it then.

### Switching export-on-save on or off

- In Altium: the **Export on save** checkbox at the top of the etch panel. It takes effect with
  the next save; no restart.
- On the host: the `exportOnSave` key in the instance's `server.json`
  (`%ProgramData%\Etch\Plugin\server.json`, or `instances\<id>\server.json` for a named instance).
  `true` or absent = on, `false` = off. The plugin re-reads it when the file changes. The checkbox
  writes this key and leaves every other key as it was.
- `etch status` shows the setting (`export_on_save.enabled`, `.source`, `.waiting_reason`) and
  `etch doctor` has an `export-on-save` row; it warns when the key is not a JSON boolean (the plugin then
  uses the default, on).

Documents the plugin tracks, when they are inside the plugin's `allowedRoots` (`server.json`):

| Kind | Files | What Sync exports |
|---|---|---|
| Libraries | `.SchLib`, `.PcbLib` | library bundle (the same format `etch pull` gives you) |
| Schematic | `.SchDoc` | schematic bundle |
| PCB | `.PcbDoc` | PCB IR and native snapshot |
| Project | `.PrjPcb` | compiled project snapshot |
| Draftsman | `.PcbDwf` | Draftsman IR |
| Workspace | `.DsnWrk` | workspace bundle |

Exports land next to the document in `<name>.assets/.provider-cache/observed/`.

How a save is detected:

- **Altium's save notification** is the primary source. `etch doctor` shows it as
  `notifications: subscribed; N received, N save(s) routed`.
- **A light poll on Altium's idle loop** is the backstop (every few seconds): it catches a project file
  written outside Altium, or every save when the notification subscription is not available.
- Saving the same bytes again is ignored, and so are files etch itself just wrote.

## The etch panel

The documents list lives in Altium's docked **etch** panel (View ▸ Panels ▸ etch), together with the
status, the pause switch and the access log: see [ETCH-PANEL.md](ETCH-PANEL.md). The **etch status**
command (`ShowEtchStatus`) opens and focuses that panel; on an Altium that cannot host the panel it opens
the small floating window instead. The plugin does not add a menu
entry (Altium refused the plugin's menu resources at startup), so add the commands once by hand:

1. Right-click any menu bar in an editor (PCB, schematic or library) and choose **Customize...**.
2. In **Categories** pick **[All]** and type `etch` in the command filter: you see **etch status**
   (`ShowEtchStatus`) and **Sync to etch** (`SyncToEtch`).
3. Drag each one into a menu (for example **Tools**) or assign a shortcut key, then close the dialog.
   Repeat per editor type if you want them in every editor. The **Documents** tab refreshes every second
   while the panel is visible:

- an **Export on save** checkbox (see above);
- **Sync to etch** exports the selected row (double-click a row does the same), or the focused document
  when no row is selected;
- one line per tracked document: file name, state and what triggered it
  (`save-notification`, `save-edge`, `file-save-edge`, `command`);
- the latest error, the reason a save did not export, or the path of the latest sync receipt;
- a **Sync to etch** button.

States: `idle` (nothing happened yet), `stale` (saved since the last export), `queued` (a save or
Sync is waiting for its export), `running`,
`fresh` (export matches the saved file), `failed` (see the receipt), `self-write-suppressed` (the save
was etch's own write, so nothing is queued).

## Sync to etch

The **Sync to etch** command (in the menu and on the panel) exports the focused document, or the focused
project, right away in the background. Repeated presses for the same file contents collapse into one
job. Save first and press it at a stopping point: the export reads the saved file through Altium.

From a terminal, `etch status` shows the same table (state, kind, path, last update, job id, error)
plus the export-on-save setting, and an
HTTP client can trigger a sync with `POST /v1/etch/sync` (optionally `?path=...`).

## When something goes wrong

Sync never shows a dialog. Failures are written as JSON receipts to the plugin's `etch-sync` folder
(`%ProgramData%\Etch\Plugin\etch-sync\`, or the instance folder for a named instance); the panel shows
the latest error. `etch doctor` reports whether notifications are subscribed and whether
export-on-save is on.
