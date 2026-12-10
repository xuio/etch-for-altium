# Security

## Reporting a vulnerability

Please report security problems privately through GitHub: open the repository's **Security** tab and
choose **Report a vulnerability**. Do not open a public issue for a vulnerability. Include the etch
version (`etch --version` or `pyproject.toml`), the mode (local or remote), what an attacker needs, and
steps to reproduce. You will get an answer within two weeks; fixes are released as a new version and
noted in [CHANGELOG.md](CHANGELOG.md).

## What etch exposes

etch is a plugin that runs inside Altium Designer and listens for HTTP requests, plus a client that sends
them. The plugin can open, change and save any file under its allowed roots, so treat access to it like
access to your CAD files.

**Local mode (default).** The plugin listens on loopback only, `http://127.0.0.1:8766`. Nothing is
reachable from the network.

**Authentication.** Every endpoint except `GET /v1/health` and `GET /v1/ready` requires the bearer token
from the plugin's `server.json` (`%ProgramData%\Etch\Plugin\`). That folder (with every
`instances\<id>` folder and `server.json` in it) is readable only by SYSTEM, Administrators and the
Windows user that runs Altium: the installer breaks the inheritance from `%ProgramData%`, which grants
every local user read access, and makes Administrators the owner of the tree. Re-apply it with
`windows\install-plugin.ps1 -ProtectConfigOnly` (add `-DryRun` to see the plan and the current state).

**Configuration changes.** The plugin re-reads `server.json` when it changes, so allowlist, root and
credential changes apply without restarting Altium. If a changed file is missing or invalid, the plugin
refuses every authenticated request (`503 CONFIG_INVALID`) until it is fixed; it never falls back to
the previous file. The same holds at startup: an invalid file keeps health up and refuses the rest, and a
running plugin never regenerates a missing file. A file that is only briefly unreadable (locked by an editor)
is re-read on the next request. `/v1/health` reports an error code, a short message without paths, a
fingerprint of the file without its secrets and a generation counter; the `etch setup` verbs below use them
to confirm that the plugin applied their change, and exit with code 3 when it did not confirm it.

**Request signing.** When signing is on (always in remote mode), every authenticated request that changes
state, and the two raw-data reads, also need an HMAC-SHA256 signature with a timestamp and a one-time
nonce. A request outside the replay window, or with a nonce already used, is refused.

- `POST /v1/jobs`, `POST /v1/jobs/{id}/replay`, `POST /v1/dialog-policy/dismiss`: the signature covers the
  action, its parameters and the idempotency key.
- Every other `POST` (artifact upload, job cancel, IPC session cancel, `dialog-policy/clear`, `etch/sync`,
  `etch/user-save`), `GET /v1/artifacts/content` and `GET /v1/ui/snapshot.png`: the signature covers the
  method, the route, the query string as sent, the instance selector and the body hash (for an upload,
  the declared SHA-256 that the plugin checks against the received bytes).

The remaining `GET` endpoints (job state, job artifacts, events, activity) need the bearer token only. A
client older than 1.8.0 gets `REQUEST_SIGNATURE_REQUIRED` naming the upgrade.

**Remote mode (opt-in).** Only `etch setup --allow-remote <address or CIDR>` on the host turns it on.
Then:

- the plugin adds an HTTPS listener with its own certificate; clients pin the certificate's SHA-256;
- the plugin accepts only the client addresses you allowed, and setup limits the Windows Firewall rule
  `etch Altium API (host-only)` to the same addresses (blocks wider than /8 need
  `--allow-broad-remote`);
- the credentials travel once, in the `etch-connect/1` line that setup prints. Paste it into
  `etch setup --connect -` on the client (stdin, so it stays out of shell history); the client stores
  it with owner-only permissions.

No ssh, remote desktop or file share is needed or opened by etch.

