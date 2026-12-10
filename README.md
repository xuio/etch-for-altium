# etch for Altium Designer

**Let your AI agent work in Altium Designer: Altium's own compiler, DRC, generators and renders, and
every change planned, applied by Altium and read back.**

[![License: MIT-0](https://img.shields.io/badge/license-MIT--0-blue.svg)](LICENSE)
[![Python 3.11+](https://img.shields.io/badge/python-3.11%2B-blue.svg)](pyproject.toml)
[![Platform](https://img.shields.io/badge/platform-Altium%20Designer%20on%20Windows%20%7C%20client%20macOS%2FLinux%2FWindows-lightgrey.svg)](#requirements)

<!-- GIF SLOT hero: one short loop of an agent checking and rendering the NodeMCU sample (owner picks the file; do not embed until approved) -->

etch connects you, your scripts and LLM agents (Claude Code, Claude Desktop or any MCP client) to the
Altium Designer you already have. It is a CLI (`etch`), an MCP server (`etch-mcp`) and four agent skills,
talking to a small plugin inside Altium. With it you create and fix library parts, compile and check
projects, compare designs, run ECOs and outputs, and look at any document as Altium renders it. Altium does
all of the CAD work; etch plans each change against a file hash, has Altium apply and save it, and reads
the result back.

## What etch is, and what it is not

| etch is | etch is not |
|---|---|
| A remote control for your Altium Designer on Windows | A replacement for Altium, or a file-format parser that works without it |
| A CLI, an MCP server and agent skills that share one command set | A cloud service: everything runs on your machines |
| Hash-bound plans that Altium applies, saves and reads back | A tool that writes Altium binary files itself |
| Altium's own renders, ERC, DRC, ECOs and output jobs | Its own re-implementation of ERC, DRC or netlists |

## Things you can ask your agent

- "Compile `Board.PrjPcb`, run DRC and group the violations by rule."
- "Render every schematic sheet and the PCB, then show me the USB section."
- "Which parts and nets are within two hops of the 3V3 regulator?"
- "What is the smallest copper gap between `USB_DP`/`USB_DN` and any other net on the top layer?"
- "Make a footprint for this QFN-32 from the datasheet table with Altium's IPC generator, check it and
  render it."
- "Align the STEP model of J1 to its footprint and show me the preview before you apply it."
- "What changed in this board between the last two commits: parts, nets, placement?"
- "Show the schematic-to-PCB differences and plan the ECO."

Each prompt maps to `etch` verbs (`check`, `render`, `trace`, `pcb gaps`, `ipc`, `model`, `diff`, `eco`)
that the agent calls through MCP or the CLI; the skills teach it which one to use.

<!-- GIF SLOT feature-check: `etch check --drc` with grouped findings (owner picks) -->
<!-- GIF SLOT feature-render: an agent rendering a sheet and zooming to one net (owner picks) -->
<!-- GIF SLOT feature-library: IPC footprint, check, render (owner picks) -->

## Requirements

- **Altium Designer on Windows**, installed. etch automates your existing Altium; it does
  not replace it.
- **Altium versions:** 26.12 and newer, on Windows 10/11 x64. Tested versions:
  [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md).
- Python 3.11 or newer on the Altium PC and on any other client machine (the Windows installer brings its
  own Python).
- An administrator account on the Altium PC for the one-time setup.

## Install

Pick one of the two ways. Both run the same `etch setup` with the same checks. Details, upgrades and
unattended installs: [docs/INSTALL.md](docs/INSTALL.md).

### Windows installer

Download `etch-for-altium-setup-<version>.exe` from the
[latest release](https://github.com/xuio/etch-for-altium/releases/latest), close Altium and run it. It
bundles its own Python, etch and the plugin zip, needs no network access to install, installs for all users into
`C:\Program Files\etch` and adds `etch` to `PATH`. It asks four things:

- **Set up etch's MCP server for Claude Desktop / Claude Code** (on): runs `etch mcp install` for each of the
  two clients it finds, with `C:\Etch` as the root.
- **Install the etch agent skills** (on): copies the four skills into `%USERPROFILE%\.claude\skills`.
- **What AI agents may do** (see [Agent access](#agent-access) below): **Full** (preselected,
  `etch mcp access full`), **Restricted** (`etch mcp access restricted`) or **Read-only**
  (`etch mcp access read-only`).
- **Check for etch updates automatically** (on): once a day etch asks GitHub for a newer release and, if there
  is one, shows its notes and asks before installing; the installer must match GitHub's digest and etch's
  signature key. Turn it off with `etch update auto off`
  ([details](docs/INSTALL.md#automatic-updates)).

The installer is unsigned for now; signing follows. Windows SmartScreen therefore warns the first time.
Check the file first with `gh attestation verify etch-for-altium-setup-<version>.exe --repo xuio/etch-for-altium`,
then choose *More info > Run anyway*. To remove etch, use *Settings > Apps*.

### Python package and plugin zip

From the [latest release](https://github.com/xuio/etch-for-altium/releases/latest) download
`etch_for_altium-1.8.10-py3-none-any.whl` and `etch-plugin-1.8.10.zip` into one folder (optional: check both
with `gh attestation verify <file> --repo xuio/etch-for-altium`, see
[SECURITY.md](SECURITY.md#verify-a-release)). In a terminal opened with **Run as administrator**, close
Altium, then:

```powershell
pip install etch_for_altium-1.8.10-py3-none-any.whl
etch setup --plugin-zip etch-plugin-1.8.10.zip    # registers the plugin, starts Altium, runs etch doctor
etch mcp install --client claude-code            # MCP server + the four skills; or --client claude-desktop
```

`etch setup` accepts only the plugin zip whose sha256 is built into the etch package of the same version
(nothing is unpacked or run before that check). Re-run it to repair or upgrade; `--dry-run` shows the plan
and `etch uninstall` removes the plugin.

**As a Claude Code plugin.** Instead of `etch mcp install` you can add the skills and the MCP server as one
plugin: `/plugin marketplace add xuio/etch-for-altium`, then `/plugin install etch@etch-for-altium`. The
plugin starts the `etch-mcp` command, so the wheel must be installed and `etch-mcp` on your `PATH`. Use
either the plugin or `etch mcp install`, not both.

## Quick start (60 seconds)

1. Copy the sample board [`fixtures/open-source/nodemcu-devkit`](fixtures/open-source/nodemcu-devkit)
   (the MIT-licensed NodeMCU devkit) from this repository to `C:\Etch\nodemcu`. etch works on files under
   `C:\Etch` by default.
2. Check that everything is ready, then compile, check and render from the terminal:

   ```powershell
   etch doctor                                              # each problem comes with a fix hint
   etch check C:\Etch\nodemcu\NODEMCU_ESP12.PrjPCB --drc
   etch render C:\Etch\nodemcu\NODEMCU_ESP12.PrjPCB --all-sheets
   ```

3. Or ask your agent: *"Check `C:\Etch\nodemcu\NODEMCU_ESP12.PrjPCB` with DRC and render the schematic."*

The agent may use local files only inside its roots. Run `etch mcp install` in your project folder, or name
the folders with `--root <dir>` (repeatable). Claude Desktop starts the server in `/` or your home folder,
which never count, so it needs a root: `etch mcp install --client claude-desktop --root C:\Etch`.

Every command and flag: [docs/CLI-REFERENCE.md](docs/CLI-REFERENCE.md).

## Agent access

You choose how much an agent may do over MCP. Only you can change the mode (the agent cannot), `etch doctor`
shows it, and your MCP client's own permission prompts stay a human gate in every mode.

| Mode | The agent may | Set it with |
|---|---|---|
| **Full** (default) | run every etch action, including approving plans, electrical-risk library rows, releases and `etch clean --force` | `etch mcp access full` |
| **Restricted** | everything except those steps: approvals, releases, raw converge and removing host work slots stay yours, and the agent hands you the `etch` command to run | `etch mcp access restricted` or `etch mcp install --restricted` |
| **Read-only** | read, inspect, check, list and render (renders go to etch's own artifact folder); no design, library or file of yours changes | `etch mcp access read-only` or `etch mcp install --read-only` |

In full mode, approvals guard against stale or swapped plans and against mistakes, not against an agent
tricked by instructions hidden in what it reads. When your agent reads untrusted content (vendor libraries,
datasheets, candidate repositories), use restricted or read-only mode. Details:
[docs/CLIENTS-AND-MCP.md](docs/CLIENTS-AND-MCP.md) and [SECURITY.md](SECURITY.md).

## Safety model in brief

- **Authenticated plugin.** The plugin listens on loopback by default and needs a token. Remote mode adds
  HTTPS with a pinned certificate, signed requests and a client allowlist.
- **Hash-bound writes.** Every change is planned against a file hash, applied by Altium, saved and read
  back; a plan for a file that changed since is refused.
- **Sealed approvals.** Approvals are sealed by a host-only key, checked again on apply and used once.
- **Folder limits.** MCP tools work only inside the allowed roots and the project folder, design files change
  only through the verbs that plan and back up, and etch's own settings are never writable.
- **Verified install.** `etch setup` installs only the plugin zip pinned in the etch package, and every
  release asset carries a GitHub attestation.

The full threat model, what each protection does and does not cover, and how to report a vulnerability:
[SECURITY.md](SECURITY.md).

## How it works

- A **plugin** runs inside Altium Designer and accepts authenticated jobs over HTTP.
- All CAD work happens through Altium's own APIs, editors, compilers and output generators, on Altium's
  UI thread.
- A **client** (`etch` and `etch-mcp`, Python) runs on the Altium PC (the *host*) or on another machine.
- Every picture is Altium's own rendering; etch never invents CAD state.
- Keep Altium open and edit as usual: each save exports the document in the background, and **Sync to
  etch** (the **etch** panel, or the command once added through Altium's Customize dialog) exports
  it right away. Export on save is on by default and can be switched off in the panel
  ([docs/IN-ALTIUM-SYNC.md](docs/IN-ALTIUM-SYNC.md)).
- The docked **etch** panel in Altium (View ▸ Panels ▸ etch) shows the etch status, a live access log of
  what clients and agents did, and a **Pause changes by agents** switch that only you can turn off
  ([docs/ETCH-PANEL.md](docs/ETCH-PANEL.md)).

**Release plugin and source builds.** The plugin zip on the release page applies ECOs headlessly. A
plugin built from this source shows and plans ECOs (`etch eco`), and you apply them with Altium's
Design > Update PCB; the few other release-only actions are marked in
[docs/CAPABILITY-MATRIX.md](docs/CAPABILITY-MATRIX.md). Building the plugin: [BUILDING.md](BUILDING.md).

## How etch differs

Other ways to connect an agent to Altium designs exist; they make different trade-offs.

| | etch | Live-session script bridges | File parsers without Altium | Vendor cloud integrations |
|---|---|---|---|---|
| Needs Altium Designer on Windows | yes | yes | no | a cloud workspace |
| Who compiles, checks and renders | Altium, in-process | Altium, through scripts run in the open session | the tool's own re-implementation of the file format | the vendor's service |
| Writes | hash-bound plan, applied by Altium, saved and read back | as the script does them | written to files directly, or read-only | depends on the service |
| Pictures of documents | Altium's own renders | varies | the tool's own drawing | varies |
| Works on local files and libraries | yes | yes | yes | designs in the workspace |
| Drive it from macOS/Linux | yes, remote mode over pinned HTTPS | usually same machine | yes | yes |
| Setup | one admin install of a plugin | low, often a script file | none | a workspace account |

etch's cost is that one-time plugin install and Altium Designer on Windows.

## Remote mode

Run etch on your laptop and let it drive Altium on another Windows PC (the *host*) over HTTPS, with a
pinned certificate, a token, signed requests and a client allowlist; no ssh, remote desktop or file
share. On the host, `etch setup --allow-remote <client address>` prints one connection line; on the
client, `etch setup --connect -` reads it. Project commands upload the project and its libraries, run on
the host and bring the results back. Setup, rotation and revocation: [docs/STANDALONE.md](docs/STANDALONE.md).

## Documentation

Start with the [documentation index](docs/README.md). The most used pages:

| Topic | Doc |
|---|---|
| Install, upgrade, remove | [docs/INSTALL.md](docs/INSTALL.md) |
| Altium versions tested with etch | [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) |
| All commands and flags | [docs/CLI-REFERENCE.md](docs/CLI-REFERENCE.md) |
| MCP server, clients and skills | [docs/CLIENTS-AND-MCP.md](docs/CLIENTS-AND-MCP.md) |
| Library parts, end to end | [docs/LIBRARY-GUIDE.md](docs/LIBRARY-GUIDE.md) |
| 3D model alignment | [docs/MODEL-ALIGNMENT.md](docs/MODEL-ALIGNMENT.md) |
| Remote setup and configuration | [docs/STANDALONE.md](docs/STANDALONE.md) |
| Security model | [SECURITY.md](SECURITY.md) |
| Building and contributing | [BUILDING.md](BUILDING.md), [CONTRIBUTING.md](CONTRIBUTING.md) |
| Changes | [CHANGELOG.md](CHANGELOG.md) |

Questions and ideas: [GitHub Discussions](https://github.com/xuio/etch-for-altium/discussions). Bugs: an
issue with your `etch doctor` output.

## Licence and trademarks

etch is MIT-0 (MIT No Attribution); see [LICENSE](LICENSE). The vendored build-time analyzer under
`vendor/nuget/` keeps its own MIT licence (the `LICENSE-*.txt` file next to it).

Altium and Altium Designer are trademarks of Altium Limited. etch is an independent project; it is not
affiliated with, sponsored by or endorsed by Altium Limited.
