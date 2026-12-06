# Privacy, logs and where etch keeps its files

## No telemetry

etch sends nothing anywhere except between your own etch client and your own Altium host, plus the update
check described below. There is no telemetry, no usage statistics, no crash upload and no licence call. The
plugin downloads nothing, and apart from an update you agreed to install, the client downloads nothing at run
time either: everything it needs (the action catalogue,
the host scripts it runs, the selftest library, and `resvg-py` and Pillow for turning captures into PNGs)
is installed with the `etch-for-altium` package up front. `ETCH_NO_DOWNLOAD` is still accepted and has no
effect. Remote mode is off until you turn it on with
`etch setup --allow-remote` (see [SECURITY.md](../SECURITY.md)).

## Update check (Windows installer only)

An etch installed with the Windows installer checks for a newer release once a day, unless you unticked
*Check for etch updates automatically* or ran `etch update auto off` ([INSTALL.md](INSTALL.md#automatic-updates)).
The check, and `etch update check` on any install, is one HTTPS GET request to `api.github.com` for the list of
releases of xuio/etch-for-altium. It sends nothing but the request itself: no account, token, cookie, design
data or machine identifier, only the usual headers (a `User-Agent` of `etch/<version>`). GitHub sees your IP
address and the time, as for any visit. Only when you choose *Install Update* does etch download the installer
and its `.sig` from GitHub's release download hosts. A pip install never checks by itself.

It stores, per user, in `%LOCALAPPDATA%\etch\cache\update\` (`~/.cache/etch/update/` on macOS and Linux):
`state.json` (on/off, time of the last check, newest version seen, a skipped version, the "remind me later"
time, the last error), `last-install.log` and `last-install.json` (the last installer run) and, only during an
install, the downloaded installer in `downloads\`. Uninstalling etch deletes these files of the account that
uninstalls and the update tasks of every account.

Your design data stays in your files. etch writes receipts, logs and caches as plain files on the two
machines below; you can read, archive or delete them.

## On the Altium host (Windows)

| Path | What |
|---|---|
| `%ProgramData%\Etch\Plugin\server.json` | plugin configuration: listener, allowed roots, token and signing secret files |
| `%ProgramData%\Etch\Plugin\logs\` | plugin logs |
| `%ProgramData%\Etch\Plugin\engine-warm-up.txt` | when the engine warm-up after Altium start ran, and per engine (PCB, schematic, 3D) whether it started and how long it took; no design data |
| `%ProgramData%\Etch\Plugin\logs\access\` | access log: one JSONL file per UTC day (newest 30 files, at most 30 days); per row time, client kind and label, the client's IP address (kept in this local file only, never sent anywhere), MCP access mode, action, read/change, file paths, result code and duration. Never a token, other parameter values or document contents ([ETCH-PANEL.md](ETCH-PANEL.md)) |
| `%ProgramData%\Etch\Plugin\etch-pause.json` | the etch panel's "Pause changes by agents" switch (on/off, when, and how: mouse, keyboard or code) |
| `%ProgramData%\Etch\Plugin\etch-panel-placement.json` | records that the etch panel opened once by itself on the first Altium start (when, outcome) and whether its docking hint ended (docked or dismissed) |
| `%ProgramData%\Etch\Plugin\jobs\`, `transactions\` | job records and transaction journals (used for recovery after a crash) |
| `%ProgramData%\Etch\Plugin\etch-sync\` | save/sync receipts ([IN-ALTIUM-SYNC.md](IN-ALTIUM-SYNC.md)) |
| `%ProgramData%\Etch\Plugin\dialog-incidents\` | records of blocking Altium dialogs etch closed, with screenshots |
| `%ProgramData%\Etch\Plugin\worker\`, `upgrade-gate\`, `eco-reports\`, `lifecycle\` | worker state, upgrade canary results, ECO apply reports, document lifecycle records |
| `%ProgramData%\Etch\Plugin\upgrade-gate\altium-qualification.json` | which action families may write on which Altium build, and who qualified them: the self test, the maintainer list, or your account name and reason for `etch upgrade qualify --manual` ([INSTALL.md](INSTALL.md#after-an-altium-update)); `altium-notice-shown.json` beside it remembers the new-Altium notices already shown |
| `%ProgramData%\Etch\Plugin\message-artifacts\` | captured Altium Messages panel output; can contain design data (net, part and file names) |
| `%ProgramData%\Etch\Plugin\document-locks\` | document leases while a job holds a file |
| `%ProgramData%\Etch\Plugin\action-dialog-expectations\`, `ipc-batch-dialog-expectations\` | which Altium dialogs an action expects (dialog guard) |
| `%ProgramData%\Etch\Plugin\instances\<id>\watchdog\`, `C:\Etch\evidence\managed-watchdog\` | watchdog records of the plugin's health checks |
| `%ProgramData%\Etch\Plugin\instances\<id>\` | the same layout for a named instance |
| `C:\Etch\work\` | working copies of files sent from a client (one slot per repository path) |
| `C:\Etch\work\_export\`, `_eco-reports\`, `_render\` | etch scratch output: the last `etch export` design state per project (contains the full design data), ECO preview reports, renders of host-path targets |
| `C:\Etch\evidence\` | watchdog and native evidence records |
| `<document>.assets\` next to a library or design | 3D model assets and the sync export cache (`.provider-cache\`) |

`etch clean [--older-than DAYS] [--yes]` lists and removes stale work slots, including job result
folders under `_results\` older than DAYS (default 14); slots with unpulled host edits or open documents
are kept. Dialog screenshots can show whatever was on the Altium screen at the
time; delete `dialog-incidents\` if that matters to you.

**Profiler (off by default, [PROFILING.md](PROFILING.md)).** While a session runs, the plugin keeps timing spans
in memory only. Nothing is written to disk, and everything is dropped by `etch profile clear` or when Altium
exits. Span names are fixed strings in etch's code. Details are kept only with `--details`, and even then they are
enumerated words, numbers or hashed path tags (`.pcbdoc#1a2b3c4d`), never component, net, parameter or file
names. A trace you export with `etch profile trace` holds the same data plus job ids and action names.

## On the client (the machine you run `etch` on)

| Path | What |
|---|---|
| `~/.config/etch/` (Windows: `%APPDATA%\etch\`) | `config.json`; in remote mode also `token`, `hmac-secret` and the pinned host certificate `host-ca.pem`, all owner-only |
| `~/.cache/etch/` (Windows: `%LOCALAPPDATA%\etch\cache\`) | state: job and staging records, snapshots, model-preview renders and receipts (`model/<footprint>/...`), self-test receipts and, in remote mode, a copy of the qualification records (`upgrade/`) |
| `.../etch/cache/update/` (see above) | update check state, the last installer run (Windows installer installs) and the newest verified maintainer list of known-good Altium builds (`altium-compat/`) |
| `./etch-render/`, `./etch-ipc/`, `./etch-outputs/` | renders, generated footprint libraries and output packages, in the folder you ran etch from |

The client paths can be moved with an `ETCH_*` environment variable or a config key ([STANDALONE.md](STANDALONE.md)).
In local mode the token stays in the plugin's `server.json`; the client config holds no secret.

The MCP entry that `etch mcp install` writes into your LLM client's configuration contains the path to
your Python and etch, but no token or secret. What the LLM client itself does with tool results (for
example, sending them to its model provider) is governed by that client, not by etch.

Over MCP, etch reads and writes local files only inside the folder the MCP server runs in, the plugin's
`allowedRoots` (local mode) and the folders in `ETCH_MCP_ROOTS`. An agent cannot use etch to read, say,
`~/.ssh` or the plugin's `server.json` and send it to the host, and the read-only tools write no file
([SECURITY.md](../SECURITY.md#agents-and-mcp)).

The client sends the token only to the plugin itself: requests to `127.0.0.1` never go through a proxy
(`HTTP_PROXY` and the Windows system proxy are ignored), and over plain `http` the plugin first proves that
it holds the token without the client sending it. Neither the token nor the proof is written to a log.