**Install folders.** The installer gives `C:\Etch` (default allowed root, work root, evidence) the same
shape as the config folder: owner Administrators, no inheritance, access only for SYSTEM, Administrators
and the Windows user that runs Altium; no other local user can read staged designs or change plans there.
Install receipts, registry backups and release history live under `%ProgramData%\Etch`, which only SYSTEM
and Administrators can change (the runtime user reads; the plugin's `provider-assets` cache stays writable
for it). A root that already exists and belongs to another user is refused, not taken over.
`%ProgramData%\Etch` must already belong to SYSTEM or Administrators, and so must every file in it outside
the `Plugin` and `provider-assets` folders: files that someone else created there before setup ran are
refused, never re-owned into trust. The installer never follows a junction or symbolic link inside either
folder: it looks for one on every run (also when the folder is already protected), refuses it before any
recursive ACL change and runs icacls with `/L`. The plugin config folder (`%ProgramData%\Etch\Plugin`) is
checked the same way: everything in it must belong to SYSTEM, Administrators or the runtime user, and the
folder itself is locked before anything below it is re-owned. `-ProtectConfigOnly` checks `%ProgramData%\Etch`
first.
`rollback-managed-plugin.ps1` refuses a receipt or backup that anyone but SYSTEM or Administrators can
change, a target that is not Altium's `ExtensionsRegistry.xml` and a backup outside the protected folder.
`install-plugin.ps1 -ProtectConfigOnly [-DryRun]` re-applies all three folders.

