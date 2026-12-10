using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace Etch.Plugin;

/// <summary>
/// Operator-governed, in-process handling for unsolicited blocking dialogs.
/// This monitor never calls the Altium object model and never requires focus.
/// </summary>
internal static class DialogPolicyMonitor
{
    private const uint BmClick = 0x00f5;
    private const uint WmClose = 0x0010;
    private const uint WmGetText = 0x000d;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly object Gate = new();
    private static readonly CancellationTokenSource Stop = new();
    private static readonly ConcurrentDictionary<nint, byte> Seen = new();
    private static readonly ConcurrentDictionary<nint, DateTimeOffset> DeniedRetry = new();

    private static bool DeniedRetryDue(nint window)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var stale in DeniedRetry.Keys.Where(handle => !IsWindow(handle)))
            DeniedRetry.TryRemove(stale, out _);
        if (DeniedRetry.TryGetValue(window, out var last) && now - last < TimeSpan.FromSeconds(2))
            return false;
        DeniedRetry[window] = now;
        return true;
    }
    private static readonly ConcurrentDictionary<nint, OwnedDialogExpectation> OwnedWindows = new();
    /// <summary>Native progress windows etch is waiting for (see <see cref="DialogStructuralIdentity.ProgressWindow"/>):
    /// first seen, last structural re-check and the receipt of the wait.</summary>
    private static readonly ConcurrentDictionary<nint, ProgressWait> ProgressWindows = new();
    internal static readonly TimeSpan ProgressWindowTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProgressRecheck = TimeSpan.FromSeconds(2);
    private sealed record ProgressWait(DateTimeOffset FirstSeenUtc, DateTimeOffset LastCheckUtc, string? ReceiptPath, string Title);
    /// <summary>Undeclared windows seen while the running action's dialog session was armed: that session
    /// closes them itself and fails its job (ACTION_DIALOG_UNKNOWN), so they are not latched unless no
    /// refusal receipt of those sessions arrives (see <see cref="ReconsiderRefusalHandoffs"/>).</summary>
    private static readonly ConcurrentDictionary<nint, RefusalHandoff> RefusalHandoffs = new();
    /// <summary>Above the driver's worst case: 15 s bounded settle plus 5 s close wait.</summary>
    internal static readonly TimeSpan RefusalHandoffTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RefusalReceiptGrace = TimeSpan.FromSeconds(2);
    private static DateTimeOffset _refusalPrunedUtc;
    private sealed record RefusalHandoff(DateTimeOffset FirstSeenUtc, DateTimeOffset? GoneUtc, string[] SessionPaths, DialogWindowFingerprint Fingerprint,
        string FingerprintHash, DialogNativeTextEvidence NativeText, string SettleNote);
    private static MainThreadDispatcher? _dispatcher;
    private static DialogPolicyRegistry? _registry;
    private static string? _registryPath;
    private static string? _registrySha256;
    private static string? _configurationError;
    private static DialogIncidentSummary? _lastIncident;
    private static Task? _monitor;
    private static int _hardStop;
    private static int _autoDismissedToday;
    private static int _unknownToday;
    private static int _thresholdStopsToday;
    private static int _crashRecoveryToday;
    private static long _incidentSequence;
    private static long _blockingIncidentSequence;
    private static DialogIncidentSummary? _blockingIncident;

    internal static bool HardStop => Volatile.Read(ref _hardStop) != 0;
    /// <summary>The incident that set the current hard-stop latch (null when not latched); dialog recovery acts only on it.</summary>
    internal static (DialogIncidentSummary Incident, long Sequence)? LatchedIncident
    {
        get
        {
            lock (Gate)
                return HardStop && _blockingIncident is not null ? (_blockingIncident, Interlocked.Read(ref _blockingIncidentSequence)) : null;
        }
    }
    internal static long IncidentSequence => Interlocked.Read(ref _incidentSequence);
    internal static long BlockingIncidentSequence => Interlocked.Read(ref _blockingIncidentSequence);

    internal static void Initialize(MainThreadDispatcher dispatcher)
    {
        lock (Gate)
        {
            _dispatcher = dispatcher;
            if (_monitor is not null)
                return;
            try
            {
                _registryPath = Path.Combine(Path.GetDirectoryName(typeof(DialogPolicyMonitor).Assembly.Location)!, "dialog-policy-registry.json");
                _registry = DialogPolicyRegistry.Load(_registryPath);
                _registrySha256 = HashFile(_registryPath);
                LoadCounters();
            }
            catch (Exception error)
            {
                _configurationError = error.Message;
                Volatile.Write(ref _hardStop, 1);
                AutomationModule.WriteDiagnostic("dialog-policy-config-error", error.ToString());
            }
            _monitor = Task.Factory.StartNew(MonitorLoop, Stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            WriteHealth();
        }
    }

    internal static object HealthSummary(bool includeSensitive = false)
    {
        lock (Gate)
        {
            return new
            {
                schema = "org.etch.dialog-policy-health",
                version = "1.0.0",
                status = _configurationError is not null ? "configuration-error" : HardStop ? "operator-attention" : "ready",
                monitor_running = _monitor is not null && !_monitor.IsCompleted,
                hard_stop = HardStop,
                requires_operator_attention = HardStop,
                registry_sha256 = _registrySha256 is null ? null : "sha256:" + _registrySha256,
                registry_path = includeSensitive ? _registryPath : null,
                policy_count = _registry?.Policies.Length ?? 0,
                text_deny_rule_count = _registry?.TextRules.HardDenylist.Length ?? 0,
                text_safe_ack_rule_count = _registry?.TextRules.SafeAck.Length ?? 0,
                environment_scope = _registry?.Environment.Scope,
                candidate_only = _registry?.Environment.CandidateOnly,
                configuration_error = _configurationError,
                counters = new
                {
                    date_utc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"),
                    auto_dismissed = _autoDismissedToday,
                    unknown = _unknownToday,
                    threshold_stops = _thresholdStopsToday,
                    crash_recovery = _crashRecoveryToday
                },
                progress_windows_waiting = ProgressWindows.Count,
                last_incident = _lastIncident is null ? null : includeSensitive ? _lastIncident : _lastIncident.Redacted(),
                authority = "in-process process-owned HWND/control fingerprints and timeout-bounded window messages; no Altium object model, global input, coordinates, pixels, clipboard or focus"
            };
        }
    }

    /// <summary>Operator clear of the hard-stop latch once no process-owned blocking dialog remains.</summary>
    internal static object Clear()
    {
        lock (Gate)
        {
            if (_configurationError is not null)
                throw new ApiException(409, "DIALOG_POLICY_CONFIGURATION_ERROR", "The dialog policy registry failed to load; fix it and restart Altium.", new
                {
                    error = _configurationError
                });
            var open = FindBlockingDialog();
            if (open != IntPtr.Zero)
                throw new ApiException(409, "DIALOG_STILL_OPEN", "A process-owned blocking dialog is still open; close it in Altium first.", HealthSummary());
            var wasStopped = HardStop;
            Volatile.Write(ref _hardStop, 0);
            WriteHealth();
            return new
            {
                cleared = wasStopped,
                health = HealthSummary()
            };
        }
    }

    private static void MonitorLoop()
    {
        while (!Stop.IsCancellationRequested)
        {
            try
            {
                if (!HardStop && _configurationError is null)
                {
                    ReconsiderOwnedWindows();
                    ReconsiderProgressWindows();
                    ReconsiderRefusalHandoffs();
                    DelegateExpectedPopupMenus();
                    var candidate = FindBlockingDialog();
                    // A denied (license/sign-in/account/365) dialog is re-closed until it is gone,
                    // at most every two seconds; any other window is handled once.
                    if (candidate != IntPtr.Zero && (DialogStructuralIdentity.Denied(ClassName(candidate), WindowText(candidate)) ? DeniedRetryDue(candidate) : Seen.TryAdd(candidate, 0)))
                        Handle(candidate);
                }
            }
            catch (Exception error)
            {
                AutomationModule.WriteDiagnostic("dialog-policy-monitor-error", error.ToString());
                if (!HardStop)
                    Block("DIALOG_POLICY_MONITOR_FAILED", null, null, error.Message);
            }
            Stop.Token.WaitHandle.WaitOne(50);
        }
    }

    private static void Handle(IntPtr window)
    {
        Interlocked.Increment(ref _incidentSequence);
        var observedUtc = DateTimeOffset.UtcNow;
        var registry = _registry ?? throw new InvalidOperationException("Dialog policy registry is unavailable.");
        var stabilizationDeadline = DateTimeOffset.UtcNow.AddSeconds(1);
        DialogWindowFingerprint fingerprint;
        string fingerprintHash;
        DialogPolicy? policy;
        do
        {
            if (!IsWindow(window))
                return;
            fingerprint = CaptureFingerprint(window);
            fingerprintHash = HashFingerprint(fingerprint);
            // Raw hard deny precedes normalization, registry, active-action or lease.
            if (DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title))
            {
                _ = PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
                var deniedCode = DialogStructuralIdentity.DeniedCode(fingerprint.ClassName, fingerprint.Title);
                var denied = WriteIncident(deniedCode == DialogStructuralIdentity.SignInCode ? "blocked-sign-in" : "blocked-account-license", deniedCode, fingerprint, fingerprintHash, null, observedUtc, null,
                    DialogStructuralIdentity.DeniedMessage(fingerprint.ClassName, fingerprint.Title, "Raw form class/title hard deny-list wins over every structural identity and lease; dialog cancelled/closed, item stopped."));
                Block(deniedCode, denied, fingerprint, denied.Reason);
                return;
            }
            // A native progress window (nothing to press) is waited for, never closed or latched.
            if (DialogStructuralIdentity.ProgressWindow(JsonSerializer.SerializeToElement(fingerprint, JsonOptions.Default)))
            {
                var waited = WriteIncident("waiting-progress-window", "DIALOG_PROGRESS_WAIT", fingerprint, fingerprintHash, null, observedUtc, null,
                    $"Native progress window with no input controls; etch waits up to {ProgressWindowTimeout.TotalMinutes:0} minutes for it to close by itself and presses nothing.");
                ProgressWindows[window] = new(observedUtc, DateTimeOffset.UtcNow, waited.ReceiptPath, DialogPrivacy.PublicText(fingerprint.Title));
                lock (Gate)
                    _lastIncident = waited;
                _dispatcher?.PublishHealthEvent("health.dialog.progress_wait", new { receipt_path = waited.ReceiptPath, dialog_title = DialogPrivacy.PublicText(fingerprint.Title) });
                WriteHealth();
                return;
            }
            // A window the running action declared is acknowledged on the first capture that matches it:
            // the registry loop below re-captures for up to a second, and a capture of a large dialog takes
            // seconds, while the action's driver waits for this acknowledgement. Same precedence as before
            // (an action delegation already won over a registry policy); the batch dialog keeps its own path.
            if (fingerprint.ClassName != BatchDialogClass && TryDelegateExpectedActionDialog(window, fingerprint, fingerprintHash, out var earlyEvidence))
            {
                RecordActionDelegation(window, fingerprint, fingerprintHash, observedUtc, earlyEvidence);
                return;
            }
            var structuralPolicies = registry.Policies.Where(value => DialogStructuralIdentity.Matches(
                DialogStructuralIdentity.FromContent(JsonSerializer.SerializeToElement(value.Fingerprint, JsonOptions.Default)),
                JsonSerializer.SerializeToElement(fingerprint, JsonOptions.Default))).ToArray();
            var scopedPolicies = structuralPolicies.Where(value => ValidateContext(value, fingerprint).Allowed).ToArray();
            if (scopedPolicies.Length > 1) throw new InvalidDataException("DIALOG_STRUCTURE_POLICY_AMBIGUOUS");
            policy = scopedPolicies.SingleOrDefault() ?? (structuralPolicies.Length == 1 ? structuralPolicies[0] : null);
            if (policy is not null)
                break;
            Thread.Sleep(25);
        } while (DateTimeOffset.UtcNow < stabilizationDeadline);
        // The action-owned driver can close a dialog while this independent monitor is
        // stabilizing its fingerprint.  Never classify the now-stale HWND (UI Automation then
        // returns ElementNotAvailable and an empty top-level identity) as a new unknown dialog.
        if (!IsWindow(window) || !IsWindowVisible(window))
            return;
        // Delegations first: the action driver is waiting for the acknowledgement, and the advisory
        // native-text capture below can take many seconds on large dialogs (Variant Manager grids).
        if (TryDelegateExpectedBatchDialog(window, ref fingerprint, out var ownedAction))
        {
            fingerprintHash = HashFingerprint(fingerprint);
            var delegatedReceipt = WriteIncident("delegated-active-action", "DIALOG_POLICY_DELEGATED", fingerprint, fingerprintHash, null, observedUtc, null,
                "The exact action-owned IPC batch dialog matched its session, output path, control identity and deadline; its native driver owns closure.");
            lock (Gate)
                _lastIncident = delegatedReceipt;
            _dispatcher?.PublishHealthEvent("health.dialog.delegated", new
            {
                action = "ipc_footprint.batch",
                receipt_path = delegatedReceipt.ReceiptPath,
                fingerprint_sha256 = delegatedReceipt.FingerprintSha256,
                owned_action = ownedAction
            });
            WriteHealth();
            return;
        }
        if (TryDelegateExpectedActionDialog(window, fingerprint, fingerprintHash, out var actionDialogEvidence))
        {
            RecordActionDelegation(window, fingerprint, fingerprintHash, observedUtc, actionDialogEvidence);
            return;
        }
        // Drawing race (C2 Import File before its address band): a window with the EXACT class and
        // normalized title of a profile the CURRENT running action declared, whose structure has not
        // finished drawing, is re-captured every 100 ms for at most 1.5 s; nothing is pressed or
        // closed meanwhile. Undeclared forms, registry-policy windows and anything outside an action
        // never settle; a structure that never becomes a declared one fails closed below, unchanged.
        var settleNote = "";
        if (policy is null)
        {
            var race = new DialogDeclaredSettle(ArmedDeclaredProfiles());
            object? settledEvidence = null;
            var outcome = DialogDeclaredSettle.Run(race, fingerprint,
                () => IsWindow(window) && IsWindowVisible(window) ? CaptureFingerprint(window) : null,
                value => JsonSerializer.SerializeToElement(value, JsonOptions.Default),
                value => TryDelegateExpectedActionDialog(window, value, HashFingerprint(value), out settledEvidence, race.SettleMs(DateTimeOffset.UtcNow), race.TransientStructureSha256),
                () => DateTimeOffset.UtcNow, Thread.Sleep, out fingerprint);
            fingerprintHash = HashFingerprint(fingerprint);
            if (outcome == DialogDeclaredSettle.Outcome.Matched)
            {
                RecordActionDelegation(window, fingerprint, fingerprintHash, observedUtc, settledEvidence);
                return;
            }
            if (outcome == DialogDeclaredSettle.Outcome.Gone || !IsWindow(window) || !IsWindowVisible(window))
                return;
            if (outcome == DialogDeclaredSettle.Outcome.Denied)
            {
                _ = PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
                var deniedCode = DialogStructuralIdentity.DeniedCode(fingerprint.ClassName, fingerprint.Title);
                var denied = WriteIncident(deniedCode == DialogStructuralIdentity.SignInCode ? "blocked-sign-in" : "blocked-account-license", deniedCode, fingerprint, fingerprintHash, null, observedUtc, null,
                    DialogStructuralIdentity.DeniedMessage(fingerprint.ClassName, fingerprint.Title, "Raw form class/title hard deny-list wins over every structural identity and lease; dialog cancelled/closed, item stopped."));
                Block(deniedCode, denied, fingerprint, denied.Reason);
                return;
            }
            if (outcome == DialogDeclaredSettle.Outcome.TimedOut)
                settleNote = $" Declared class/title, but no declared structure after a {DialogDeclaredSettle.Window.TotalMilliseconds:0} ms press-free settle (transient structures {string.Join(", ", race.TransientStructureSha256)}).";
        }
        // Text rules and policy checks read the window's text in process; receipts keep only its count and hash.
        var unownedText = CaptureNativeTextEvidence(window);
        if (!IsWindow(window) || !IsWindowVisible(window))
            return;
        if (policy is null)
        {
            if (_dispatcher?.DialogRunningAction is null)
            {
                // No etch job is running, so this dialog is the operator's own (File > Open,
                // Unsaved Changes, ...). Queued jobs already wait while a popup is visible;
                // latching would only block automation after the operator closed it.
                var idleReceipt = WriteIncident("operator-dialog-idle", "DIALOG_OPERATOR_IDLE", fingerprint, fingerprintHash, null, observedUtc, null,
                    "An unrecognized dialog appeared while no etch job was running; it belongs to the operator. Jobs wait while it is open and nothing is latched.");
                lock (Gate)
                    _lastIncident = idleReceipt;
                WriteHealth();
                return;
            }
            var textRule = EvaluateUnknownTextRules(registry, unownedText, fingerprint, fingerprintHash);
            if (textRule.Denied)
            {
                Interlocked.Increment(ref _unknownToday);
                var deniedReceipt = WriteIncident("blocked-text-denylist", "DIALOG_TEXT_DENYLIST", fingerprint, fingerprintHash, null, observedUtc, null,
                    $"Hard denylist rule {textRule.RuleId} matched captured dialog text; acknowledgement is prohibited.", nativeText: unownedText);
                Block("DIALOG_TEXT_DENYLIST", deniedReceipt, fingerprint, "State-critical dialog text requires operator attention.");
                return;
            }
            if (textRule.SafeAck)
            {
                var textAction = InvokeFingerprintBoundAck(window, fingerprint, textRule.TimeoutMs);
                Interlocked.Increment(ref _autoDismissedToday);
                var textReceipt = WriteIncident("auto-acknowledged-text-rule", "DIALOG_TEXT_SAFE_ACK_APPLIED", fingerprint, fingerprintHash, null, observedUtc, textAction,
                    $"Safe-ack rule {textRule.RuleId} matched its operator-approved fingerprint, active action, candidate-copy marker and text condition after the hard denylist returned no match.", nativeText: unownedText);
                lock (Gate)
                    _lastIncident = textReceipt;
                _dispatcher?.PublishHealthEvent("health.dialog.text_safe_ack", new
                {
                    rule_id = textRule.RuleId,
                    receipt_path = textReceipt.ReceiptPath,
                    fingerprint_sha256 = textReceipt.FingerprintSha256,
                    textAction
                });
                WriteHealth();
                return;
            }
            // The running action's own dialog session closes every undeclared window itself (WM_CLOSE,
            // nothing pressed) and fails its job. Hand the window to that session instead of latching;
            // ReconsiderRefusalHandoffs latches as before when no refusal receipt arrives.
            var armedSessions = ArmedSessionPaths();
            if (armedSessions.Length > 0)
            {
                RefusalHandoffs[window] = new(observedUtc, null, armedSessions, fingerprint, fingerprintHash, unownedText, settleNote);
                return;
            }
            Interlocked.Increment(ref _unknownToday);
            var receipt = WriteIncident("blocked-unknown", "DIALOG_POLICY_UNKNOWN", fingerprint, fingerprintHash, null, observedUtc, null,
                "No exact operator-approved class/title/control fingerprint matched this blocking dialog." + settleNote, nativeText: unownedText);
            Block("DIALOG_POLICY_UNKNOWN", receipt, fingerprint, "Unknown blocking dialog requires operator attention.");
            return;
        }
        if (!registry.Environment.CandidateOnly || registry.Environment.ProductionContentAllowed || policy.Safety.Scope != "candidate-only")
        {
            var receipt = WriteIncident("blocked-scope", "DIALOG_POLICY_SCOPE_NOT_DISPOSABLE", fingerprint, fingerprintHash, policy, observedUtc, null,
                "The policy cannot prove that discarded data is confined to the candidate-only etch host.", nativeText: unownedText);
            Block("DIALOG_POLICY_SCOPE_NOT_DISPOSABLE", receipt, fingerprint, "Data-affecting dialog policy is outside candidate-only scope.");
            return;
        }
        var context = ValidateContext(policy, fingerprint);
        if (!context.Allowed)
        {
            var receipt = WriteIncident("blocked-context", "DIALOG_POLICY_CONTEXT_MISMATCH", fingerprint, fingerprintHash, policy, observedUtc, null,
                "The exact dialog fingerprint appeared outside its operator-approved crash/startup context.", context, unownedText);
            Block("DIALOG_POLICY_CONTEXT_MISMATCH", receipt, fingerprint, context.Reason);
            return;
        }
        var priorToday = CountToday(policy.Id);
        if (priorToday >= policy.DailyThreshold)
        {
            Interlocked.Increment(ref _thresholdStopsToday);
            if (policy.Category == "crash-recovery")
                Interlocked.Increment(ref _crashRecoveryToday);
            var receipt = WriteIncident("blocked-threshold", "DIALOG_POLICY_DAILY_THRESHOLD_EXCEEDED", fingerprint, fingerprintHash, policy, observedUtc, null,
                $"Occurrence {priorToday + 1} exceeds the declared daily threshold {policy.DailyThreshold}.", nativeText: unownedText);
            Block("DIALOG_POLICY_DAILY_THRESHOLD_EXCEEDED", receipt, fingerprint, "Dialog recurrence threshold requires operator attention.");
            return;
        }

        if (policy.Action.Kind == "delegate-active-action")
        {
            var delegatedReceipt = WriteIncident("delegated-active-action", "DIALOG_POLICY_DELEGATED", fingerprint, fingerprintHash, policy, observedUtc, null,
                "The exact operator-approved active action owns this dialog and must close it within its own bounded transaction.", context, unownedText);
            lock (Gate)
                _lastIncident = delegatedReceipt;
            _dispatcher?.PublishHealthEvent("health.dialog.delegated", new
            {
                policy_id = policy.Id,
                policy_category = policy.Category,
                receipt_path = delegatedReceipt.ReceiptPath,
                fingerprint_sha256 = delegatedReceipt.FingerprintSha256
            });
            WriteHealth();
            return;
        }

        var action = InvokePolicy(window, fingerprint, policy);
        Interlocked.Increment(ref _autoDismissedToday);
        if (policy.Category == "crash-recovery")
            Interlocked.Increment(ref _crashRecoveryToday);
        var result = WriteIncident("auto-dismissed", "DIALOG_POLICY_APPLIED", fingerprint, fingerprintHash, policy, observedUtc, action,
            "The exact operator-approved policy was applied and native window disappearance was verified.", context, unownedText);
        lock (Gate)
            _lastIncident = result;
        _dispatcher?.PublishHealthEvent("health.dialog.auto_dismissed", new
        {
            policy_id = policy.Id,
            policy_category = policy.Category,
            receipt_path = result.ReceiptPath,
            fingerprint_sha256 = result.FingerprintSha256,
            crash_counter_today = _crashRecoveryToday,
            action
        });
        WriteHealth();
    }

    private static void RecordActionDelegation(IntPtr window, DialogWindowFingerprint fingerprint, string fingerprintHash, DateTimeOffset observedUtc, object? evidence)
    {
        // No native-text walk here: receipts never carry window text, and on a large dialog (a 76-row rule
        // selector) that walk kept this single monitor thread busy while the driver's next dialog waited for
        // its own acknowledgement.
        var delegatedReceipt = WriteIncident("delegated-active-action", "DIALOG_POLICY_DELEGATED", fingerprint, fingerprintHash, null, observedUtc, null,
            "The exact action-owned dialog fingerprint and declared control pair matched the active per-action allow-list; the action driver owns the declared control and closure.",
            invokedControl: DialogInvokedControl.FromDelegationEvidence(evidence));
        lock (Gate)
            _lastIncident = delegatedReceipt;
        _dispatcher?.PublishHealthEvent("health.dialog.delegated", new
        {
            action = _dispatcher.DialogRunningAction,
            receipt_path = delegatedReceipt.ReceiptPath,
            fingerprint_sha256 = delegatedReceipt.FingerprintSha256,
            owned_action = evidence
        });
        WriteHealth();
    }

    private static readonly ConcurrentDictionary<nint, DateTimeOffset> PopupAttempts = new();

    /// <summary>
    /// Popup menus of a non-modal editor (for example the multi-board assembly editor's Edit menu)
    /// leave their owner enabled, so <see cref="FindBlockingDialog"/> never offers them. While an
    /// action runs, offer each visible popup menu to the exact per-action delegation check (at most
    /// every 200 ms per window). Only a declared structure and control can be acknowledged; anything
    /// else is left alone here, because a non-blocking popup is not an incident: the action's own
    /// driver closes undeclared windows, and popups outside a job belong to the operator.
    /// </summary>
    private static void DelegateExpectedPopupMenus()
    {
        if (string.IsNullOrWhiteSpace(_dispatcher?.DialogRunningAction))
            return;
        foreach (var stale in PopupAttempts.Keys.Where(handle => !IsWindow(handle)))
            PopupAttempts.TryRemove(stale, out _);
        var processId = (uint)Environment.ProcessId;
        var popups = new List<IntPtr>();
        _ = EnumWindows((window, ignored) =>
        {
            _ = GetWindowThreadProcessId(window, out var ownerProcessId);
            if (ownerProcessId == processId && IsWindowVisible(window) && DialogStructuralIdentity.IsMenuWindow(ClassName(window)))
                popups.Add(window);
            return true;
        }, IntPtr.Zero);
        foreach (var window in popups)
        {
            if (OwnedWindows.ContainsKey(window) || Seen.ContainsKey(window))
                continue;
            var now = DateTimeOffset.UtcNow;
            if (PopupAttempts.TryGetValue(window, out var last) && now - last < TimeSpan.FromMilliseconds(200))
                continue;
            PopupAttempts[window] = now;
            var fingerprint = CaptureFingerprint(window);
            if (DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title))
                continue;
            var fingerprintHash = HashFingerprint(fingerprint);
            if (TryDelegateExpectedActionDialog(window, fingerprint, fingerprintHash, out var evidence))
            {
                Seen.TryAdd(window, 0);
                RecordActionDelegation(window, fingerprint, fingerprintHash, now, evidence);
            }
        }
    }

    private const string BatchDialogClass = "TForm_FootprintWizardBatch";

    private static bool TryDelegateExpectedBatchDialog(IntPtr window, ref DialogWindowFingerprint fingerprint, out object? evidence)
    {
        evidence = null;
        if (fingerprint.ClassName != BatchDialogClass || fingerprint.Title != "IPC® Footprints Batch generator")
            return false;
        var root = Path.Combine(ServerConfig.Root, "ipc-batch-dialog-expectations");
        if (!Directory.Exists(root))
            return false;
        var active = new List<(string Path, string SessionId, string OutputDirectory, DateTimeOffset DeadlineUtc)>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var value = document.RootElement;
                if (value.GetProperty("schema").GetString() != "org.etch.ipc-batch-dialog-expectation" || value.GetProperty("version").GetString() != "1.0.0" || value.GetProperty("action").GetString() != "ipc_footprint.batch" || value.GetProperty("process_id").GetInt32() != Environment.ProcessId || !value.GetProperty("candidate_only").GetBoolean())
                    continue;
                var deadline = value.GetProperty("deadline_utc").GetDateTimeOffset();
                if (deadline <= DateTimeOffset.UtcNow)
                    continue;
                var outputDirectory = Path.GetFullPath(value.GetProperty("output_directory").GetString() ?? "");
                var candidateRoot = Path.GetFullPath(Path.Combine(EtchPaths.RootFor(outputDirectory), "canaries")).TrimEnd('\\') + "\\";
                if (!outputDirectory.StartsWith(candidateRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                active.Add((path, value.GetProperty("session_id").GetString() ?? "", outputDirectory, deadline));
            }
            catch { }
        }
        if (active.Count != 1)
            return false;
        var expectation = active[0];
        var settleDeadline = DateTimeOffset.UtcNow.AddSeconds(2);
        DialogAutomationFingerprint? output = null;
        while (DateTimeOffset.UtcNow < settleDeadline)
        {
            var byId = fingerprint.AutomationElements.Where(value => !string.IsNullOrWhiteSpace(value.AutomationId)).GroupBy(value => value.AutomationId, StringComparer.Ordinal).ToDictionary(value => value.Key, value => value.First(), StringComparer.Ordinal);
            if (fingerprint.AutomationStatus == "ok" && byId.TryGetValue("DirectoryEdit_OutputFolder", out output) && byId.ContainsKey("Button_StartStop") && byId.ContainsKey("Button_Close") && byId.ContainsKey("CheckBox_GenerateSTEPModel"))
            {
                try
                {
                    var observed = Path.GetFullPath(output.Name);
                    if (string.Equals(observed.TrimEnd('\\'), expectation.OutputDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        break;
                }
                catch { }
            }
            Thread.Sleep(25);
            if (!IsWindow(window))
                return false;
            fingerprint = CaptureFingerprint(window);
            output = null;
        }
        if (output is null)
            return false;
        try
        {
            if (!string.Equals(Path.GetFullPath(output.Name).TrimEnd('\\'), expectation.OutputDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        catch { return false; }
        OwnedWindows[window] = new(expectation.Path, DateTimeOffset.UtcNow);
        evidence = new
        {
            session_id = expectation.SessionId,
            window_handle = window.ToInt64(),
            output_directory = expectation.OutputDirectory,
            deadline_utc = expectation.DeadlineUtc,
            expectation_sha256 = "sha256:" + HashFile(expectation.Path),
            required_controls = new[] { "DirectoryEdit_OutputFolder", "Button_StartStop", "Button_Close", "CheckBox_GenerateSTEPModel" }
        };
        return true;
    }

    /// <summary>
    /// Independent confirmation for <see cref="ActionDialogPolicy"/>: when the running action declared
    /// exactly this dialog structure (and a unique named control in it), write the per-window
    /// delegation acknowledgement the action driver waits for before it presses anything.
    /// </summary>
    /// <summary>An expectation file armed by the running action of this exact process, not expired.</summary>
    private static bool ArmedExpectation(JsonElement value, string running) =>
        value.GetProperty("schema").GetString() == "org.etch.action-dialog-expectation" && value.GetProperty("version").GetString() == "3.0.0" &&
        value.GetProperty("process_id").GetInt32() == Environment.ProcessId && value.GetProperty("process_started_utc").GetDateTimeOffset() == ProcessStartedUtc &&
        value.GetProperty("action").GetString() == running && value.GetProperty("expires_utc").GetDateTimeOffset() > DateTimeOffset.UtcNow;

    /// <summary>Every structural profile (declared and audited variants) that the CURRENT running
    /// action's armed expectations declare, under the same validation as delegation. Only their
    /// exact class and normalized title qualify a window for the drawing-race settle.</summary>
    private static DialogStructuralIdentity.Profile[] ArmedDeclaredProfiles()
    {
        var root = Path.Combine(ServerConfig.Root, "action-dialog-expectations");
        var running = _dispatcher?.DialogRunningAction;
        if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(running)) return [];
        var profiles = new List<DialogStructuralIdentity.Profile>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (path.Contains(".delegated-", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                if (!ArmedExpectation(document.RootElement, running)) continue;
                foreach (var allowed in document.RootElement.GetProperty("allow_list").EnumerateArray())
                {
                    var declared = DialogStructuralIdentity.Decode(allowed.GetProperty("structural_identity"));
                    if (allowed.GetProperty("dialog_class").GetString() != declared.ClassName || DialogStructuralIdentity.NormalizeTitle(allowed.GetProperty("dialog_title").GetString() ?? "", declared) != declared.NormalizedTitle)
                        continue;
                    var variants = allowed.TryGetProperty("structural_identity_variants", out var listed) ? listed.EnumerateArray().Select(DialogStructuralIdentity.Decode).ToArray() : [];
                    if (variants.Any(variant => variant.ClassName != declared.ClassName || variant.NormalizedTitle != declared.NormalizedTitle))
                        continue;
                    profiles.Add(declared);
                    profiles.AddRange(variants);
                }
            }
            catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException) { }
        }
        return profiles.ToArray();
    }

    /// <summary>Expectation files of dialog sessions the CURRENT running action has armed (any allow-list).</summary>
    private static string[] ArmedSessionPaths()
    {
        var root = Path.Combine(ServerConfig.Root, "action-dialog-expectations");
        var running = _dispatcher?.DialogRunningAction;
        if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(running)) return [];
        var sessions = new List<string>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (path.Contains(".delegated-", StringComparison.Ordinal) || path.Contains(".refused-", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                if (ArmedExpectation(document.RootElement, running)) sessions.Add(path);
            }
            catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        }
        return sessions.ToArray();
    }

    private static bool TryDelegateExpectedActionDialog(IntPtr window, DialogWindowFingerprint fingerprint, string fingerprintHash, out object? evidence, int? settleMs = null, string[]? transientStructures = null)
    {
        evidence = null;
        var root = Path.Combine(ServerConfig.Root, "action-dialog-expectations");
        if (!Directory.Exists(root)) return false;
        var running = _dispatcher?.DialogRunningAction;
        if (string.IsNullOrWhiteSpace(running)) return false;
        if (DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title)) return false;
        // A WinForms form is matched only on a settled capture (two equal captures >= 250 ms apart).
        if (DialogStructuralIdentity.IsWinFormsForm(fingerprint.ClassName))
        {
            if (!WinFormsSettle.Run<DialogWindowFingerprint>(fingerprint, () => IsWindow(window) && IsWindowVisible(window) ? CaptureFingerprint(window) : null,
                    value => JsonSerializer.SerializeToElement(value, JsonOptions.Default), () => DateTimeOffset.UtcNow, Thread.Sleep, out var settled))
                return false;
            fingerprint = settled;
            fingerprintHash = HashFingerprint(settled);
            if (DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title)) return false;
        }
        var content = JsonSerializer.SerializeToElement(fingerprint, JsonOptions.Default);
        var matches = new List<(string Path, string SessionId, DateTimeOffset ExpiresUtc, DialogStructuralIdentity.Profile Identity, string ControlClass, string ControlText, string Alias)>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (path.Contains(".delegated-", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var value = document.RootElement;
                var expires = value.GetProperty("expires_utc").GetDateTimeOffset();
                if (!ArmedExpectation(value, running))
                    continue;
                var sessionId = value.GetProperty("session_id").GetString() ?? "";
                foreach (var allowed in value.GetProperty("allow_list").EnumerateArray())
                {
                    var declared = DialogStructuralIdentity.Decode(allowed.GetProperty("structural_identity"));
                    var title = allowed.GetProperty("dialog_title").GetString() ?? "";
                    if (allowed.GetProperty("dialog_class").GetString() != declared.ClassName || DialogStructuralIdentity.NormalizeTitle(title, declared) != declared.NormalizedTitle)
                        continue;
                    // Audited variants of the same dialog (same class and title) identify it as well.
                    var variants = allowed.TryGetProperty("structural_identity_variants", out var listed)
                        ? listed.EnumerateArray().Select(DialogStructuralIdentity.Decode).ToArray() : [];
                    if (variants.Any(variant => variant.ClassName != declared.ClassName || variant.NormalizedTitle != declared.NormalizedTitle))
                        continue;
                    var identity = new[] { declared }.Concat(variants).FirstOrDefault(profile => DialogStructuralIdentity.Matches(profile, content));
                    if (identity is null)
                        continue;
                    var controlClass = allowed.GetProperty("control_class").GetString() ?? "";
                    var controlText = allowed.GetProperty("control_text").GetString() ?? "";
                    var route = allowed.TryGetProperty("activation", out var activation) ? activation.GetString() : null;
                    var declaredCount = route is "UiaInvoke" or "MenuItemMouse"
                        ? fingerprint.AutomationElements.Count(element => (route == "MenuItemMouse"
                            ? DialogStructuralIdentity.IsMenuItemTarget(fingerprint.ClassName, element.ControlType)
                            : DialogStructuralIdentity.IsUiaInvokeTarget(fingerprint.ClassName, element.ControlType)) && DialogStructuralIdentity.SameControlClass(element.ClassName, controlClass) && element.Name == controlText)
                        : fingerprint.Controls.Count(control => DialogStructuralIdentity.SameControlClass(control.ClassName, controlClass) && control.Text == controlText);
                    if (declaredCount != 1)
                        continue;
                    // A declared menu is identified by its complete entry list, so its other entries
                    // (for example "Delete Rule...") are never text-checked. The entry etch presses
                    // is: one matching the hard denylist is never acknowledged, and the menu then
                    // falls through to the unknown-dialog path, where the denylist blocks it.
                    if (DialogStructuralIdentity.IsMenuWindow(fingerprint.ClassName) && TextDenied(controlText))
                        continue;
                    matches.Add((path, sessionId, expires, identity, controlClass, controlText, allowed.GetProperty("identity_alias").GetString() ?? ""));
                }
            }
            catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException) { }
        }
        // Exactly one expectation file and one structure may claim the window.
        if (matches.Count == 0 || matches.Select(item => (item.Path, item.Identity.Sha256)).Distinct().Count() != 1) return false;
        var match = matches[0];
        AtomicWrite(match.Path + ".delegated-" + window.ToInt64().ToString() + ".json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "org.etch.action-dialog-delegation",
            version = "3.0.0",
            process_id = Environment.ProcessId,
            process_started_utc = ProcessStartedUtc,
            session_id = match.SessionId,
            action = running,
            window_handle = window.ToInt64(),
            fingerprint_sha256 = "sha256:" + fingerprintHash,
            structural_identity_sha256 = match.Identity.Sha256,
            allowed_controls = matches.Select(item => new { control_class = item.ControlClass, control_text = item.ControlText }).Distinct().ToArray(),
            expires_utc = match.ExpiresUtc,
            delegated_utc = DateTimeOffset.UtcNow,
            settle_ms = settleMs,
            transient_structure_sha256 = transientStructures
        }, JsonOptions.Indented));
        OwnedWindows[window] = new(match.Path, DateTimeOffset.UtcNow);
        evidence = new { expectation_path = match.Path, action = running, structural_identity_sha256 = match.Identity.Sha256,
            content_fingerprint_sha256 = "sha256:" + fingerprintHash, declared_aliases = matches.Select(item => item.Alias).Distinct().ToArray(), window_handle = window.ToInt64(), lease = "until-window-close-or-action-end",
            settle_ms = settleMs, transient_structure_sha256 = transientStructures };
        return true;
    }

    private static readonly DateTimeOffset ProcessStartedUtc = new(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());

    /// <summary>Forget progress windows that closed; re-check the structure of open ones every
    /// <see cref="ProgressRecheck"/> (one that changed is handed back to normal classification);
    /// latch a hard stop when one stays open longer than <see cref="ProgressWindowTimeout"/>.</summary>
    private static void ReconsiderProgressWindows()
    {
        foreach (var (window, wait) in ProgressWindows.ToArray())
        {
            if (!IsWindow(window) || !IsWindowVisible(window))
            {
                ProgressWindows.TryRemove(window, out _);
                Seen.TryRemove(window, out _);
                continue;
            }
            var now = DateTimeOffset.UtcNow;
            if (now - wait.FirstSeenUtc > ProgressWindowTimeout)
            {
                ProgressWindows.TryRemove(window, out _);
                var fingerprint = CaptureFingerprint(window);
                var receipt = WriteIncident("blocked-progress-timeout", "DIALOG_PROGRESS_TIMEOUT", fingerprint, HashFingerprint(fingerprint), null, wait.FirstSeenUtc, null,
                    $"The native progress window '{wait.Title}' stayed open longer than {ProgressWindowTimeout.TotalMinutes:0} minutes.");
                Block("DIALOG_PROGRESS_TIMEOUT", receipt, fingerprint, receipt.Reason);
                continue;
            }
            if (now - wait.LastCheckUtc < ProgressRecheck) continue;
            var current = CaptureFingerprint(window);
            if (DialogStructuralIdentity.ProgressWindow(JsonSerializer.SerializeToElement(current, JsonOptions.Default)))
                ProgressWindows[window] = wait with { LastCheckUtc = now };
            else
            {
                ProgressWindows.TryRemove(window, out _);
                Seen.TryRemove(window, out _);   // classified again from scratch on the next pass
            }
        }
    }

    /// <summary>Resolve parked undeclared windows: a valid refusal receipt of an armed session (window
    /// closed by that session, job failed) is recorded without latching; no receipt within
    /// <see cref="RefusalHandoffTimeout"/>, none within <see cref="RefusalReceiptGrace"/> after the window
    /// went away, or a window still open after its sessions ended latches DIALOG_POLICY_UNKNOWN as before.</summary>
    private static void ReconsiderRefusalHandoffs()
    {
        PruneRefusalReceipts();
        foreach (var (window, handoff) in RefusalHandoffs.ToArray())
        {
            var now = DateTimeOffset.UtcNow;
            var open = IsWindow(window) && IsWindowVisible(window);
            if (open && DialogStructuralIdentity.Denied(ClassName(window), WindowText(window)))
            {
                // Handle's raw deny path cancels it and latches; a handoff never covers a denied window.
                RefusalHandoffs.TryRemove(window, out _);
                Seen.TryRemove(window, out _);
                continue;
            }
            if (!open && TryRefusalReceipt(window, handoff))
            {
                RefusalHandoffs.TryRemove(window, out _);
                Seen.TryRemove(window, out _);
                var refused = WriteIncident("refused-by-action", "DIALOG_POLICY_ACTION_REFUSED", handoff.Fingerprint, handoff.FingerprintHash, null, handoff.FirstSeenUtc, null,
                    "The running action's own dialog session closed this undeclared window without pressing anything and failed its job (ACTION_DIALOG_UNKNOWN); nothing is latched.",
                    nativeText: handoff.NativeText);
                lock (Gate)
                    _lastIncident = refused;
                _dispatcher?.PublishHealthEvent("health.dialog.action_refused", new { receipt_path = refused.ReceiptPath, fingerprint_sha256 = refused.FingerprintSha256 });
                WriteHealth();
                continue;
            }
            if (!open && handoff.GoneUtc is null)
            {
                RefusalHandoffs[window] = handoff with { GoneUtc = now };
                continue;
            }
            var expired = now - handoff.FirstSeenUtc > RefusalHandoffTimeout || (handoff.GoneUtc is { } gone && now - gone > RefusalReceiptGrace) ||
                (open && !handoff.SessionPaths.Any(File.Exists));
            if (!expired) continue;
            RefusalHandoffs.TryRemove(window, out _);
            if (!open) Seen.TryRemove(window, out _);
            Interlocked.Increment(ref _unknownToday);
            var receipt = WriteIncident("blocked-unknown", "DIALOG_POLICY_UNKNOWN", handoff.Fingerprint, handoff.FingerprintHash, null, handoff.FirstSeenUtc, null,
                "No exact operator-approved class/title/control fingerprint matched this blocking dialog, and no armed action dialog session reported closing it." + handoff.SettleNote,
                nativeText: handoff.NativeText);
            Block("DIALOG_POLICY_UNKNOWN", receipt, handoff.Fingerprint, "Unknown blocking dialog requires operator attention.");
            return;   // latched: the monitor loop handles nothing more until an operator clear
        }
    }

    /// <summary>A refusal receipt of one of the handoff's sessions for this exact window and episode; consumed on match.</summary>
    private static bool TryRefusalReceipt(nint window, RefusalHandoff handoff)
    {
        foreach (var session in handoff.SessionPaths)
        {
            var candidate = session + ".refused-" + window.ToInt64().ToString() + ".json";
            try
            {
                bool valid;
                using (var document = JsonDocument.Parse(File.ReadAllBytes(candidate)))
                {
                    var root = document.RootElement;
                    valid = root.GetProperty("schema").GetString() == "org.etch.action-dialog-refusal" && root.GetProperty("version").GetString() == "1.0.0" &&
                        root.GetProperty("process_id").GetInt32() == Environment.ProcessId &&
                        root.GetProperty("process_started_utc").GetDateTimeOffset() == ProcessStartedUtc &&
                        root.GetProperty("session_id").GetString() == Path.GetFileNameWithoutExtension(session) &&
                        root.GetProperty("window_handle").GetInt64() == window.ToInt64() &&
                        root.GetProperty("class_name").GetString() == handoff.Fingerprint.ClassName &&
                        root.GetProperty("closed").GetBoolean() &&
                        root.GetProperty("closed_utc").GetDateTimeOffset() >= handoff.FirstSeenUtc;
                }
                if (!valid) continue;
                try { File.Delete(candidate); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        }
        return false;
    }

    /// <summary>Delete refusal receipts no handoff consumed (the session closed the window before the
    /// monitor classified it), at most once a minute, once they are older than two handoff timeouts.</summary>
    private static void PruneRefusalReceipts()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _refusalPrunedUtc < TimeSpan.FromMinutes(1)) return;
        _refusalPrunedUtc = now;
        var root = Path.Combine(ServerConfig.Root, "action-dialog-expectations");
        if (!Directory.Exists(root)) return;
        foreach (var path in Directory.EnumerateFiles(root, "*.refused-*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (now - File.GetLastWriteTimeUtc(path) > RefusalHandoffTimeout * 2) File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void ReconsiderOwnedWindows()
    {
        foreach (var item in OwnedWindows.ToArray())
        {
            if (!IsWindow(item.Key) || !IsWindowVisible(item.Key))
            {
                OwnedWindows.TryRemove(item.Key, out _);
                Seen.TryRemove(item.Key, out _);
                continue;
            }
            if (File.Exists(item.Value.ExpectationPath) || DateTimeOffset.UtcNow - item.Value.DelegatedUtc < TimeSpan.FromSeconds(2))
                continue;
            OwnedWindows.TryRemove(item.Key, out _);
            Seen.TryRemove(item.Key, out _);
        }
    }

    private static DialogPolicyContextResult ValidateContext(DialogPolicy policy, DialogWindowFingerprint fingerprint)
    {
        var context = policy.Context;
        var age = (DateTimeOffset.Now - new DateTimeOffset(Process.GetCurrentProcess().StartTime)).TotalSeconds;
        if (context.Mode == "active-action")
        {
            var running = _dispatcher?.DialogRunningAction;
            var actionMatch = DialogPolicyActionPattern.Matches(context.RequiredActiveAction, running);
            if (!actionMatch)
                return new(false, "active-action", "The dialog did not occur inside the exact operator-approved native action family.", age, null);
            if (string.IsNullOrWhiteSpace(context.CanaryActiveMarker) || !File.Exists(context.CanaryActiveMarker))
                return new(false, "active-action-marker", "The native action did not arm its bounded dialog expectation marker.", age, null);
            if (policy.Action.Kind != "delegate-active-action" && fingerprint.Controls.Count(value => value.ClassName.Contains("Btn", StringComparison.OrdinalIgnoreCase)) != 1)
                return new(false, "button-cardinality", "The dialog is not the approved single-acknowledgement shape.", age, null);
            return new(true, "active-action", "Exact active action and bounded dialog expectation marker were verified.", age, null);
        }
        if (context.Mode == "armed-action")
        {
            if (string.IsNullOrWhiteSpace(context.CanaryActiveMarker) || !File.Exists(context.CanaryActiveMarker))
                return new(false, "armed-action-marker", "The native action did not leave its bounded dialog expectation marker armed.", age, null);
            try
            {
                using var marker = JsonDocument.Parse(File.ReadAllBytes(context.CanaryActiveMarker));
                var root = marker.RootElement;
                var action = root.TryGetProperty("action", out var actionValue) ? actionValue.GetString() : null;
                var processId = root.TryGetProperty("process_id", out var processValue) ? processValue.GetInt32() : -1;
                var candidateOnly = root.TryGetProperty("candidate_only", out var candidateValue) && candidateValue.GetBoolean();
                var expires = root.TryGetProperty("expires_utc", out var expiresValue) ? expiresValue.GetDateTimeOffset() : DateTimeOffset.MinValue;
                var actionMatch = DialogPolicyActionPattern.Matches(context.RequiredActiveAction, action);
                if (!actionMatch || processId != Environment.ProcessId || !candidateOnly || expires <= DateTimeOffset.UtcNow)
                    return new(false, "armed-action-token", "The bounded dialog marker did not match the exact action, process, candidate scope, or expiry contract.", age, null);
                return new(true, "armed-action", "Exact short-lived candidate action token and dialog expectation marker were verified.", age, null);
            }
            catch (Exception error) { return new(false, "armed-action-marker-invalid", "The bounded dialog marker was not valid canonical JSON: " + error.Message, age, null); }
        }
        if (age > context.MaximumProcessAgeSeconds)
            return new(false, "process-age", "Dialog appeared outside the approved startup window.", age, null);
        if (fingerprint.Controls.Count(value => value.ClassName.Contains("Btn", StringComparison.OrdinalIgnoreCase)) != 1)
            return new(false, "button-cardinality", "The dialog is not the approved single-acknowledgement shape.", age, null);
        if (File.Exists(context.CanaryActiveMarker))
            return new(true, "fixed-canary", "The explicit candidate-only startup canary marker is active.", age, null);
        if (context.RequireDispatcherIdle && !(_dispatcher?.DialogIsIdle ?? false))
            return new(false, "dispatcher-busy", "A native job was running or queued when the dialog appeared.", age, null);
        try
        {
            var bytes = File.ReadAllBytes(context.WatchdogStatePath);
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            using var document = JsonDocument.Parse(bytes.AsMemory(offset));
            var events = document.RootElement.GetProperty("events").EnumerateArray().ToArray();
            var launchIndex = Array.FindLastIndex(events, value => value.TryGetProperty("kind", out var kind) && kind.GetString() == "launched" && value.GetProperty("details").GetProperty("altium_process_id").GetInt32() == Environment.ProcessId);
            if (launchIndex <= 0 || events[launchIndex - 1].GetProperty("kind").GetString() != context.RequiredPriorWatchdogEvent)
                return new(false, "watchdog-lineage", "The current process was not launched immediately after the required unexpected-exit event.", age, launchIndex < 0 ? null : events[launchIndex].GetProperty("utc").GetString());
            return new(true, "watchdog-crash-recovery", "Exact watchdog unexpected-exit to current-process launch lineage was verified.", age, events[launchIndex].GetProperty("utc").GetString());
        }
        catch (Exception error) { return new(false, "watchdog-unavailable", "Crash lineage could not be proven: " + error.Message, age, null); }
    }

    private static DialogTextRuleResult EvaluateUnknownTextRules(DialogPolicyRegistry registry, DialogNativeTextEvidence nativeText, DialogWindowFingerprint fingerprint, string fingerprintHash)
    {
        var fields = nativeText.Elements.SelectMany(value => new[] { value.Name, value.HelpText, value.ItemStatus, value.Value, value.Text, value.LegacyName, value.LegacyValue, value.LegacyDescription, value.LegacyHelp, value.LegacyDefaultAction })
            .Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        var captured = string.Join("\n", fields);
        foreach (var rule in registry.TextRules.HardDenylist)
            if (rule.Patterns.Any(pattern => DialogTextMatch.Deny(captured, pattern)))
                return new(true, false, rule.Id, 0);
        var buttons = fingerprint.Controls.Where(value => value.ClassName.Contains("Btn", StringComparison.OrdinalIgnoreCase) || value.ClassName.Contains("Button", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (buttons.Length != 1)
            return new(false, false, "", 0);
        var semantic = nativeText.Elements.Where(value => value.Path != "root" && !value.ControlType.Contains("Button", StringComparison.OrdinalIgnoreCase))
            .SelectMany(value => new[] { value.HelpText, value.ItemStatus, value.Value, value.Text, value.LegacyValue, value.LegacyDescription, value.LegacyHelp })
            .Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        var semanticText = string.Join("\n", semantic);
        var running = _dispatcher?.DialogRunningAction;
        foreach (var rule in registry.TextRules.SafeAck)
        {
            if (!rule.FingerprintSha256.Any(alias => DialogStructuralIdentity.Matches(DialogStructuralIdentity.Require(alias), JsonSerializer.SerializeToElement(fingerprint, JsonOptions.Default))))
                continue;
            if (string.IsNullOrWhiteSpace(running) || !rule.RequiredActions.Contains(running, StringComparer.Ordinal))
                continue;
            if (!ValidateCandidateMarker(rule.MarkerPath, running))
                continue;
            if ((rule.AllowEmpty && semantic.Length == 0) || rule.InformationalPatterns.Any(pattern => DialogTextMatch.Allow(semanticText, pattern)))
                return new(false, true, rule.Id, rule.TimeoutMs);
        }
        return new(false, false, "", 0);
    }

    private static bool ValidateCandidateMarker(string path, string action)
    {
        try
        {
            using var marker = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = marker.RootElement;
            var candidatePath = root.GetProperty("path").GetString() ?? "";
            var candidateRoot = Path.GetFullPath(EtchPaths.RootFor(candidatePath)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return root.GetProperty("schema").GetString() == "org.etch.candidate-library-dialog-token" && root.GetProperty("action").GetString() == action &&
                root.GetProperty("process_id").GetInt32() == Environment.ProcessId && root.GetProperty("candidate_only").GetBoolean() && root.GetProperty("expires_utc").GetDateTimeOffset() > DateTimeOffset.UtcNow &&
                Path.GetFullPath(candidatePath).StartsWith(candidateRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(candidatePath);
        }
        catch { return false; }
    }

    /// <summary>True when <paramref name="value"/> matches a hard denylist rule, or no registry is loaded.</summary>
    private static bool TextDenied(string value) =>
        _registry is not { } registry || registry.TextRules.HardDenylist.Any(rule => rule.Patterns.Any(pattern => DialogTextMatch.Deny(value, pattern)));

    private static DialogActionResult InvokeFingerprintBoundAck(IntPtr window, DialogWindowFingerprint fingerprint, int timeoutMs)
    {
        if (DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title)) throw new InvalidDataException("ACTION_DIALOG_SIGNIN_LICENSE_DENIED");
        var control = fingerprint.Controls.Single(value => value.ClassName.Contains("Btn", StringComparison.OrdinalIgnoreCase) || value.ClassName.Contains("Button", StringComparison.OrdinalIgnoreCase));
        var handle = ResolveControl(window, control.Path);
        if (handle == IntPtr.Zero)
            throw new InvalidDataException("The fingerprint-bound acknowledgement control handle is unavailable.");
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        var clicked = SendMessageTimeout(handle, BmClick, UIntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, (uint)Math.Min(timeoutMs, 1000), out _) != IntPtr.Zero;
        if (clicked && WaitClosed(window, deadline))
            return new("text-rule-button-message", "BM_CLICK", control.Path, control.ControlId, control.Text, true, false, timeoutMs);
        var closePosted = PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
        var closed = closePosted && WaitClosed(window, DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs));
        if (!closed)
            throw new InvalidOperationException("The fingerprint-bound acknowledgement did not close before its bounded timeout.");
        return new("text-rule-fallback-close", "WM_CLOSE", control.Path, control.ControlId, control.Text, clicked, true, timeoutMs);
    }

    private static DialogActionResult InvokePolicy(IntPtr window, DialogWindowFingerprint fingerprint, DialogPolicy policy)
    {
        var expected = policy.Action;
        fingerprint = CaptureFingerprint(window);
        if (DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title)) throw new InvalidDataException("ACTION_DIALOG_SIGNIN_LICENSE_DENIED");
        var named = fingerprint.Controls.Where(value => value.ClassName == expected.ControlClass && value.Text == expected.ControlText && (expected.ControlId is null || value.ControlId == expected.ControlId)).ToArray();
        var control = named.Length == 1 ? named[0] : null;
        if (control is null)
            throw new InvalidDataException("The matched fingerprint does not contain the policy-bound action control.");
        var handle = ResolveControl(window, control.Path);
        if (handle == IntPtr.Zero)
            throw new InvalidDataException("The policy-bound action control handle is unavailable.");
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(expected.TimeoutMs);
        var clickDelivered = SendMessageTimeout(handle, BmClick, UIntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, (uint)Math.Min(expected.TimeoutMs, 1000), out _) != IntPtr.Zero;
        if (clickDelivered && WaitClosed(window, deadline))
            return new("button-message", "BM_CLICK", control.Path, control.ControlId, control.Text, true, false, expected.TimeoutMs);
        var closePosted = PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
        var closed = closePosted && WaitClosed(window, DateTimeOffset.UtcNow.AddMilliseconds(expected.TimeoutMs));
        if (!closed)
        {
            var receipt = WriteIncident("blocked-action-failed", "DIALOG_POLICY_DISMISS_FAILED", fingerprint, HashFingerprint(fingerprint), policy,
                DateTimeOffset.UtcNow, new("fallback-close", "WM_CLOSE", control.Path, control.ControlId, control.Text, clickDelivered, closePosted, expected.TimeoutMs),
                "The approved button action and declared WM_CLOSE fallback did not dismiss the dialog before the bounded timeout.", nativeText: CaptureNativeTextEvidence(window));
            Block("DIALOG_POLICY_DISMISS_FAILED", receipt, fingerprint, "Known dialog could not be dismissed safely.");
            throw new InvalidOperationException("Known dialog remained open after its bounded policy action.");
        }
        return new("fallback-close", "WM_CLOSE", control.Path, control.ControlId, control.Text, clickDelivered, true, expected.TimeoutMs);
    }

    private static void Block(string code, DialogIncidentSummary? receipt, DialogWindowFingerprint? fingerprint, string reason)
    {
        Interlocked.Increment(ref _blockingIncidentSequence);
        Volatile.Write(ref _hardStop, 1);
        lock (Gate)
        {
            if (receipt is not null)
                _lastIncident = receipt;
            else if (_lastIncident is null)
                _lastIncident = new(code, "operator-attention", null, null, null, fingerprint?.ClassName, DialogPrivacy.PublicText(fingerprint?.Title), DateTimeOffset.UtcNow, reason);
            _blockingIncident = receipt ?? new(code, "operator-attention", null, null, null, fingerprint?.ClassName, DialogPrivacy.PublicText(fingerprint?.Title), DateTimeOffset.UtcNow, reason);
        }
        _dispatcher?.EnterDialogHardStop(code, reason, receipt?.ReceiptPath, fingerprint?.ClassName, fingerprint is null ? null : DialogPrivacy.PublicText(fingerprint.Title));
        WriteHealth();
    }

    private static DialogIncidentSummary WriteIncident(string classification, string code, DialogWindowFingerprint fingerprint, string fingerprintHash,
        DialogPolicy? policy, DateTimeOffset observedUtc, DialogActionResult? action, string reason, DialogPolicyContextResult? policyContext = null, DialogNativeTextEvidence? nativeText = null, DialogInvokedControl? invokedControl = null)
    {
        var incidentId = Guid.NewGuid().ToString("N");
        var root = IncidentRoot();
        var dateRoot = Path.Combine(root, observedUtc.ToString("yyyy-MM-dd"));
        Directory.CreateDirectory(dateRoot);
        var path = Path.Combine(dateRoot, $"{observedUtc:HHmmssfff}-{incidentId}.json");
        var value = new
        {
            schema = "org.etch.dialog-policy-incident",
            version = "2.0.0",
            incident_id = incidentId,
            classification,
            code,
            observed_utc = observedUtc,
            completed_utc = DateTimeOffset.UtcNow,
            registry = new
            {
                path = _registryPath,
                sha256 = _registrySha256 is null ? null : "sha256:" + _registrySha256
            },
            environment = _registry?.Environment,
            policy = policy is null ? null : new
            {
                id = policy.Id,
                category = policy.Category,
                operator_approval = policy.OperatorApproval,
                daily_threshold = policy.DailyThreshold,
                safety = policy.Safety
            },
            dialog = new
            {
                fingerprint_sha256 = "sha256:" + fingerprintHash,
                // Structure only (DialogPrivacy): never the window's displayed text, edit values or rows.
                identity = DialogPrivacy.PublicIdentity(JsonSerializer.SerializeToElement(fingerprint, JsonOptions.Default), "sha256:" + fingerprintHash),
                policy_structural_identity_sha256 = policy is null ? null : DialogStructuralIdentity.FromContent(JsonSerializer.SerializeToElement(policy.Fingerprint, JsonOptions.Default)).Sha256,
                native_text = nativeText is null ? null : new
                {
                    status = nativeText.Status,
                    element_count = nativeText.Elements.Length,
                    sha256 = "sha256:" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(nativeText, JsonOptions.Default))).ToLowerInvariant(),
                    withheld = "the text itself stays in the process"
                }
            },
            action,
            // Delegated action dialogs: the single declared control the action driver owns (its own label only).
            invoked_control = invokedControl,
            policy_context = policyContext,
            task_context = _dispatcher?.DialogTaskContext(),
            reason,
            requires_operator_attention = classification.StartsWith("blocked-", StringComparison.Ordinal),
            authority = "in-process process-owned HWND/control fingerprint and timeout-bounded BM_CLICK/WM_CLOSE only; no global input, coordinates, pixels, clipboard or focus"
        };
        AtomicWrite(path, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions.Indented));
        return new(code, classification, path, "sha256:" + fingerprintHash, policy?.Id, fingerprint.ClassName, DialogPrivacy.PublicText(fingerprint.Title), observedUtc, reason);
    }

    private static void LoadCounters()
    {
        var dateRoot = Path.Combine(IncidentRoot(), DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"));
        if (!Directory.Exists(dateRoot))
            return;
        foreach (var path in Directory.EnumerateFiles(dateRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = document.RootElement;
                var classification = root.GetProperty("classification").GetString() ?? "";
                if (classification == "auto-dismissed")
                    _autoDismissedToday++;
                else if (classification == "blocked-unknown")
                    _unknownToday++;
                else if (classification == "blocked-threshold")
                    _thresholdStopsToday++;
                if (root.TryGetProperty("policy", out var policy) && policy.ValueKind == JsonValueKind.Object &&
                    policy.TryGetProperty("category", out var category) && category.GetString() == "crash-recovery")
                    _crashRecoveryToday++;
            }
            catch { }
        }
    }

    private static int CountToday(string policyId)
    {
        var dateRoot = Path.Combine(IncidentRoot(), DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"));
        if (!Directory.Exists(dateRoot))
            return 0;
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(dateRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = document.RootElement;
                if (root.TryGetProperty("policy", out var policy) && policy.ValueKind == JsonValueKind.Object &&
                    policy.TryGetProperty("id", out var id) && id.GetString() == policyId)
                    count++;
            }
            catch { }
        }
        return count;
    }

    private static void WriteHealth()
    {
        try
        {
            var path = Path.Combine(ServerConfig.Root, "dialog-health.json");
            AtomicWrite(path, JsonSerializer.SerializeToUtf8Bytes(HealthSummary(true), JsonOptions.Indented));
        }
        catch (Exception error) { AutomationModule.WriteDiagnostic("dialog-policy-health-error", error.ToString()); }
    }

    private static string IncidentRoot() => Path.Combine(ServerConfig.Root, "dialog-incidents");
    private static void AtomicWrite(string path, byte[] content)
    {
        using var profSpan = Prof.Span("file.write");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, true);
    }

    private static IntPtr FindBlockingDialog()
    {
        // VCL can report no Process.MainWindowHandle while a modal is active,
        // so discover dialogs from process-owned top-level HWNDs instead.  A
        // candidate is blocking only when its native owner/root is disabled.
        var processId = (uint)Environment.ProcessId;
        var candidates = new List<IntPtr>();
        _ = EnumWindows((window, ignored) =>
        {
            _ = GetWindowThreadProcessId(window, out var ownerProcessId);
            if (ownerProcessId == processId && IsWindowVisible(window) && IsWindowEnabled(window))
                candidates.Add(window);
            return true;
        }, IntPtr.Zero);
        foreach (var window in candidates)
        {
            var className = ClassName(window);
            if (className is "#32768" or "tooltips_class32" or "TClientBarControl" or "TApplication" or "TDocumentForm")
                continue;
            if (ProgressWindows.ContainsKey(window))
                continue;   // waited for in ReconsiderProgressWindows; never masks a dialog behind it
            var owner = GetWindow(window, 4); // GW_OWNER
            if (owner == IntPtr.Zero)
                continue;
            _ = GetWindowThreadProcessId(owner, out var ownerProcessId);
            if (ownerProcessId != processId || IsWindowEnabled(owner))
                continue;
            return window;
        }
        return IntPtr.Zero;
    }

    internal static DialogWindowFingerprint CaptureFingerprint(IntPtr window)
    {
        var controls = new List<DialogControlFingerprint>();
        EnumerateChildren(window, "", controls);
        var automation = CaptureAutomation(window);
        return new(ClassName(window), WindowText(window), StableControlId(window), Style(window), ExtendedStyle(window), automation.Status, automation.Elements, controls.ToArray());
    }

    private static void EnumerateChildren(IntPtr parent, string parentPath, List<DialogControlFingerprint> output)
    {
        var children = new List<IntPtr>();
        _ = EnumChildWindows(parent, (window, _) => { if (GetParent(window) == parent) children.Add(window); return true; }, IntPtr.Zero);
        for (var index = 0; index < children.Count; index++)
        {
            var child = children[index];
            var path = string.IsNullOrEmpty(parentPath) ? index.ToString() : parentPath + "/" + index;
            output.Add(new(path, ClassName(child), WindowText(child), StableControlId(child), Style(child), ExtendedStyle(child)));
            EnumerateChildren(child, path, output);
        }
    }

    internal static IntPtr ResolveControl(IntPtr root, string path)
    {
        var current = root;
        foreach (var value in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(value, out var index) || index < 0)
                return IntPtr.Zero;
            var children = new List<IntPtr>();
            _ = EnumChildWindows(current, (window, _) => { if (GetParent(window) == current) children.Add(window); return true; }, IntPtr.Zero);
            if (index >= children.Count)
                return IntPtr.Zero;
            current = children[index];
        }
        return current;
    }

    private static bool WaitClosed(IntPtr window, DateTimeOffset deadline)
    {
        while (IsWindow(window) && DateTimeOffset.UtcNow < deadline)
            Thread.Sleep(20);
        return !IsWindow(window);
    }

    private static string WindowText(IntPtr window)
    {
        var value = new StringBuilder(4096);
        var delivered = SendMessageTimeoutText(window, WmGetText, (UIntPtr)value.Capacity, value, SmtoAbortIfHung, 250, out _);
        if (delivered != IntPtr.Zero) return value.ToString();
        // A busy window did not answer in time: read the caption stored in the window (no message), so the
        // window is classified by its real title and not as an unknown untitled dialog.
        value.Clear();
        return InternalGetWindowText(window, value, value.Capacity) > 0 ? value.ToString() : "";
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int InternalGetWindowText(IntPtr window, StringBuilder text, int capacity);

    private static (string Status, DialogAutomationFingerprint[] Elements) CaptureAutomation(IntPtr window)
    {
        var (status, elements) = DialogAutomationCapture.Descendants(window);
        if (status != "ok")
            AutomationModule.WriteDiagnostic("dialog-policy-accessibility-error", status);
        return (status, elements.Select(value => new DialogAutomationFingerprint(value.Path, value.ControlType, value.ClassName, value.Name, value.AutomationId, value.FrameworkId)).ToArray());
    }

    private static DialogNativeTextEvidence CaptureNativeTextEvidence(IntPtr window)
    {
        try
        {
            var root = AutomationElement.FromHandle(window);
            var elements = new List<(string Path, AutomationElement Element)> { ("root", root) };
            elements.AddRange(DialogAutomationCapture.Descendants(window).Elements.Select(value => (value.Path, value.Native)));
            var rows = new List<DialogNativeTextElement>();
            foreach (var entry in elements)
            {
                var element = entry.Element;
                var current = element.Current;
                string value = "", text = "", legacyName = "", legacyValue = "", legacyDescription = "", legacyHelp = "", legacyDefaultAction = "";
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern))
                    value = Safe(() => ((ValuePattern)valuePattern).Current.Value);
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out var textPattern))
                    text = Safe(() => ((TextPattern)textPattern).DocumentRange.GetText(4096));
                legacyName = LegacyProperty(element, 30092);
                legacyValue = LegacyProperty(element, 30093);
                legacyDescription = LegacyProperty(element, 30094);
                legacyHelp = LegacyProperty(element, 30097);
                legacyDefaultAction = LegacyProperty(element, 30100);
                var row = new DialogNativeTextElement(entry.Path, Safe(() => current.ControlType.ProgrammaticName), Safe(() => current.ClassName), Safe(() => current.Name), Safe(() => current.HelpText), Safe(() => current.ItemStatus), value, text, legacyName, legacyValue, legacyDescription, legacyHelp, legacyDefaultAction, current.NativeWindowHandle);
                if (row.HasText)
                    rows.Add(row);
            }
            return new("ok", rows.ToArray(), "advisory read-only HWND/UIA text for the exact blocking dialog only; excluded from the hash-bound policy fingerprint");
        }
        catch (Exception error)
        {
            AutomationModule.WriteDiagnostic("dialog-policy-native-text-error", error.ToString());
            return new("unavailable:" + error.GetType().Name, [], "advisory capture failed; hash-bound fingerprint and fail-closed policy decision are unchanged");
        }
    }

    private static string Safe(Func<string?> value)
    {
        try
        {
            return value()?.Trim() ?? "";
        }
        catch { return ""; }
    }
    private static string LegacyProperty(AutomationElement element, int propertyId)
    {
        try
        {
            return element.GetCurrentPropertyValue(AutomationProperty.LookupById(propertyId), true)?.ToString()?.Trim() ?? "";
        }
        catch { return ""; }
    }

    private static string ClassName(IntPtr window)
    {
        var value = new StringBuilder(256);
        _ = GetClassName(window, value, value.Capacity);
        return value.ToString();
    }
    private static int? StableControlId(IntPtr window)
    {
        var value = GetDlgCtrlID(window);
        return value is >= 0 and <= ushort.MaxValue ? value : null;
    }
    private static long Style(IntPtr window) => GetWindowLongPtr(window, -16).ToInt64();
    private static long ExtendedStyle(IntPtr window) => GetWindowLongPtr(window, -20).ToInt64();
    internal static string HashFingerprint(DialogWindowFingerprint value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions.Default))).ToLowerInvariant();
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeoutText(IntPtr window, uint message, UIntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out UIntPtr result);
}

