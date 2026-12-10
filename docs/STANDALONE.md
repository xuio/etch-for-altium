# Configuration and remote setup

etch carries no host, user or repository-layout defaults. Everything site-specific comes from,
in this order: an `ETCH_*` env var, `~/.config/etch/config.json` (`$ETCH_CONFIG`), then an
optional site file. Missing values fail with a message naming the env var / config key.
On Windows the config folder is `%APPDATA%\etch` unless `~/.config/etch` already exists; the cache is
`%LOCALAPPDATA%\etch\cache` unless `~/.cache/etch` exists.

In local mode (etch on the Altium PC, [INSTALL.md](INSTALL.md)) none of the host values below are
needed: url, token and signing secret come from the plugin's own `server.json`
(`ETCH_SERVER_CONFIG` / `server_config` to point elsewhere), the CA from
`C:\Etch\certificates\etch-host-only.cer` when the listener uses https.

## What you must provide

| Need | Env var | Config key | Used by |
|---|---|---|---|
| Host plugin URL | `ETCH_URL` | `url` | every host call |
| Bearer token / HMAC secret / CA | `ETCH_TOKEN_FILE`, `ETCH_HMAC_SECRET_FILE`, `ETCH_CA_FILE` | `token_file`, `hmac_secret_file`, `ca_file` (default: `token`, `hmac-secret`, `host-ca.pem` next to the config) | every host call; `etch setup --connect` writes all of them |
| Connection mode `local`/`remote` | `ETCH_MODE` (`--local`/`--remote`) | `mode` | default: remote for a non-loopback `url` or on macOS/Linux; local on Windows with the plugin installed |
| Developer ssh target `user@host` (optional) | `ETCH_HOST_SSH` | `host_ssh` | developer only: `etch dev reload/install`, the tunnel hint, and `etch upgrade check` from a remote client; never needed for daily use |
| Canonical library folders (repo-relative) | - | `release_paths`, `work_paths` | `etch apply` refuses release paths outside work paths; default: none protected |
| Require the private RE overlay build | `ETCH_EXPECT_RE_OVERLAY` (`1`/`0`) | `expect_re_overlay` | `etch doctor` fails its `re_overlay` row when the worker has no overlay; default: off (public builds are normal) |
| Extra plugin `server.json` keys for `etch dev install` | `ETCH_DEV_SERVER_KEYS` | `dev_server_keys` | `etch dev install` applies this JSON object (e.g. `governedCandidateRoots`, `protectedPathFragments`) to every plugin config before Altium starts; default: none |
| Claude Desktop config file (optional) | `ETCH_CLAUDE_DESKTOP_CONFIG` | - | `etch mcp install --client claude-desktop` and the `etch doctor` `mcp roots` row; default: Claude Desktop's own file (`~/Library/Application Support/Claude/`, `%APPDATA%\Claude\`, `$XDG_CONFIG_HOME/Claude/`) |
| Upgrade canary inputs | `ETCH_CANARY_SCHLIB`, `ETCH_CANARY_PCBLIB`, `ETCH_CANARY_OUTJOB`, `ETCH_CANARY_STEP` | `upgrade_canary.{schlib,pcblib,outjob,step}` | optional: the extended canary of a full `etch upgrade check` (pin frame, pose matrix; a remote run also needs `ETCH_HOST_SSH`); the self test itself needs no site file |

Upgrade canary inputs: a SchLib holding the pin-frame part (`PIN_FRAME_PART` in
`src/etch_for_altium/etch_upgrade.py`), a PcbLib holding `POSE_COMPONENT` with its STEP body,
that STEP file, and a stock Altium OutJob carrying the IPC-2581 outputer. They are only read and
uploaded; etch never writes them.

Secrets (token, HMAC secret) stay in their own files; never put them in `config.json` or a site file.

## Remote setup (HTTPS only)