**Installers protect before they write.** Every elevated installer creates and protects a folder before it
writes into it, and never imports a certificate or runs a script from a path a non-admin can write:
`install-release.ps1` and the offline `install.ps1` hash and unpack the package in a fresh folder that only
SYSTEM, Administrators and the installing user can open (created with that ACL), protect
`%ProgramData%\Etch` and `C:\Etch` first (`install-plugin.ps1 -ProtectRootsOnly`), refuse a junction at the
release folder, re-check each copied file against `release.json`, and run each installer script from the
private copy after re-hashing it. A new root is created with its final ACL, so it never inherits the
"Users: create" right of `C:\` or `C:\ProgramData`. The offline installer adds the host-only API
certificate to the machine's trusted roots straight from `LocalMachine\My`, never from a file.
`rollback-release.ps1` runs only an admin-owned rollback script from a release under
`%ProgramData%\Etch\releases`. `start-managed-altium.ps1` takes the runtime user (`-RuntimeUser`, else the
admin-owned install receipt, else the only desktop user) and refuses ambiguity.
The `etch dev` scripts copy the uploaded archive into a new private folder with a random name in the
installing account's own `%TEMP%`, hash it, unpack, build and run only from there, and remove it afterwards.
Elevated scripts write their receipts and evidence under `%ProgramData%\Etch\receipts`, which only SYSTEM
and Administrators can change. Every file an elevated script writes (receipts, the watchdog's planned-stop
marker in `C:\Etch\evidence`, the worker DLLs and `server.json` in the plugin config folder) is written
without following a link: the file and every folder above it must not be a junction or symbolic link, and
the file is created new and then moved into place with a plain rename (`MoveFileEx`), which replaces a link
itself and never its target and fails on a folder or junction; the link check runs again on every retry.
The plugin itself is never elevated. It writes its diagnostics (status files in the config folder and the
per-job error logs in `logs\jobs`) the same way: a new temporary file in the same folder, then a move over the
target, so a reader never sees half a file; when the folder or the file is a junction or symbolic link it writes
nothing.
The https certificate receipt that `etch setup --allow-remote` trusts lives in
`%ProgramData%\Etch\receipts\managed-api-certificate.json` (an older receipt in `C:\Etch\evidence` is not
trusted: the next `--allow-remote` makes a new certificate, and each client runs `etch setup --connect` again).
Rollback, `install-release.ps1` and uninstall write their receipts, `active.json` and the Altium extension
registry the same way. A source tree that an `etch dev install` from before
this change left in `C:\Etch\incoming\etch-dev\src` is removed by `etch setup` and the dev scripts.
`run-managed-plugin-install.ps1`, and
`deploy-managed-worker.ps1` when elevated (for its `-BuildOutput` as well), refuse a source folder that a
non-admin can change: owner, write or ACL rights, links, or a delete or rename right on any folder above it.
`-AllowWritableSourceRoot` skips this check. It is a dev-only switch and prints a warning. `etch setup
--from-source` applies the same rule to the source tree it builds from (`--allow-writable-source`, dev only,
also prints a warning). `etch setup` and local `etch dev` stage in a folder they make owner-only with icacls
before anything is written into it.

**Runtime user.** Setup never guesses which Windows account runs Altium. It uses `--runtime-user`, else
the user of the desktop session setup runs in (the non-elevated user behind a UAC prompt), else the invoking
user when no other user is logged on; it refuses anything else and prints the chosen account.

**Files.** Every path in a request is checked against the plugin's `allowedRoots` (`C:\Etch` by default).
Files elsewhere are copied into the work root first. Mutating actions are bound to the file hash they
were planned against and are read back from the saved file.

A path outside the roots is refused before the plugin touches it in any way, so a network path such as
`\\server\share\x.PcbLib` never makes Windows connect to that server (this includes `/v1/etch/sync` and
`/v1/etch/user-save`).

**Approvals.** A plan that needs an approval (operator or top tier) is applied only with an approval that
the plugin itself made with `etch release approve` (action `plan.approve`):

- The plugin checks the approver against a principal assertion pinned in `server.json`, copies that
  assertion into the approval and seals the decision with an HMAC-SHA256 key that exists only on this
  host (`approval-decision.key` in the plugin folder, readable only by SYSTEM, Administrators and the
  Windows user that runs Altium). The key is not the client HMAC secret. It is never in `server.json`, and
  never sent to a client or written to health output, receipts or logs.
- Every apply checks the seal, then checks that the approver, kind, channel, mode and tier still match a
  pinned assertion and the exact plan. A hand-written or edited approval, an approval for another plan or
  tier, or one whose assertion was unpinned is refused (`APPROVAL_DECISION_MAC_INVALID`,
  `APPROVAL_DECISION_UNSEALED`, `APPROVAL_PRINCIPAL_MISMATCH`, `PRINCIPAL_ASSERTION_REVOKED`).
- Each approval works once. The plugin records it in its own ledger (`approval-ledger\` in the plugin
  folder); the `attribution_ledger_path` a caller names is only a copy for the caller's records.
- Approvals made by an earlier version carry no seal: re-approve the plan with this version.
- Scripts: `system.script.apply` runs a script only when its SHA-256 is on the host's
  `script-allowlist.json` (instance root, never in the repository; absent = every script refused). The hash is
  checked again at apply, and every run needs a sealed approval (no candidate-folder exception).
- Variant changes and production sheet plans follow the same rule. `design.variant.apply` and
  `design.variant.delete` need a sealed approval of the plan's approval subject; the variant approval
  ledger only rebuilds the approved plan and is no approval on its own. `schematic.sheet_plan.apply` on a
  production target needs a sealed approval of the exact native plan; the old `operator_approval` (the plan
  hash echoed back) is refused. Both refuse with `APPROVAL_DECISION_UNSEALED` ("re-approve with this
  version") before anything is locked, backed up or opened.
  The sheet plan's tier is `low` (it carries no risk class); the sealed, single-use approval is the gate.

What this protects against: mistakes, and a model or agent tricked through MCP into approving its own
change. What it does not protect against: a hostile local user, or an agent that has a shell on the
Windows account that runs Altium. Such a user can run `etch release approve` or read the key. Keep agents off
that account if that matters to you.

**Evidence replay runs the candidate's own code.** `etch evidence replay` builds every command from a
template that ships with etch or that you add in the machine or user config, never from a command line
in the candidate or its bundle. Without `--execute` it only prints the commands. With `--execute` it runs
them, and the built-in `python-script` and `python-module` templates run Python code from a fresh clone
of the candidate's own repository (the script itself, or etch's modules from that clone). That is what
reproducing its evidence means, and it is not a sandbox: the templates fix the program and the shape of
the command line, not what the candidate's code does. `--execute` prints a warning naming that
repository first. Use it only on candidates you trust, as you would before running their gate scripts
yourself.

**Dialogs.** etch can close blocking Altium dialogs and records a screenshot when it does
([docs/PRIVACY-AND-LOGS.md](docs/PRIVACY-AND-LOGS.md)).

**Server identity.** Over plain `http` (local mode) the client checks that the program on the port really is
the plugin before it sends the token: it sends a random nonce to `GET /v1/health?proof_nonce=…` and the
plugin answers with an HMAC-SHA256 of the nonce and the instance id, keyed with the bearer token. Another
local user who binds the port while Altium is closed cannot answer, so the client stops with
`SERVER_PROOF_INVALID` and never sends the token. A plugin older than the client gives
`SERVER_PROOF_UNSUPPORTED` ("upgrade the plugin"). A verified listener is trusted for 2 seconds per process,
and any connection error drops that trust. `etch doctor` runs the same check and shows a red `server proof`
row instead of trusting an open port. In remote mode the pinned HTTPS certificate already proves the
server, so the check is skipped there.

**Proxies.** Requests to a loopback address never go through a proxy, whatever `HTTP_PROXY`, `HTTPS_PROXY` or
the Windows system proxy say. Remote requests ignore the system proxy too; set `ETCH_PROXY=http://host:port`
if your network needs one. The client never follows redirects, so the token cannot be forwarded to another
address.