internal sealed record DialogWindowFingerprint(string ClassName, string Title, int? ControlId, long Style, long ExtendedStyle, string AutomationStatus, DialogAutomationFingerprint[] AutomationElements, DialogControlFingerprint[] Controls);
internal sealed record DialogAutomationFingerprint(string Path, string ControlType, string ClassName, string Name, string AutomationId, string FrameworkId);
internal sealed record DialogNativeTextEvidence(string Status, DialogNativeTextElement[] Elements, string Authority);
internal sealed record DialogNativeTextElement(string Path, string ControlType, string ClassName, string Name, string HelpText, string ItemStatus, string Value, string Text, string LegacyName, string LegacyValue, string LegacyDescription, string LegacyHelp, string LegacyDefaultAction, int NativeWindowHandle)
{
    internal bool HasText => new[] { Name, HelpText, ItemStatus, Value, Text, LegacyName, LegacyValue, LegacyDescription, LegacyHelp, LegacyDefaultAction }.Any(value => !string.IsNullOrWhiteSpace(value));
}
internal sealed record DialogControlFingerprint(string Path, string ClassName, string Text, int? ControlId, long Style, long ExtendedStyle);
internal sealed record DialogActionResult(string Result, string Message, string ControlPath, int? ControlId, string ControlText, bool ClickDelivered, bool FallbackCloseDelivered, int TimeoutMs);
internal sealed record DialogIncidentSummary(string Code, string Classification, string? ReceiptPath, string? FingerprintSha256, string? PolicyId, string? DialogClass, string? DialogTitle, DateTimeOffset ObservedUtc, string Reason)
{
    internal object Redacted() => new { Code, Classification, FingerprintSha256, PolicyId, DialogClass, DialogTitle, ObservedUtc, Reason, receipt_available = ReceiptPath is not null };
}

