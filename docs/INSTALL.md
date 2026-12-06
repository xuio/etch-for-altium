# Install, upgrade and remove etch

etch has two parts: the **plugin**, which runs inside Altium Designer on the Windows PC (the *host*), and the
**client** (`etch` and `etch-mcp`), which runs on the host or on another machine. Both come from the
[GitHub release](https://github.com/xuio/etch-for-altium/releases/latest). Before you run anything, you can
check each file with `gh attestation verify <file> --repo xuio/etch-for-altium`
([SECURITY.md](../SECURITY.md#verify-a-release)).

There are two ways to install on the host. Both end in the same `etch setup` with the same checks.

## Windows installer

`etch-for-altium-setup-<version>.exe` is the one-file install for a workstation with Altium Designer. It is
unsigned for now; Authenticode signing follows. Windows SmartScreen therefore warns the first time: check the
file with `gh attestation verify`, then choose *More info > Run anyway*.

**What it installs.** It installs into `C:\Program Files\etch`, for all users (administrator rights, no
other folder can be chosen). It contains a bundled CPython 3.12 with etch and its dependencies
(`python\`), the launchers `bin\etch.cmd` and `bin\etch-mcp.cmd` (added to the machine `PATH`), and the
release plugin zip (`plugin\`). Nothing is downloaded at install time. Close Altium before you start it.

**What it asks.**
- *Set up etch's MCP server for Claude Desktop / Claude Code* (on).
- *Install the etch agent skills* (on).
- *What AI agents may do*: Full (preselected), Restricted or Read-only; see "Agent access" in the
  [README](../README.md#agent-access).
- *Check for etch updates automatically* (on); see [Automatic updates](#automatic-updates) below.

**Steps, in order.**
1. As the user who started the installer (also when another administrator account approves the UAC prompt):
   write the chosen agent access mode (`etch mcp access <mode>`) and the local etch config
   (`etch setup --user-config-only`).
2. Run `etch setup --no-start --plugin-zip <bundled zip>` elevated. This is the same command as on the
   command line, so etch's checks apply unchanged:
   - the zip must match the digest built into this etch;
   - the folders are protected before anything is written;
   - the zip is unpacked in a private folder;
   - the runtime user is chosen as `etch setup` chooses it;
   - no certificate is imported from a file.
   Its output goes to `C:\Program Files\etch\logs\etch-setup.log`.
3. As the user who started the installer, run `etch mcp install` for Claude Desktop and Claude Code (each
   only when the client is on the PC, with `C:\Etch` as the root), then `etch skills install`.

If step 1 or 2 fails, the installer rolls back and shows the end of the log. When the error names the runtime
user, run the installer again with `/RUNTIMEUSER=DOMAIN\user`. Then start Altium and run `etch doctor`.

**Unattended install.** `etch-for-altium-setup-<version>.exe /VERYSILENT /SUPPRESSMSGBOXES` plus:

| Switch | Meaning | Default |
| --- | --- | --- |
| `/ACCESS=full`, `/ACCESS=restricted`, `/ACCESS=read-only` | what AI agents may do (`etch mcp access full`, `restricted`, `read-only`) | full; on an upgrade, the previous choice |
| `/MCP=0` | skip `etch mcp install` | on |
| `/SKILLS=0` | skip the agent skills | on |
| `/RUNTIMEUSER=DOMAIN\user` | the account that runs Altium (passed to `etch setup --runtime-user`) | etch setup's choice |
| `/AUTOUPDATE=0` | no daily update check (`etch update auto off`); `/AUTOUPDATE=1` turns it on | on; on an upgrade, the previous choice |

A silent upgrade without `/ACCESS=` leaves the current mode as it is, including one set later with the CLI.

**Upgrade.** Run the new installer over the old one. The new Python and plugin zip are copied next to the old
ones (`python.new`, `plugin.new`) and swapped in just before step 1; `etch setup` then installs the new
plugin. If a step fails, the old folders are put back before the installer rolls back, so the previous etch
keeps working. The old folders are deleted only after every step succeeded.

**Uninstall.** *Settings > Apps > etch for Altium* runs `etch uninstall --remove-releases`. This removes the
plugin from Altium (Altium must be closed). The uninstaller then asks whether to remove the settings as
well; the default is to keep them. Removing them runs `etch uninstall --remove-settings`, which deletes
`%ProgramData%\Etch\Plugin` and your etch config folder. It never deletes a config named by `ETCH_CONFIG`.
Unattended: `/REMOVESETTINGS=1`. If `etch uninstall` fails, nothing is removed, and the uninstaller offers to
remove etch anyway (`/FORCEUNINSTALL=1` when unattended). The uninstaller also deletes
`C:\Program Files\etch\logs` and, for the account that runs it, removes:
- the `etch` entry from Claude Desktop and Claude Code, but only when the entry runs
  `C:\Program Files\etch\python\python.exe` (`etch mcp uninstall --only-command`);
- the four agent skills in `%USERPROFILE%\.claude\skills`, but only those still unchanged and alone in their
  folder (`etch skills uninstall`). An edited skill and any other file stay.
Another account's entries stay: run `etch mcp uninstall --client claude-desktop` (or `claude-code`) there.

The uninstaller also deletes the daily update task of every account and, for the account that runs it, the
update state (`etch update auto off --forget`).

**An older etch on PATH.** The installer adds `C:\Program Files\etch\bin` to the end of PATH and never
reorders PATH. If an older etch was installed with `pip` into a Python that comes earlier on PATH (for example
`Python312\Scripts`), a new terminal runs that one. The setup log and `etch doctor` then warn
(doctor row "etch on PATH"). Remove the old one with `pip uninstall etch-for-altium`, or move
`C:\Program Files\etch\bin` earlier in PATH yourself.

### Automatic updates

An etch installed with this installer checks GitHub once a day (at a random time, and a few minutes after you
log on) for a newer published release; drafts and prereleases are ignored. When there is one, a window shows
its release notes and asks:

- **Install Update**: etch downloads `etch-for-altium-setup-X.Y.Z.exe` and its `.sig`, and installs only when
  the file's sha256 equals the digest GitHub reports for it AND its Ed25519 signature verifies with the key
  built into your etch ([SECURITY.md](../SECURITY.md#automatic-updates-windows-installer)). Then Windows asks for
  administrator rights and the installer runs silently with your previous choices (MCP, skills, agent access
  mode, automatic updates). Altium Designer must be closed: if it runs, etch asks you to save your work and
  close it and waits; it never closes Altium. Close Claude Desktop / Claude Code too when etch asks (their
  etch MCP server runs from the etch folder; the box lists them by name and process id). A window reports the
  result; on failure the previous etch keeps working. If you decline the administrator prompt, the window says
  "The update was not installed: administrator permission was declined. etch will ask again later." The
  downloaded installer is deleted after every run; a folder left by an earlier run is removed at the next
  check. If the update window cannot be started, `etch update install` stops with
  `UPDATE_INSTALL_NOT_STARTED` and nothing is installed.
- **Remind Me Later**: asks again in a day.
- **Skip This Version**: never asks about this version again (a newer one is offered).

The same from a terminal:

```powershell
etch update check            # is there a newer release? (--json for scripts)
etch update install          # download, verify and install it (asks first; --yes to skip the question)
etch update skip 1.9.0       # do not offer this version
etch update auto status      # on/off, last check, newest version seen
etch update auto off         # turn the daily check off (removes your scheduled task); `on` turns it back on
```

The check is a per-user scheduled task named `etch update check (<user name>)`, created by the installer for
the user who ran it; other users of the PC turn it on for themselves with `etch update auto on`. If the
installer cannot create the task, setup still finishes, but its log and finish page say so. `etch doctor`
shows an `update` row; it warns "auto on, but the scheduled task is missing" until you run
`etch update auto on`.
What the check sends and stores: [PRIVACY-AND-LOGS.md](PRIVACY-AND-LOGS.md#update-check-windows-installer-only).
A pip install never updates itself: `etch update check` only tells you about a newer release.

## Python package and plugin zip

You need Python 3.11 or newer. Download `etch_for_altium-<version>-py3-none-any.whl` and
`etch-plugin-<version>.zip` into one folder. In a terminal opened with **Run as administrator**, close Altium,
then:

```powershell
pip install etch_for_altium-1.8.0-py3-none-any.whl
etch setup --plugin-zip etch-plugin-1.8.0.zip --dry-run   # show the plan first (optional)
etch setup --plugin-zip etch-plugin-1.8.0.zip             # register the plugin, start Altium, run etch doctor
etch mcp install --client claude-code                     # or --client claude-desktop --root C:\Etch
```

`etch setup` accepts only the plugin zip whose sha256 is built into the etch package of the same version.
Nothing is unpacked or run before that check. The zip installs on every supported Altium
([COMPATIBILITY.md](COMPATIBILITY.md)). A
`.sha256` file next to the zip is ignored unless you pass `--allow-unverified` or `--sha256` (see
[SECURITY.md](../SECURITY.md#verify-a-release)).

**Upgrade.** `pip install` the new wheel, then run `etch setup --plugin-zip` with the new zip. Re-running
`etch setup` also repairs an install.

**Remove.** `etch uninstall` removes the plugin from Altium (`--remove-settings` also deletes the settings,
`--dry-run` shows what it would do). Then `pip uninstall etch-for-altium`.

## A client on another machine

To drive Altium from a laptop (macOS, Linux or Windows), install the wheel there with `pip`, then connect it
to the host: on the host, `etch setup --allow-remote <client address>` prints one connection line; on the
client, `etch setup --connect -` reads it. Everything else, including rotation and revocation, is in
[STANDALONE.md](STANDALONE.md).

## Agent clients and skills

`etch mcp install` registers the MCP server with Claude Code or Claude Desktop and installs the four agent
skills (`--no-skills` skips them). `etch skills install --dir <folder>` copies the skills anywhere else. To
use etch as a Claude Code plugin instead, see the README. More in [CLIENTS-AND-MCP.md](CLIENTS-AND-MCP.md).

## After installing

Run `etch doctor`. It checks the config, network, authentication, the plugin and Altium, and gives each
problem a fix hint. Where etch keeps its files and logs: [PRIVACY-AND-LOGS.md](PRIVACY-AND-LOGS.md).

## After an Altium update

You do not need to rebuild or reinstall etch after an Altium update, and you do not need a source checkout.
The Altium versions etch is tested with are in [COMPATIBILITY.md](COMPATIBILITY.md).

**Reading keeps working.** When Altium loads the etch plugin, the plugin checks every etch action against the
Altium API it finds (classes, members, enum names). Only an action whose API is really gone is hidden; it
answers `ALTIUM_SURFACE_INCOMPATIBLE` and `etch doctor` counts it. Everything else keeps working, reads included.

**Altium tells you once.** The first time Altium starts on a build that no qualification covers, etch writes
one line to Altium's Messages panel and to the etch panel (View ▸ Panels ▸ etch, see
[ETCH-PANEL.md](ETCH-PANEL.md)), for example:

```text
etch: Altium 26.12.2.9 is new — API surface compatible for 285/285 actions, 0 hidden; writes in 26 families wait for a check: run `etch upgrade check` (self test), `etch upgrade qualify --manual`, or wait for the maintainer list (`etch update check`)
```

Hidden actions are named (up to five) with "see `etch doctor`". It is a message, never a
dialog, and etch never starts the check by itself: you or your agent run one of the three commands. The line is
shown once per Altium build (remembered in `altium-notice-shown.json` beside the qualification records); a
qualified build shows nothing. If this etch cannot run on the new Altium at all, the line says "this etch does
not support this Altium version; update etch" instead.

**Writes wait for a qualification** of the new Altium build, per action family (library, pcb, outjob, ...). A
write in a family that is not qualified yet answers `ALTIUM_FAMILY_UNQUALIFIED` with a one-line hint, and job
warnings carry the same line. A family is qualified by any one of:

1. **The self test:** `etch upgrade check` (a few minutes, Altium open). It writes only inside its own
   throwaway folder and qualifies every family it covers on this exact Altium build.
2. **The maintainer list:** a list of known-good Altium builds, signed with the etch update key. It ships with
   etch and the daily `etch update check` fetches the newest one from the release. `etch upgrade status` and
   `etch doctor` apply it to your Altium.
3. **Your own override:** `etch upgrade qualify --manual --family <family> --reason "..."` (or `--all`), for
   example after you tried the family by hand. `etch upgrade qualify --manual --revoke` takes your own
   overrides back.

`etch doctor` sums it up in one row, for example `altium  Altium 26.12.2.9: API surface compatible for 285/285
actions; writes qualified for 17/26 families (maintainer list: surface + smoke only)`, and `etch upgrade status`
lists every family. "API surface compatible" means etch found every Altium name, type and member it uses. That is
a static check, not proof that the actions work. "Writes qualified" is the behavioural result: a family counts
only when its smoke case and every one of its native write routes passed (`etch upgrade check`).
`surface + smoke only` marks a qualification from before the route cases, which rests on one smoke case per
family. A
qualification counts only for the exact Altium build (version and module hashes) it was made on. The records
are kept in `altium-qualification.json` beside the plugin's canary receipt:
`%ProgramData%\Etch\Plugin\upgrade-gate\` on the Altium machine (`...\Plugin\instances\<id>\upgrade-gate\`
for a named instance). The Windows account that runs Altium can write that folder (the installer grants it
Modify on `%ProgramData%\Etch\Plugin`; other users cannot read it, because `server.json` there holds the
credentials). A client in remote mode keeps its copy in `<state dir>\upgrade\` and also hands every record to
the plugin (`POST /v1/altium-compat/records`), which writes it on the Altium machine; maintainer records travel
with the signed list, which the plugin verifies itself. `ETCH_QUALIFICATION_FILE` overrides the client path
(records are then not handed over). If the plugin is older than this check, `etch doctor` says
"plugin too old for the compatibility check": run `etch setup` on the Altium machine.

To run the self test:

1. Use the Altium machine itself (local mode) or a client connected with `etch setup --connect` (remote mode).
2. Nothing else is needed: the self test copies bundled fixtures to a throwaway folder on the host and
   checks every family with writes there, never your documents. Each family gets a smoke case and one case per
   native write route (an OutJob run, a board STEP export, a rules import, routing topology). A family is
   `passed`, and so qualified for writes on this Altium build, only when its smoke case and every one of its route
   cases passed. Otherwise it ends `failed`, `skipped` or `not-self-testable` (records in
   `altium-qualification.json`). The OutJob routes make their own OutJobs; the rules-import route uses
   `ETCH_CANARY_RULES` when set and otherwise exports the staged board's rules. A route whose input cannot be made
   and routes with no self test yet leave their family `skipped`. Those families need the maintainer list or `etch upgrade qualify --manual`. `--family F` reruns one
   family.
3. Optional, extended canary: with the four site inputs set (`ETCH_CANARY_SCHLIB`, `ETCH_CANARY_PCBLIB`,
   `ETCH_CANARY_OUTJOB`, `ETCH_CANARY_STEP`, or `upgrade_canary` in the etch config; see
   [STANDALONE.md](STANDALONE.md)) a full run also checks the pin frame and the pose matrix. On a remote
   client that also needs `ETCH_HOST_SSH=user@host` (or `host_ssh`) and `ssh` on PATH: the pose matrix hashes
   Altium's executable and its STEP/IPC modules over ssh. Without it the check stops at once with
   `UPGRADE_HOST_SSH_MISSING` and stages nothing. On the Altium machine in local mode no ssh is needed.
4. Run `etch upgrade check`. It builds and deploys nothing; it checks the etch plugin Altium has loaded. Its
   first output line names the mode (installed or source) and where the fixtures came from. If an installed
   etch lacks one of its own canary fixtures (a damaged install), the check stops with
   `UPGRADE_CANARY_FIXTURES_MISSING` before staging anything: reinstall etch.