## Agents and MCP

`etch-mcp` lets an AI agent use etch. There are three access modes, and you choose one:

- **Full access (the default).** An agent may run every catalogued action, including approving and rejecting
  plans, electrical-risk library rows, project convergence apply, release apply, `model apply` and
  `etch clean --force`. In this mode approvals protect you against stale or swapped plans and against
  mistakes. They do **not** protect you against an agent that has been tricked by instructions hidden in
  what it reads (prompt injection): such an agent can approve its own plan.
- **Restricted access.** Run `etch mcp access restricted`, or install the entry with
  `etch mcp install --restricted` (it writes `ETCH_MCP_ACCESS=restricted`). Approving or rejecting a plan,
  applying a project convergence plan, publishing a release, `model apply`, a raw library converge
  (`library.converge`, `etch_converge`), removing host work slots (`work.remove`, `etch clean --force`),
  uploading or staging a file over an existing one on the host, `overwrite_host` (it drops host-side edits that
  were never pulled), accepting an upgrade canary and accepting a sheet book are then never run over MCP: not as a verb, a
  native action, a raw tool, through `etch_submit`/`etch_call`/`etch_replay`, inside `bulk.execute` or a
  change set, and not with `--all-tools`. A verb or tool that runs one of them inherits the user step:
  `etch sheets keep`, `etch_sheets mode=keep`, `etch project complete`/`etch_project_complete` and
  `etch upgrade check`. The agent gets `USER_STEP` with the `etch` command to ask you to
  run. The daily `etch apply` then always runs as `--require-risk-approval`: a change with an electrical
  risk (pad designators, pin mapping, ...) stops before anything is written, and options that would approve
  risks on the agent's word (`approvals`, `approvals_path`, `approve_electrical_risks`) are refused.
  **Use restricted mode when your agents read untrusted content**: vendor libraries, datasheets, candidate
  repositories, web pages.
- **Read-only access.** Run `etch mcp access read-only`, or install the entry with
  `etch mcp install --read-only` (it writes `ETCH_MCP_ACCESS=read-only`). The agent can then only read,
  inspect, check, list and render. Every name whose declared effect is not `read` or `write-artifact` returns
  `READ_ONLY`: changing native actions, approve/reject/apply steps, uploads to the host, `etch clean` and jobs
  that change documents. Tools that write are hidden from the tool list. Renders, screenshots and downloaded
  artifacts go only into etch's own artifact folder (`<etch cache>/mcp-artifacts`, shown by `etch doctor`);
  any output path elsewhere, and any output on the host, is refused. Nothing is written on the host or in your
  folders: actions that write a report, bundle, plan or captures on the host even when no path is given
  (`schematic.check`, `pcb.drc`, ...), native jobs that write outputs on the host, worker recycles, closing or
  opening a project (also by rendering a project that lives on the host) and `overwrite_host` all return
  `READ_ONLY`. So do `etch_check`/`etch check` with `drc`, their legacy forms that run `schematic.check` or
  `design.check` on the host, `pcb.eco.preview`/`pcb.eco.describe` (their default report lands in the plugin's
  config folder), and any raw tool that hands a host action an output path. `etch_digest` binds captures
  without writing a converted `.svg`. Read verbs may still stage a copy into etch's own work slot on the host. It is the strictest
  mode: read-only, then restricted, then full.
- **Who can change the mode.** The setting lives in etch's own config file (`mcp_access` in `config.json`),
  which is on the MCP protected list, so an agent cannot change it through MCP. `ETCH_MCP_ACCESS` in the MCP
  client entry can only make access stricter, never looser. A config file etch cannot read means restricted.
  `etch doctor` shows the mode in effect.
- **Every check is declared.** Each native action, verb and MCP tool declares its effect, a role for every
  parameter (input, output, design document, handle, nested actions, embedded paths, options, ...) and whether
  it is a person-only step (`src/etch_for_altium/etch_mcp_capabilities.py`, copied into
  `generated/actions.json`). One function, `authorize`, applies them on every MCP route, nested rows included.
  A name or parameter without a declaration is refused in every mode, and a test fails until a new action,
  verb or tool declares itself.