internal sealed record DialogPolicyRegistry(DialogPolicyEnvironment Environment, DialogPolicy[] Policies, DialogTextRules TextRules)
{
    internal static DialogPolicyRegistry Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Versioned dialog-policy registry is missing.", path);
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        JsonFields.Only(root, "dialog-policy registry", "schema", "version", "operator_ruling", "environment", "policies", "text_rules");
        if (JsonFields.String(root, "schema") != "org.etch.dialog-policy-registry" || JsonFields.String(root, "version") != "1.0.0")
            throw new InvalidDataException("Dialog-policy registry schema/version is unsupported.");
        var ruling = root.GetProperty("operator_ruling");
        JsonFields.Only(ruling, "dialog-policy operator_ruling", "approved_date", "authority", "change_control");
        if (JsonFields.String(ruling, "approved_date") != "2026-08-23" || JsonFields.String(ruling, "change_control") != "operator-only")
            throw new InvalidDataException("Dialog-policy registry lacks the operator-dated change-control approval.");
        var environment = root.GetProperty("environment");
        JsonFields.Only(environment, "dialog-policy environment", "scope", "candidate_only", "production_content_allowed", "allowed_roots");
        var roots = environment.GetProperty("allowed_roots").EnumerateArray().Select(value => value.GetString() ?? "").ToArray();
        var environmentValue = new DialogPolicyEnvironment(
            JsonFields.String(environment, "scope") ?? "",
            environment.GetProperty("candidate_only").GetBoolean(),
            environment.GetProperty("production_content_allowed").GetBoolean(),
            roots);
        if (string.IsNullOrWhiteSpace(environmentValue.Scope) || environmentValue.AllowedRoots.Length == 0 || environmentValue.AllowedRoots.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Dialog-policy environment scope/roots are invalid.");
        var policies = root.GetProperty("policies").EnumerateArray().Select(ParsePolicy).ToArray();
        if (policies.Select(value => value.Id).Distinct(StringComparer.Ordinal).Count() != policies.Length)
            throw new InvalidDataException("Dialog-policy IDs must be unique.");
        return new(environmentValue, policies, ParseTextRules(root.GetProperty("text_rules")));
    }