On the host: `etch setup --allow-remote <address or CIDR>` (repeatable, administrator, `--dry-run` supported;
`--listen-address`, `--port`). It folds in `windows/new-managed-api-certificate.ps1` (host-only TLS
certificate: the one http.sys already binds to the address and port is reused when it is issued for the address,
has its private key and 30 days left, and the `.cer` file and receipt are rewritten from it; a new certificate is
staged and replaces the `.cer` file and receipt only after the listener reports it bound, otherwise it is removed
again and the old files stay) and `windows/configure-managed-http-listener.ps1`
(https prefix on the non-loopback IPv4 address plus the plain `http://127.0.0.1:<port>/` prefix for etch on
the host itself, `requireSignedRequests`, `allowedClientAddresses` = loopback + the given IPv4 addresses/CIDR
blocks (wider than /8 only with `--allow-broad-remote`; IPv6 is not supported yet), URL ACLs, TLS binding,
firewall rule `etch Altium API (host-only)` for the default instance or `etch Altium API (host-only) <instance>` <!-- etch-cli:skip (firewall rule name) -->
for a named one, limited to the clients), keeps the instance's `allowedRoots`, then prints the only line that
ever shows the credentials:

    etch-connect/1 url=https://<host>:<port> cert-sha256=<64 hex> token=<token> hmac=<secret> instance=<id>

On the client, `etch setup --connect -` (paste the line; `--connect "<line>"` also works but leaves it in shell
history) fetches the host certificate, refuses unless its SHA-256
equals `cert-sha256` (nothing is written then), writes `token`, `hmac-secret`, `host-ca.pem` (the pinned
certificate, used as `ca_file`) and `config.json` (`url`, `mode`, file paths; named instances under
`instances/<id>/`) with owner-only permissions, and runs `etch doctor`. Restart Altium on the host after
`--allow-remote` so the plugin listens on the new address.

To replace the token and signing secret (for example after a laptop is lost), run
`etch setup --allow-remote <current client addresses> --rotate-credentials` on the host (`--dry-run`
first shows the plan). Old connection lines stop working; every client runs `etch setup --connect -`
again with the new line.

To replace the host TLS certificate before it expires (it is renewed automatically only within 30 days of
expiry), run `etch setup --allow-remote <current client addresses> --renew-certificate` on the host, elevated
(`--dry-run` first shows the plan and runs nothing; without `--allow-remote` it refuses with
`RENEW_NEEDS_ALLOW_REMOTE`). It stages a new certificate, binds it to the listener, and only then replaces the
`.cer` file and receipt; if binding fails, the new certificate is removed and the old files and binding stay. After
the new certificate is bound, the old one is removed from `LocalMachine\My` (`new-managed-api-certificate.ps1
-Action Retire`, which refuses a certificate that any listener still binds or that the receipt names); if that
removal fails, setup only warns. The summary names the new thumbprint (`thumbprint`) and the old certificate
(`previous_certificate`). Token and signing secret are kept. Clients pin the certificate, so every client of
every instance on that address and port re-pins: run `etch setup --connect -` on the client with the new line for
its instance (this rewrites `host-ca.pem` in the client's config folder, `instances/<id>/` for a named
instance). Restart Altium on the host afterwards, as after any `--allow-remote`.

To drop a client, run `etch setup --revoke-remote <address>` on the host;
`--revoke-remote --all` returns the plugin to loopback only and rotates the credentials. The plugin
touches only files under its allowed roots (`C:\Etch` by default): `etch setup --add-root D:\Work` (or
`--remove-root`) changes them.

## Developer: ssh

Only plugin developers need ssh: `etch dev install` / `etch dev reload` deploy a source tree to the host
over ssh/scp, and a tunnel (`ssh -N -L 8766:127.0.0.1:8766 <user>@<host>`, then `url` =
`http://127.0.0.1:8766` with `--remote`) reaches a loopback-only listener. Set `ETCH_HOST_SSH` or
`host_ssh`; `etch doctor` shows an `ssh` row only when one is configured. Daily use, setup and dialog
recovery never use ssh.

### One instance only: `etch dev install --instance <id>`

On a host with several Altium instances, `etch --instance <id> dev install` puts a host build on that
instance alone and restarts only its Altium; every other instance keeps its build and keeps running.
`etch dev install` without a named instance is the shared install (all Altium processes closed first).