- **The server runs only etch's code.** MCP clients start `etch-mcp` in your project folder, and
  `python -m` would put that folder first on Python's module path, so a `json.py` there would run as you. The
  entry that `etch mcp install` and the installer write therefore runs `python -I -m etch_for_altium.mcp_server`
  (isolated: no current folder, no `PYTHONPATH`, no user site-packages); from a source checkout, which needs
  `PYTHONPATH`, it runs `python -P` (no current folder). Every `etch` the server starts uses the same flags.
- **Your MCP client asks too.** The per-tool permission prompts of your MCP client (Claude Code, Claude
  Desktop, ...) are a human gate of their own in every mode. Keep them on for tools that change things.

These hold in all three modes:

- **Design files.** No MCP parameter that names an output, a destination or an upload target may name an
  Altium design file (`.SchDoc .PcbDoc .SchLib .PcbLib .IntLib .PrjPcb .PrjPcbStructure .PrjMbd .OutJob .LibPkg
  .DbLib`, any case), whether it exists or not, and no removing action may name one. Design files change only through the
  daily verbs (`apply`, `sync`, `eco`, `board`), which plan and back up. Every path-like parameter of a
  changing native action (`plan_path`, `state_path`, `summary_path`, ...) counts as an output unless it names
  the document the action works on; `overwrite=true` on a native action (`library.initialize`,
  `pcb.initialize`) and design-file assets in `etch_stage_library_bundle` are refused; `etch board pull` never
  writes its setup file over a design file.
  The plugin enforces the same rule for every caller: the output keys `plan_path`, `state_path`,
  `summary_path`, `snapshot_path`, `pdf_path`, `publication_registry_path`, `approval_output_path` and
  `approval_subject_path`, `bundle_path`, `review_path`, `netlist_path`, every `*report_path`,
  `receipt_path`, `journal_path`, `attribution_ledger_path`, `review_html_path`, `review_queue_path` and
  `*manifest_path`, the `output_path`/`destination_path` of actions whose output is a JSON, text or export
  file (library template and schema apply, schema migration, model export probes, `pcb.export`, ...), every
  prepared output path, every
  plugin JSON document and bundle write, the BOM export, the sheet-plan pull and its netlist are refused with
  `OUTPUT_IS_DESIGN_FILE` when they name a design file, including trailing dots or spaces and 8.3 short names.
- **Approvals are single-use, also for a plan with no changes.** Applying an approved plan that turns out to
  change nothing still uses up the approval.
- **Only known, promoted actions.** MCP submits only native actions from the generated catalogue whose
  maturity is promoted (`available...`): `canary-required` and `seed-only` actions such as `variant.apply`
  are refused, whatever the plugin's canary allowlist says. The plugin itself refuses `variant.apply` unless
  the plugin's canary allowlist opts in, and even then it writes only seed projects under a work root's
  `canaries` folder. The test-only `test.host.*` actions of
  development builds are refused on every route.
- **Nested actions are checked too.** Each operation inside `bulk.execute` and each step of a change set
  (`change_set.plan`, `change_set.apply`) gets the same checks as a top-level action, on every route.
- **Local files.** Every local file or folder an MCP tool reads or writes must be inside the folder the MCP
  server runs in (your project), the plugin's `allowedRoots` (local mode) or a folder listed in
  `ETCH_MCP_ROOTS` (separated by `:` on macOS/Linux, `;` on Windows; set it in your MCP client config).
  Symlinks are followed before the check; network (UNC) paths (also written with mixed `\\` and `/`), device
  names and `..` escapes are refused. Windows ignores trailing dots and spaces in a folder name
  (`.ssh \\id_rsa` is `.ssh\\id_rsa`), so the check runs with and without them. Paths inside JSON
  `options` / `options_file` and paths written inside files MCP makes etch read (`board.json` templates and
  project, release draft bundles, the IBIS registry, library bundle assets, the assets of the desired bundle
  given to `apply`/`plan`/`etch_apply`, the capture folder named in a digest index) are checked the same way
  before anything is read or uploaded. A digest index's `native_sha256` must be a plain 64-digit hash, and the
  file names in `board.json` (`pcb.file`, `outjob.file`, `book_target`) must be plain names with no `..`.
  The folder the server runs in counts only when it is a real project folder: not a drive or filesystem
  root, not your home folder itself, and not a folder that contains etch's settings. If your MCP client
  starts `etch-mcp` in such a folder, list your project in `ETCH_MCP_ROOTS`.