    private static DialogTextRules ParseTextRules(JsonElement value)
    {
        JsonFields.Only(value, "dialog text rules", "hard_denylist", "safe_ack");
        var deny = value.GetProperty("hard_denylist").EnumerateArray().Select(rule =>
        {
            JsonFields.Only(rule, "dialog hard denylist rule", "id", "patterns");
            return new DialogTextDenyRule(JsonFields.String(rule, "id") ?? "", rule.GetProperty("patterns").EnumerateArray().Select(item => item.GetString() ?? "").ToArray());
        }).ToArray();
        var safe = value.GetProperty("safe_ack").EnumerateArray().Select(rule =>
        {
            JsonFields.Only(rule, "dialog safe-ack rule", "id", "fingerprint_sha256", "allow_empty", "informational_patterns", "required_actions", "marker_path", "timeout_ms", "operator_approval");
            var approval = rule.GetProperty("operator_approval");
            JsonFields.Only(approval, "dialog safe-ack operator approval", "approved_date", "ruling", "approved_by");
            var parsedApproval = new DialogOperatorApproval(JsonFields.String(approval, "approved_date") ?? "", JsonFields.String(approval, "ruling") ?? "", JsonFields.String(approval, "approved_by") ?? "");
            return new DialogTextSafeAckRule(JsonFields.String(rule, "id") ?? "", rule.GetProperty("fingerprint_sha256").EnumerateArray().Select(item => item.GetString() ?? "").ToArray(), rule.GetProperty("allow_empty").GetBoolean(), rule.GetProperty("informational_patterns").EnumerateArray().Select(item => item.GetString() ?? "").ToArray(), rule.GetProperty("required_actions").EnumerateArray().Select(item => item.GetString() ?? "").ToArray(), JsonFields.String(rule, "marker_path") ?? "", rule.GetProperty("timeout_ms").GetInt32(), parsedApproval);
        }).ToArray();
        if (deny.Length == 0 || safe.Length == 0 || deny.Any(rule => string.IsNullOrWhiteSpace(rule.Id) || rule.Patterns.Length == 0) || safe.Any(rule => string.IsNullOrWhiteSpace(rule.Id)))
            throw new InvalidDataException("Dialog text-rule tables require nonempty named entries.");
        foreach (var pattern in deny.SelectMany(rule => rule.Patterns).Concat(safe.SelectMany(rule => rule.InformationalPatterns)))
        {
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 256)
                throw new InvalidDataException("Dialog text-rule regex patterns must be nonempty and at most 256 characters.");
            _ = DialogTextMatch.Compile(pattern);
        }
        DialogTextMatch.Warm(deny.SelectMany(rule => rule.Patterns).Concat(safe.SelectMany(rule => rule.InformationalPatterns)));
        DialogStructuralIdentity.WarmDenyPatterns();
        if (safe.Any(rule => rule.FingerprintSha256.Length == 0 || rule.FingerprintSha256.Any(hash => !Regex.IsMatch(hash, "^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)) || rule.RequiredActions.Length == 0 || rule.RequiredActions.Any(string.IsNullOrWhiteSpace) || string.IsNullOrWhiteSpace(rule.MarkerPath) || rule.TimeoutMs is < 250 or > 5000 || rule.OperatorApproval.ApprovedBy != "operator" || rule.OperatorApproval.ApprovedDate != "2026-08-29"))
            throw new InvalidDataException("Safe-ack rules require exact fingerprints, bounded candidate actions/markers and the 2026-08-29 operator approval.");
        return new(deny, safe);
    }

    private static DialogPolicy ParsePolicy(JsonElement value)
    {
        JsonFields.Only(value, "dialog policy", "id", "category", "fingerprint_sha256", "fingerprint", "action", "context", "daily_threshold", "operator_approval", "safety");
        var fingerprint = ParseFingerprint(value.GetProperty("fingerprint"));
        if (fingerprint.AutomationStatus != "ok" || fingerprint.AutomationElements.Length == 0)
            throw new InvalidDataException("Dialog policies require a nonempty native UI Automation semantic fingerprint.");
        var expected = JsonFields.String(value, "fingerprint_sha256") ?? "";
        var actual = "sha256:" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fingerprint, JsonOptions.Default))).ToLowerInvariant();
        if (expected != actual)
            throw new InvalidDataException($"Dialog-policy fingerprint hash is stale: expected {expected} actual {actual}.");
        var action = value.GetProperty("action");
        JsonFields.Only(action, "dialog policy action", "kind", "control_path", "control_id", "control_class", "control_text", "message", "fallback", "timeout_ms");
        var actionKind = JsonFields.String(action, "kind") ?? "";
        // A delegation names how the owning action closes the window: BM_CLICK on its control, or WM_CLOSE to the window
        // itself (the control is then never touched). invoke-button presses only through BM_CLICK.
        var actionMessage = JsonFields.String(action, "message");
        if (actionKind is not ("invoke-button" or "delegate-active-action") || JsonFields.String(action, "fallback") != "WM_CLOSE" ||
            !(actionMessage == "BM_CLICK" || (actionKind == "delegate-active-action" && actionMessage == "WM_CLOSE")))
            throw new InvalidDataException("Dialog policy action must be bounded invoke-button or an exact active-action delegation with WM_CLOSE recovery.");
        var timeout = action.GetProperty("timeout_ms").GetInt32();
        if (timeout is < 250 or > 5000)
            throw new InvalidDataException("Dialog policy timeout must be 250..5000 ms.");
        var context = value.GetProperty("context");
        JsonFields.Only(context, "dialog policy context", "mode", "maximum_process_age_seconds", "require_dispatcher_idle", "required_prior_watchdog_event", "watchdog_state_path", "canary_active_marker", "required_active_action");
        var contextValue = new DialogPolicyContext(JsonFields.String(context, "mode") ?? "startup-crash", context.GetProperty("maximum_process_age_seconds").GetInt32(), context.GetProperty("require_dispatcher_idle").GetBoolean(), JsonFields.String(context, "required_prior_watchdog_event") ?? "", JsonFields.String(context, "watchdog_state_path") ?? "", JsonFields.String(context, "canary_active_marker") ?? "", JsonFields.String(context, "required_active_action") ?? "");
        if (contextValue.Mode == "startup-crash")
        {
            if (contextValue.MaximumProcessAgeSeconds is < 30 or > 300 || !contextValue.RequireDispatcherIdle || contextValue.RequiredPriorWatchdogEvent != "unexpected-exit" || string.IsNullOrWhiteSpace(contextValue.WatchdogStatePath) || string.IsNullOrWhiteSpace(contextValue.CanaryActiveMarker) || contextValue.RequiredActiveAction.Length != 0)
                throw new InvalidDataException("Crash-recovery policy context is outside the approved bounded startup/idle/watchdog contract.");
        }
        else if (contextValue.Mode == "active-action")
        {
            if (contextValue.MaximumProcessAgeSeconds != 0 || contextValue.RequireDispatcherIdle || contextValue.RequiredPriorWatchdogEvent.Length != 0 || contextValue.WatchdogStatePath.Length != 0 || string.IsNullOrWhiteSpace(contextValue.CanaryActiveMarker) || string.IsNullOrWhiteSpace(contextValue.RequiredActiveAction))
                throw new InvalidDataException("Active-action dialog policy lacks its exact job/marker binding.");
        }
        else if (contextValue.Mode == "armed-action")
        {
            if (contextValue.MaximumProcessAgeSeconds != 0 || contextValue.RequireDispatcherIdle || contextValue.RequiredPriorWatchdogEvent.Length != 0 || contextValue.WatchdogStatePath.Length != 0 || string.IsNullOrWhiteSpace(contextValue.CanaryActiveMarker) || string.IsNullOrWhiteSpace(contextValue.RequiredActiveAction) || actionKind != "delegate-active-action")
                throw new InvalidDataException("Armed-action dialog policy lacks its exact short-lived marker binding or delegated action.");
        }
        else
            throw new InvalidDataException("Dialog policy context mode is unsupported.");
        var approval = value.GetProperty("operator_approval");
        JsonFields.Only(approval, "dialog policy operator_approval", "approved_date", "ruling", "approved_by");
        var approvalValue = new DialogOperatorApproval(JsonFields.String(approval, "approved_date") ?? "", JsonFields.String(approval, "ruling") ?? "", JsonFields.String(approval, "approved_by") ?? "");
        if (approvalValue.ApprovedBy != "operator" || approvalValue.ApprovedDate is not ("2026-08-23" or "2026-08-24" or "2026-08-25" or "2026-08-26" or "2026-12-07") || string.IsNullOrWhiteSpace(approvalValue.Ruling))
            throw new InvalidDataException("Every dialog policy requires an explicit operator approval record.");
        var safety = value.GetProperty("safety");
        JsonFields.Only(safety, "dialog policy safety", "scope", "data_affecting", "discarded_data", "justification", "production_behavior");
        var safetyValue = new DialogPolicySafety(JsonFields.String(safety, "scope") ?? "", safety.GetProperty("data_affecting").GetBoolean(), JsonFields.String(safety, "discarded_data") ?? "", JsonFields.String(safety, "justification") ?? "", JsonFields.String(safety, "production_behavior") ?? "");
        if (safetyValue.Scope != "candidate-only" || safetyValue.ProductionBehavior != "stop" || string.IsNullOrWhiteSpace(safetyValue.Justification))
            throw new InvalidDataException("Dialog policy safety must prove candidate-only discard and stop for production.");
        var threshold = value.GetProperty("daily_threshold").GetInt32();
        if (threshold is < 1 or > 100)
            throw new InvalidDataException("Dialog policy daily_threshold must be 1..100.");
        return new(JsonFields.String(value, "id") ?? "", JsonFields.String(value, "category") ?? "", expected, fingerprint,
            new(actionKind, JsonFields.String(action, "control_path") ?? "", action.GetProperty("control_id").ValueKind == JsonValueKind.Null ? null : action.GetProperty("control_id").GetInt32(), JsonFields.String(action, "control_class") ?? "", JsonFields.String(action, "control_text") ?? "", timeout),
            contextValue, threshold, approvalValue, safetyValue);
    }