- **Where it goes.** The build is copied to `%ProgramData%\Etch\host-builds\<release>\` (admin-only, never
  rewritten) and pinned in `%ProgramData%\Etch\host-pins\<id>.json` with the SHA-256 of `Etch.Plugin.dll` and
  `Etch.ProviderData.dll`. The instance's worker comes from the same build. The Altium extension registry and
  the other instances' `server.json` files are not changed.
- **Who reads the pin.** The registered (shared) host build loads the pinned build when that instance's
  Altium starts. A registered build older than this feature ignores pins, so the install refuses until one
  shared install of a pin-aware build has been done; nothing is stopped then.
- **Pin-aware builds.** A build is pin-aware only if its `Etch.Plugin.dll` carries the failed-pinned-start
  release hook (`AbandonFailedStart`; the pin loader and the active-host rule came with it). 1.8.4 and older
  builds are not. `install-plugin.ps1` checks this before it changes anything (ACLs included): a per-instance
  install refuses a build to pin that is not pin-aware, and refuses while the registered build is not; a
  shared install of a build that is not pin-aware refuses while any `host-pins\<id>.json` exists (unpin those
  instances first). The same shared-install refusal is in `install-release.ps1` (before its ACL step, so an
  older package never runs its own pin-unaware installer), and `rollback-managed-plugin.ps1` (also run by
  `rollback-release.ps1`) refuses to restore a registry whose `Etch.Plugin` build is not pin-aware while a pin
  exists. `-Previous` also refuses when the build it would restore is not pin-aware.
- **Restart.** Only the instance's own Altium process (from its `/v1/health`) is stopped, through its planned-
  stop marker and scheduled task. If the install is refused after the stop, the instance is started again on
  its previous build. The install waits until health reports the pinned release (`host_build.source` =
  `instance-pin`).
- **Rollback.** `etch --instance <id> dev install --previous` swaps back to the previous pin; with no
  previous pin it removes the pin, so the instance runs the shared build again. Running it twice swaps back
  and forth. Without any pin it refuses before stopping anything.
- **Limit: a pinned start counts once its module is created.** The pinned build's constructor catches its own
  start errors (as the shared build does), so a pinned build whose HTTP listener fails inside the constructor
  stays the host without HTTP; the registered build does not take over then (only when the pinned build throws
  out of its factory). The dev install's wait for the pinned release then times out: run `--previous` (or
  `-Unpin`) and restart the instance. Falling back there would mean undoing the constructor's other start
  steps (panel, dialog monitor, library sync), which a loaded build cannot do cleanly.
- **Unpin.** `install-plugin.ps1 -InstanceId <id> -Unpin` removes the instance's pin (it becomes the previous
  pin) and its own staged worker (`worker\current`), so the instance runs the shared build and worker again at
  its next Altium start; restart only that instance afterwards (its `EtchInstance-<id>` task). Without a pin it
  refuses. The dev CLI has no `--unpin` flag yet; `--previous` with no previous pin has the same effect.
- **Unreadable pins.** A pin file that cannot be read or does not belong to the instance never blocks a repair:
  a fresh install, `-Previous` or `-Unpin` treats the pin as absent and, only once the install goes ahead (after
  every check that can still refuse), moves it aside to `host-pins\<name>.bad-<utc>.json` (one name per file
  and run; the loader never reads it), lists it in the receipt under `set_aside_pins` and writes or resets the
  instance's worker. A refused install leaves the unreadable pin where it was.
- **Release equivalent.** `windows\install-release.ps1 -InstanceId <id>` (and `install-plugin.ps1
  -InstanceId <id> [-Previous]`) pins a verified release the same way; receipt
  `%ProgramData%\Etch\receipts\host-pin-<id>.json`. `install-release.ps1` needs the full release package
  (it reads the package's `release.json`) and refuses the plugin zip; to pin from the plugin zip, run
  `install-plugin.ps1 -InstanceId <id>` from its extracted folder.
- **Checks.** `/v1/health` `host_build` lists the loaded release, its source (`shared` / `instance-pin`), the
  registered release, this instance's pin and any pin error. `etch doctor` shows a `host build` row: ok on the
  shared build, warn when instances run different builds (allowed), fail when a pin exists but was not loaded
  (the instance fell back to the shared build). The row is absent on host builds without `host_build`.

## Plugin `server.json` keys (Altium side)

The plugin reads `%ProgramData%\Etch\Plugin\server.json` (named instances:
`instances\<id>\server.json`). `etch setup` writes only the listener, credentials and roots; the keys
below keep their defaults on a release install. `windows\set-server-json-keys.ps1` sets keys in one
or every config (dry run by default, `-Apply` writes, secret values are never printed, other keys stay).

| Key | Default | Meaning |
|---|---|---|
| `developmentWorkerReload` | `false` | Hot reload of the action worker (`system.worker.reload`, `etch dev reload`). Off on a release install: update by reinstalling (`etch setup`) and restarting Altium; a reload is refused with `WORKER_RELOAD_DISABLED`. `etch dev install` sets it to `true` on a dev host. |
| `workerReloadBudget` | `16` | Retained worker generations (hot reloads) before Altium must restart, 1..32. A reload with any generation retained is also refused while X2 is over `lifecycleMemoryCeilingBytes`. On a dev install `etch dev reload` then recycles that instance's Altium through its watchdog and loads the new build. |
| `developmentUnlimitedWorkerReloads` | `false` | Lifts the retained-generation reload ceiling; only counts when `developmentWorkerReload` is `true`. |
| `governedCandidateRoots` | `["canaries", "candidates"]` | Folder names under the automation root (`C:\Etch\<name>\...`) where governed candidate-only interactions (interactive routing, pin swap) may run. Matching is anchored at the root. |
| `additionalWorkRoots` | `[]` | Extra absolute work roots (e.g. `D:\\Work`) besides `C:\Etch`; `canaries`, `candidates` and the governed candidate roots are also accepted below them. Each must lie inside `allowedRoots`. |
| `protectedPathFragments` | `[]` | Path fragments (e.g. `\\projects\\product`) that candidate-only actions always refuse, even under a candidate root. |
| `ownerApprovedActions` | `[]` | Exact names of the host-changing actions this instance may run: `system.fault_canary` (a deliberate failed job), `system.upgrade_gate.run` (rewrites upgrade-gate evidence) and `altium.settings.apply` (raw preference writes, `etch settings set`). Every other caller gets 403 `OWNER_APPROVAL_REQUIRED` before the job is queued; no request field turns them on. Any other name in the list makes `server.json` invalid. MCP restricted and read-only access never run them. |
| `testOnlyHostApprovals` | `false` | Maintainer builds only (scratch host instances). A public build has no test-only approval channel and ignores the key with one diagnostic. |

`ownerApprovedActions`: To enable: `windows\set-server-json-keys.ps1 -Path <instance config>\server.json -Json '{"ownerApprovedActions":["altium.settings.apply"]}' -Apply` (list only the actions you need); the host re-reads server.json, no restart needed.

Per-job error logs (`job-<id>-error.txt`, `job-<id>-lifecycle-error.txt`) go to
`<config root>\logs\jobs\`; the plugin keeps the newest 200 and none older than 30 days (pruned at
start and every 50th write). Status files such as `loaded.txt` stay in the config root.

## Site file (optional, non-secret)

`$ETCH_SITE_FILE`, else `etch-site.json` in the directory that contains this tool tree. Same keys
as the config (`host_ssh`, `release_paths`, `work_paths`, `upgrade_canary`, `expect_re_overlay`, `dev_server_keys`); relative paths resolve
against the site file's directory. A larger repository that embeds etch can ship one next to it.
`ETCH_STANDALONE=1` ignores the site file.

## Tests

The suite reads only files of this tree. `ETCH_STANDALONE=1` ignores a site file next to the tree, so a run
does not depend on local site defaults. A standalone run:

```sh
CI=1 PYTHONPATH=src:tests python -m pytest -q tests/
```