- **Protected folders.** Some places are refused even inside `allowedRoots` or `ETCH_MCP_ROOTS`:
  `%ProgramData%\Etch` (the plugin's `server.json`, instance folders and approval key), etch's own settings
  folder (token, HMAC secret, the MCP access setting), `~/.ssh`, `~/.config` and the Windows folder. Errors
  from rule files, release drafts, sync results and SI/PI inputs an agent names give a code or a field count,
  never the file's keys or values. Paths named inside JSON files an agent passes (the offline `etch_status`
  input, schematic indexes, render results, design-check reports under verification, `model apply` plans,
  `options_file`) are confined like the paths it names directly, and `options_file` is checked before it is
  read.
- **Read-only means read-only.** `etch_exec_read` and every tool marked read-only write no file you name:
  output, report and artifact parameters are refused there (use `etch_exec`). They may still refresh etch's
  own cache in its state folder (snapshots, model previews).

In restricted and read-only mode these rules guard against mistakes and against instructions smuggled into an
agent through MCP (prompt injection); in full mode they still keep design files, your secrets and other folders
out of reach, but the agent may make every decision etch offers. These rules hold in all three modes. Neither mode stops an agent that also has a shell on your account: it can run the `etch` CLI
itself, like you can. Do not give an agent you do not trust a shell as your user.

## Cryptography

What etch relies on, and what a break of RSA or elliptic-curve cryptography would touch:

- **Request signing** (`RequestSignatureCore.cs`, `ManagedHttpHost.cs`): HMAC-SHA256 over a timestamp, a
  one-time nonce and the request. The signing secret travels only in the `etch-connect/1` line, pasted out
  of band on stdin; it is never sent in a request. `etch setup --allow-remote` always turns signing on, and
  the plugin refuses a `server.json` that allows any non-loopback client without it (`etch doctor` fails the
  `signing` row). Local mode on loopback may stay unsigned.
- **Bearer token**: sent in every request, over TLS in remote mode.
- **Approval key** (`ApprovalAuthority.cs`, `ApprovalKeyStore`): a host-only 32-byte random key; approvals
  are HMAC-SHA256 under it.
- **Server proof**: on plain http loopback the plugin proves it knows the token (HMAC-SHA256 keyed with the
  token) before the client sends it.
- **Hashes**: SHA-256 for plans, receipts, the design Merkle tree and the release pins in the wheel.
- **Remote TLS certificate** (`new-managed-api-certificate.ps1`): self-signed RSA-3072 with SHA-256, private
  key not exportable, pinned by clients through its SHA-256 thumbprint.
- **TLS key exchange**: negotiated by Windows (HTTP.sys and Schannel, ECDHE); etch does not choose it.
- **Release attestations**: Sigstore on GitHub (ECDSA P-256), run by GitHub's infrastructure.

HMAC-SHA256 and SHA-256 are symmetric; a break of RSA or ECC does not weaken them, so signing, approvals,
hashes and release pins hold. Only remote-mode transport depends on RSA and ECDHE: someone who records the
traffic and can break them could read it, including the bearer token and design data, and an attacker in the
path could change responses. They would not learn the signing secret, so they still could not send their own
requests to the host. Run remote mode on a trusted LAN or VPN, never on the open internet.

## Automatic updates (Windows installer)