    private static DialogWindowFingerprint ParseFingerprint(JsonElement value)
    {
        JsonFields.Only(value, "dialog fingerprint", "class_name", "title", "control_id", "style", "extended_style", "automation_status", "automation_elements", "controls");
        var automation = value.GetProperty("automation_elements").EnumerateArray().Select(element =>
        {
            JsonFields.Only(element, "dialog automation fingerprint", "path", "control_type", "class_name", "name", "automation_id", "framework_id");
            return new DialogAutomationFingerprint(JsonFields.String(element, "path") ?? "", JsonFields.String(element, "control_type") ?? "", JsonFields.String(element, "class_name") ?? "", JsonFields.String(element, "name") ?? "", JsonFields.String(element, "automation_id") ?? "", JsonFields.String(element, "framework_id") ?? "");
        }).ToArray();
        var controls = value.GetProperty("controls").EnumerateArray().Select(control =>
        {
            JsonFields.Only(control, "dialog control fingerprint", "path", "class_name", "text", "control_id", "style", "extended_style");
            return new DialogControlFingerprint(JsonFields.String(control, "path") ?? "", JsonFields.String(control, "class_name") ?? "", JsonFields.String(control, "text") ?? "", control.GetProperty("control_id").ValueKind == JsonValueKind.Null ? null : control.GetProperty("control_id").GetInt32(), control.GetProperty("style").GetInt64(), control.GetProperty("extended_style").GetInt64());
        }).ToArray();
        return new(JsonFields.String(value, "class_name") ?? "", JsonFields.String(value, "title") ?? "", value.GetProperty("control_id").ValueKind == JsonValueKind.Null ? null : value.GetProperty("control_id").GetInt32(), value.GetProperty("style").GetInt64(), value.GetProperty("extended_style").GetInt64(), JsonFields.String(value, "automation_status") ?? "", automation, controls);
    }
}

