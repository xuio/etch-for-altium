# Reliability engineering contract

etch treats native Altium state as a fallible external system.

## Native-first execution and observation

Every action and readiness decision uses the following precedence order:

1. A typed Altium API that exposes the required operation or state.
2. A documented native Altium process command, invoked through Altium's own
   process launcher, when the typed API is absent or has failed an Altium canary.
3. Native Altium editor/status/message/modal inspection for observation.
4. UI automation only as an explicitly labelled, canary-gated last resort.

OS-level process, CPU and filesystem observations may serve as watchdog clues,
but they never establish semantic success or idle state. A stale or unavailable
native sample remains `unknown`/`stale`; it must not be converted into an idle
or completed result using CPU load. Results and activity snapshots identify the
native API or process command used and disclose any fallback path.

## Lifecycle

The managed-extension health endpoint and every native response carry a process
and extension-generation identity. Requests are fenced to the identity observed
at submission. Risky property probes are tested one family per cold Altium process.

## Retry and timeout

Only read-only/idempotent commands may retry once after extension readiness. Mutation
timeouts are ambiguous and therefore fail without replay. Timeout artifacts
contain the last native phase markers, process identity and activity snapshot.

## Transactions

File mutation follows stage, mutate, verify, publish and hash read-back.
Fault-injection tests cover pre-journal, post-journal, temporary-copy and
post-replace boundaries. Recovery finalizes an exact candidate hash, restores
a known backup, or blocks for manual recovery.

## Rendering

Native editor captures are checked for blank output and clipping. PcbDoc layer
captures read back the selected layer and visibility, save per-layer restore
receipts and require the complete before/after layer-state snapshots to match.
Orthographic PcbDoc and PcbLib 3D captures are promoted with native projection
verification. Focused captures may select exact primitive UniqueIDs; native
single-layer captures restore all released visibility flags in `finally`.

## Plugin deployment

The small managed host DLL is content-addressed and immutable. Install receipts
bind its hash, release directory, registry path and exact registry backup.
Rollback restores only from that receipt and validates XML plus the resulting
hash. The watchdog records bounded health samples. Altium action code lives in a
separate shadow-loaded CLR context: deployment atomically stages a hashed worker
DLL, validates its protocol and capability manifest, then swaps generations.
Reload is rejected while an async IPC or other exclusive operation owns Altium,
and a failed candidate leaves the prior generation active. A standalone probe
proves the context is collectible until it resolves SDK-facing types; Altium's
interop runtime then retains that SDK context for the lifetime of X2. The host
therefore reports retained generations and refuses a reload past the
configured budget (default 16, hard limit 32, measured fault-free to 46
retained generations) or over the lifecycle memory ceiling, requiring a
controlled restart before memory growth can become unbounded. On dev installs
`etch dev reload` performs that restart itself as a planned watchdog recycle.
Ordinary action work can be activated repeatedly under one X2 PID within that
explicit budget; stable HTTP/dispatcher/loader changes always require restart.

The interactive scheduled task owns a bounded process watchdog. Unexpected
Altium exits produce atomic receipts with PID, signed/hex exit code, lifetime,
readiness and startup-recovery state. At most three restarts are attempted in a
rolling ten-minute window. On restart, native job journals are marked
`interrupted` and stale document leases are removed; no native mutation is ever
automatically replayed. Replay remains an explicit hash-checked API action with
a fresh idempotency key.

The stable host also owns a governed unsolicited-dialog monitor. Its versioned
operator-only registry is installed beside the immutable extension DLL. Exact
process-owned HWND/control/UIA fingerprints and declared startup/watchdog
preconditions are the only auto-action authority; unknown or out-of-context
dialogs remain open and force readiness, Fleet and inbox into operator-attention
state. Approved dismissals are timeout-bounded and always create durable health
events, incident receipts and daily crash counters. No Altium object-model call
is made off the main thread, and no global input, coordinates, pixels,
clipboard, focus or foreground operation exists in this path.

The stable host samples Altium activity on its UI dispatcher and exposes it
through authenticated `/v1/activity` and `/v1/activity/wait` endpoints. Worker
invocation occurs outside the loader lock, so status remains observable while
Altium's main thread is inside a long native call. A stale UI heartbeat,
positive process depth, queued/running job, or visible titled modal all make
readiness fail closed. Native status-bar text, percent/marquee state and message
severity provide progress and error evidence without UI clicking. CPU load is
not part of the readiness decision.

Remote host-only mode requires TLS, exact client and root allowlists, bearer
authentication, HMAC request signatures, timestamp/nonce replay protection and
idempotency keys for mutations.

Native calls are additionally protected by semantic preconditions learned from
Altium canaries. In particular, Git Update and implicit Push are rejected before
entering the provider when `IVcsProject.GetRepositoryRoot()` reports no
configured upstream. The local-repository canary proved that an unguarded
Update can remain inside the native call indefinitely; `/v1/activity` correctly
reported `active-native-call`, a stale native sample and an unresponsive UI
heartbeat throughout. No CPU heuristic was used to infer its state.

## Acceptance corpus

`fixtures/pcb-acceptance` supplies minimal deterministic cases for two-layer
mixed SMT/THT, high-speed differential/xSignal, and mechanical cutout/slot/
height/variant behavior. These complement the existing library, schematic,
multi-board and native-project fixtures.

## Acceptance

Reliability evidence comes from the maintainers' soak, project-soak,
recovery-replay, worker hot-reload and visual-inspection acceptance runs on a
maintainer Altium host. Those drivers depend on lab designs and are not part of
the public tree; the public checks are `etch check`, the pytest suite and the
native checks in `native/managed-plugin/tests/README.md`.