An etch installed with the Windows installer checks once a day for a newer published, non-prerelease release
of xuio/etch-for-altium and asks before installing it ([docs/INSTALL.md](docs/INSTALL.md#automatic-updates)).
It installs nothing unless every check passes; any failure stops with an error code and nothing is run:

- **Where from.** Only HTTPS to `api.github.com` (the release list) and GitHub's release download hosts
  (`github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com`), with Python's default
  certificate checks; every redirect is checked against the same list. No credentials are sent.
- **Digest** (`UPDATE_DIGEST_MISMATCH`, `UPDATE_DIGEST_MISSING`). The sha256 of the downloaded
  `etch-for-altium-setup-X.Y.Z.exe` must equal the digest the GitHub API reports for that asset, and the size
  must match.
- **Signature** (`UPDATE_SIGNATURE_INVALID`, `UPDATE_SIGNATURE_MISSING`). `etch-for-altium-setup-X.Y.Z.exe.sig`
  (base64 of a 64-byte Ed25519 signature over the installer bytes) must verify with the public key shipped in
  the installed etch, `config/update-signing-key.pub`. Verification is a small pure-Python RFC 8032
  implementation (`src/etch_for_altium/ed25519_verify.py`, verify only, tested against the RFC's vectors); the
  private key exists only offline with the maintainer and as the release workflow's secret
  ([docs/RELEASING.md](docs/RELEASING.md#update-signing-key)). The digest alone would only prove that the file is
  the one on the release; the signature also proves that the maintainer's key signed it, so a stolen GitHub
  token that can upload release assets is not enough to push an update.
- **No key, no update** (`UPDATE_KEY_PLACEHOLDER`). A build whose key file is still the placeholder refuses to
  install anything.
- **Where it runs.** The installer is downloaded into a new folder in the user's own profile
  (`%LOCALAPPDATA%`, writable only by that user, SYSTEM and administrators), hashed again right before it runs,
  started from there with a UAC prompt and deleted afterwards. It never runs from a folder another user can
  write. Altium is never closed by etch: the update waits until the user closes it.
- **Test feed.** `ETCH_UPDATE_FEED_URL` replaces the release-list URL, for tests of the update flow. It must be a
  loopback address or a GitHub URL, and the digest and signature checks with the shipped key still apply to
  whatever it lists, so it cannot be used to install an unsigned installer.

**If the key is lost or rotated**, older etch versions keep trusting only the old key and so refuse installers
signed with the new one: users install that one release by hand (the release notes say so), and update
automatically again afterwards. A leaked private key is announced in a security advisory, and the key is rotated
the same way.

## Verify a release

The release wheel carries the sha256 of the release plugin zip of the same version. `etch setup
--plugin-zip` checks the zip against it before anything is unpacked or run, and refuses another zip or a
zip of another etch version. A `.sha256` file next to the zip is never trusted: whoever can replace the zip
can replace that file too. `--sha256 <hex>` accepts another zip whose hash you got from a trusted channel;
`--allow-unverified` is for zips you built yourself and prints a warning. `install-release.ps1` and the
offline `install.ps1` need the expected hash as a parameter (`-ExpectedPackageSha256`,
`-ExpectedBundleSha256`) for the same reason.

Every release asset has a GitHub artifact attestation, made by the repository's release workflow
(`.github/workflows/release.yml`). Check a download with the GitHub CLI:

```sh
gh attestation verify etch_for_altium-1.8.10-py3-none-any.whl --repo xuio/etch-for-altium
gh attestation verify etch-plugin-1.8.10.zip --repo xuio/etch-for-altium
```

What that proves: the wheel was built by the release workflow from the tagged commit of this repository.
The plugin zip is built on a Windows machine with Altium, because it compiles against Altium's own DLLs;
its attestation proves that the release workflow of this repository received exactly this file and pinned
its hash into the wheel, not that the zip was built from this source. Release binaries are built without
the test-only approval channel, the test actions and
any names from before the project was renamed. Authenticode signing of the plugin and an installer is planned.

## Hardening tips

- Keep remote mode off unless you need it; allow single addresses, not ranges.
- Treat the `etch-connect/1` line, `token` and `hmac-secret` like passwords. To replace them, run
  `etch setup --allow-remote <current client addresses> --rotate-credentials` on the host (try it with
  `--dry-run` first). Old connection lines stop working; every client runs `etch setup --connect -` again
  with the new line. Re-running `--allow-remote` without `--rotate-credentials` keeps the old values.
- Remove a client with `etch setup --revoke-remote <address or CIDR>` (allowlist and firewall rule; add
  `--rotate-credentials` if it may still know the line). `etch setup --revoke-remote --all` drops every
  remote client, returns the plugin to loopback only and rotates the credentials.
- Keep `allowedRoots` to the folders etch should touch: `etch setup --add-root <folder>` and
  `--remove-root <folder>` change them (no hand editing, no restart). Drive roots, the plugin config,
  `%ProgramData%` and Windows are refused, also when reached through a link, junction, `subst` drive or a
  spelling Windows rewrites (trailing dot or space, `PROGRA~3`); so are device names (`CON`, `NUL`, `COM1`),
  surrounding whitespace and network paths. The plugin applies the same rules (by resolved path) to a
  hand-edited `server.json`; there it also refuses administrative shares (`\\server\c$`) and shares on this
  machine, but allows other named shares. A write refuses to keep an existing root the plugin would refuse,
  and `etch doctor` lists such roots.
- `etch doctor` shows the mode, TLS, signing and allowlist state with a fix hint for each problem.