internal sealed record DialogPolicyEnvironment(string Scope, bool CandidateOnly, bool ProductionContentAllowed, string[] AllowedRoots);
internal sealed record DialogPolicy(string Id, string Category, string FingerprintSha256, DialogWindowFingerprint Fingerprint, DialogPolicyAction Action, DialogPolicyContext Context, int DailyThreshold, DialogOperatorApproval OperatorApproval, DialogPolicySafety Safety);
internal sealed record DialogPolicyAction(string Kind, string ControlPath, int? ControlId, string ControlClass, string ControlText, int TimeoutMs);
internal static class DialogPolicyActionPattern
{
    /// <summary>A required_active_action is one exact action name or a "prefix.*" family, or several of these
    /// joined by "|" (one operator-approved dialog shared by a short list of named actions).</summary>
    internal static bool Matches(string pattern, string? action) =>
        action is not null && pattern.Split('|').Any(one => one.Length != 0 && (one.EndsWith("*", StringComparison.Ordinal)
            ? action.StartsWith(one[..^1], StringComparison.Ordinal) : string.Equals(action, one, StringComparison.Ordinal)));
}

internal sealed record DialogPolicyContext(string Mode, int MaximumProcessAgeSeconds, bool RequireDispatcherIdle, string RequiredPriorWatchdogEvent, string WatchdogStatePath, string CanaryActiveMarker, string RequiredActiveAction);
internal sealed record DialogPolicyContextResult(bool Allowed, string Mode, string Reason, double ProcessAgeSeconds, string? LaunchUtc);
internal sealed record DialogOperatorApproval(string ApprovedDate, string Ruling, string ApprovedBy);
internal sealed record DialogPolicySafety(string Scope, bool DataAffecting, string DiscardedData, string Justification, string ProductionBehavior);
internal sealed record DialogTextRules(DialogTextDenyRule[] HardDenylist, DialogTextSafeAckRule[] SafeAck);
internal sealed record DialogTextDenyRule(string Id, string[] Patterns);
internal sealed record DialogTextSafeAckRule(string Id, string[] FingerprintSha256, bool AllowEmpty, string[] InformationalPatterns, string[] RequiredActions, string MarkerPath, int TimeoutMs, DialogOperatorApproval OperatorApproval);
internal sealed record DialogTextRuleResult(bool Denied, bool SafeAck, string RuleId, int TimeoutMs);
internal sealed record OwnedDialogExpectation(string ExpectationPath, DateTimeOffset DelegatedUtc);
