# Privacy, logs and where etch keeps its files

## No telemetry

etch sends nothing anywhere except between your own etch client and your own Altium host. There is no
telemetry, no usage statistics, no crash upload, no update check and no licence call. The plugin downloads
nothing, and the client downloads nothing at run time either: everything it needs (the action catalogue,
the host scripts it runs, the selftest library, and `resvg-py` and Pillow for turning captures into PNGs)
is installed with the `etch-for-altium` package up front. `ETCH_NO_DOWNLOAD` is still accepted and has no
effect. Remote mode is off until you turn it on with
`etch setup --allow-remote` (see [SECURITY.md](../SECURITY.md)).

Your design data stays in your files. etch writes receipts, logs and caches as plain files on the two
machines below; you can read, archive or delete them.

## On the Altium host (Windows)

| Path | What |
|---|---|
| `%ProgramData%\Etch\Plugin\server.json` | plugin configuration: listener, allowed roots, token and signing secret files |
| `%ProgramData%\Etch\Plugin\logs\` | plugin logs |
| `%ProgramData%\Etch\Plugin\jobs\`, `transactions\` | job records and transaction journals (used for recovery after a crash) |
| `%ProgramData%\Etch\Plugin\etch-sync\` | save/sync receipts ([IN-ALTIUM-SYNC.md](IN-ALTIUM-SYNC.md)) |
| `%ProgramData%\Etch\Plugin\dialog-incidents\` | records of blocking Altium dialogs etch closed, with screenshots |
| `%ProgramData%\Etch\Plugin\worker\`, `upgrade-gate\`, `eco-reports\`, `lifecycle\` | worker state, upgrade canary results, ECO apply reports, document lifecycle records |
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

## On the client (the machine you run `etch` on)

| Path | What |
|---|---|
| `~/.config/etch/` (Windows: `%APPDATA%\etch\`) | `config.json`; in remote mode also `token`, `hmac-secret` and the pinned host certificate `host-ca.pem`, all owner-only |
| `~/.cache/etch/` (Windows: `%LOCALAPPDATA%\etch\cache\`) | state: job and staging records, snapshots, model-preview renders and receipts (`model/<footprint>/...`) |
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
