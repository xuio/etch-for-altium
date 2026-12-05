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

**An older etch on PATH.** The installer adds `C:\Program Files\etch\bin` to the end of PATH and never
reorders PATH. If an older etch was installed with `pip` into a Python that comes earlier on PATH (for example
`Python312\Scripts`), a new terminal runs that one. The setup log and `etch doctor` then warn
(doctor row "etch on PATH"). Remove the old one with `pip uninstall etch-for-altium`, or move
`C:\Program Files\etch\bin` earlier in PATH yourself.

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
Nothing is unpacked or run before that check, and a zip built for a different Altium build is refused. A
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

etch keeps working after an Altium update, but native jobs carry an "unconfirmed Altium" warning until the
behavioural canary has passed on the new Altium build. `etch upgrade check` runs it (about 8 minutes, Altium
open). The canary uses test boards and libraries from the etch source tree, so it runs only from a source
checkout: an installed etch (installer or wheel) stops with `UPGRADE_CHECK_NEEDS_SOURCE`. To confirm the new
Altium:

1. On any machine that reaches the Altium host (the host itself, or a laptop connected with
   `etch setup --connect`), check out the etch repository at the tag of the installed version
   (`git checkout v<version>`).
2. Set the four canary inputs (`ETCH_CANARY_SCHLIB`, `ETCH_CANARY_PCBLIB`, `ETCH_CANARY_OUTJOB`,
   `ETCH_CANARY_STEP`, or `upgrade_canary` in the etch config; see [STANDALONE.md](STANDALONE.md)). Without
   them the check stops at once with `UPGRADE_CANARY_INPUTS_MISSING` and stages nothing.
3. On a remote client (not the Altium machine itself), also set `ETCH_HOST_SSH=user@host` (or `host_ssh` in
   the etch config) to a key-based ssh login on the Altium machine, and have `ssh` on PATH: the pose matrix
   hashes Altium's executable and its STEP/IPC modules over ssh. Without it the check stops at once with
   `UPGRADE_HOST_SSH_MISSING` and stages nothing. On the Altium machine in local mode no ssh is needed.
4. Run `etch upgrade check` from the checkout. When it is accepted, the warning goes away for this Altium build.
