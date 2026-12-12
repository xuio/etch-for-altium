using System.IO;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace Etch.Plugin;

/// <summary>
/// Per-action dialog allow-list driver. While an action runs, a dialog of this process is handled
/// only when it matches one declared structural identity (<see cref="DialogStructuralIdentity"/>),
/// and then only through its one declared named control. Unknown dialogs are closed without
/// activating any control and fail the action; account/license/sign-in/365 dialogs are always
/// cancelled or closed, fail the action, and can never appear in an allow-list.
/// <see cref="DialogPolicyMonitor"/> independently confirms (delegates) each episode before a
/// control is activated.
/// </summary>
internal static class ActionDialogPolicy
{
    private const uint BmClick = 0x00f5;
    private const uint WmClose = 0x0010;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint SmtoAbortIfHung = 0x0002;
    private const long WsExLayered = 0x00080000;
    private static readonly object Gate = new();
    private static Session? Active;

    /// <summary>How the declared control is pressed. Exactly one route; never both.</summary>
    internal enum ControlActivation
    {
        /// <summary><c>BM_CLICK</c> to the control (standard VCL/Win32 buttons).</summary>
        ButtonMessage,
        /// <summary>Client-centre mouse down/up messages to the same exact control. Only for controls
        /// proven to ignore <c>BM_CLICK</c> (for example <c>TXPBitBtn</c> in Fanout Options).</summary>
        ExactControlMouse,
        /// <summary>UI Automation <c>InvokePattern</c> on the one button element with this class and
        /// name, or the one menu item in a popup menu window. For WPF dialogs, whose buttons are not
        /// child windows (for example "Unsaved Changes"), and for Altium popup menus.</summary>
        UiaInvoke,
        /// <summary>Left-button down/up messages posted to a popup menu window at the centre of its one
        /// menu item with this class and caption (UI Automation bounds). Only in popup menu windows, for
        /// items whose UI Automation Invoke does not run the command (Rules Editor tree menu).</summary>
        MenuItemMouse,
        /// <summary><c>WM_CLOSE</c> to the dialog window itself; the declared control is never touched. It only
        /// anchors the exact structure (for example Altium's crash-report error, whose one button is "Send and Close").</summary>
        WindowClose
    }

    /// <summary>A named step the action runs on the matched dialog before its control is pressed
    /// (for example setting grid check boxes). Returns a short receipt. <paramref name="EnablesControl"/>:
    /// the declared control exists but stays disabled until this preparation has run (for example a
    /// grid selection enables Edit); it is still pressed only when enabled after the preparation.</summary>
    internal sealed record Preparation(string Name, Func<nint, string> Run, bool EnablesControl = false);

    /// <summary>One declared dialog/control pair. <paramref name="IdentityAlias"/> names an audited
    /// profile in <c>config/dialog-structural-identities.json</c>; the control is identified by its
    /// exact class and caption, which must be unique in the dialog. <paramref name="AfterChild"/> is
    /// pressed on the same dialog after a child modal opened by the first control has closed.
    /// A <paramref name="Deferred"/> entry is only handled when the action calls
    /// <see cref="Driver.HandleDeclared"/>. <paramref name="Variants"/> name further audited profiles
    /// of the same dialog (same class and title) captured at another moment, for example a file
    /// dialog before and after Windows adds its address bar; any of them identifies the dialog.</summary>
    internal sealed record Allow(
        string IdentityAlias,
        string DialogClass,
        string DialogTitle,
        string ControlClass,
        string ControlText,
        ControlActivation Activation = ControlActivation.ButtonMessage,
        Preparation? Prepare = null,
        AfterChildControl? AfterChild = null,
        bool Deferred = false,
        string[]? Variants = null,
        ThenControl? Then = null);

    /// <summary>A named, verified follow-up on the same still-open dialog. Mutually exclusive
    /// with AfterChild; the primary must not open a child. Verify reads the post-primary state.</summary>
    internal sealed record ThenControl(string ControlClass, string ControlText,
        ControlActivation Activation = ControlActivation.ButtonMessage, Preparation? Verify = null);

    internal sealed record AfterChildControl(string ControlClass, string ControlText, ControlActivation Activation = ControlActivation.ButtonMessage);

    internal sealed record Event(string Status, string FingerprintSha256, string DialogClass, string DialogTitle, string? ControlPath, string? ControlClass, string? ControlText, string Action, DateTimeOffset ObservedUtc, DateTimeOffset CompletedUtc)
    {
        public string? StructuralIdentitySha256 { get; init; }
        public string? DeclaredIdentityAlias { get; init; }
        /// <summary>In-process only (for example the parser prompt's message): never serialized into a
        /// result, receipt or log. Outside the process a window is described by <see cref="DialogPrivacy"/>.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public object? ContentFingerprint { get; init; }
        public long WindowHandle { get; init; }
        /// <summary>Drawing-race settle of this window (driver side): milliseconds from the first
        /// capture with a declared class/title but no declared structure to the match; null when
        /// the first capture matched or nothing matched.</summary>
        public int? SettleMs { get; init; }
        /// <summary>Structural sha256 of each distinct not-yet-declared capture seen during the settle.</summary>
        public string[]? TransientStructureSha256 { get; init; }
        /// <summary>The independent monitor's own settle before it acknowledged this window, if any.</summary>
        public int? MonitorSettleMs { get; init; }
        /// <summary>Captures after the monitor's acknowledgement that did not match yet (the dialog was repainting)
        /// before the one that did; null when the first one matched.</summary>
        public int? AckRechecks { get; init; }
        /// <summary>The declared control the driver pressed on a handled dialog, by its own label only
        /// (<see cref="DialogInvokedControl"/>); null for every other status.</summary>
        public DialogInvokedControl? InvokedControl { get; init; }
    }

    internal static bool StructureMatches(string alias, object content) => DialogStructuralIdentity.Matches(DialogStructuralIdentity.Require(alias), JsonSerializer.SerializeToElement(content, JsonOptions.Default));

    /// <summary>The declared profile followed by its audited variants.</summary>
    internal static DialogStructuralIdentity.Profile[] Structures(Allow value) =>
        new[] { value.IdentityAlias }.Concat(value.Variants ?? []).Select(DialogStructuralIdentity.Require).DistinctBy(profile => profile.Sha256).ToArray();

    internal static bool StructureMatches(Allow value, object content)
    {
        var element = JsonSerializer.SerializeToElement(content, JsonOptions.Default);
        return Structures(value).Any(profile => DialogStructuralIdentity.Matches(profile, element));
    }

    internal static Driver Start(string action, IEnumerable<Allow> allowList, TimeSpan timeout) =>
        Begin(new Session(action, allowList.ToArray(), timeout));

    private static Driver Begin(Session session)
    {
        QuietGate.BeforeVisualWork();   // a dialog may appear: Altium paints normally from here on
        lock (Gate)
        {
            if (Active is not null)
            {
                session.Discard();
                throw new ApiException(409, "ACTION_DIALOG_SESSION_ACTIVE", Active.Action);
            }
            Active = session;
        }
        session.Begin();
        return new Driver(session);
    }

    /// <summary>Explicit refuse-any-window session for a call that must open no dialog at all: the first
    /// window is closed with WM_CLOSE (nothing pressed) and fails the action with its title and class.
    /// Separate from <see cref="Start"/> so an accidentally empty allow-list stays invalid there.</summary>
    internal static Driver StartRefuseAll(string action, TimeSpan timeout) =>
        Begin(new Session(action, [], timeout, refuseAll: true));

    internal sealed class Session
    {
        internal readonly string Action;
        internal readonly Allow[] AllowList;
        internal readonly TimeSpan Timeout;
        internal readonly DateTimeOffset Deadline;
        internal readonly HashSet<nint> Baseline;
        internal readonly ConcurrentQueue<Event> Events = new();
        internal readonly ConcurrentQueue<object> NonDialogWindows = new();
        internal readonly CancellationTokenSource Stop = new();
        internal Task Task = Task.CompletedTask;
        internal readonly string ExpectationPath;
        internal Exception? Failure;
        private readonly ConcurrentDictionary<nint, DialogStructuralIdentity.Profile> Leases = new();
        private readonly ConcurrentDictionary<nint, (int? SettleMs, string[] Transient)> Settles = new();
        private readonly ConcurrentDictionary<nint, int> MonitorSettles = new();
        private readonly ConcurrentDictionary<nint, int> AckRechecks = new();

        internal Session(string action, Allow[] allowList, TimeSpan timeout, bool refuseAll = false)
        {
            if (refuseAll != (allowList.Length == 0) || allowList.GroupBy(value => (value.IdentityAlias, value.ControlClass, value.ControlText)).Any(group => group.Count() != 1))
                throw new ApiException(400, "ACTION_DIALOG_ALLOW_LIST_INVALID", action);
            if (allowList.Any(value => Denied(string.Join(" ", value.DialogClass, value.DialogTitle, value.ControlText, value.AfterChild?.ControlText, value.Then?.ControlText))))
                throw new ApiException(403, "ACTION_DIALOG_DENIED_ALLOW_LIST", action);
            // Every alias refers to an audited, embedded structural declaration.
            // Never infer a skeleton from the unknown dialog currently on screen.
            foreach (var value in allowList)
            {
                var profile = DialogStructuralIdentity.Require(value.IdentityAlias);
                if (value.DialogClass != profile.ClassName || DialogStructuralIdentity.NormalizeTitle(value.DialogTitle, profile) != profile.NormalizedTitle)
                    throw new ApiException(400, "ACTION_DIALOG_DECLARATION_MISMATCH", action);
                // Variants describe the same dialog; a menu-item route exists only in popup menus.
                if (Structures(value).Any(variant => variant.ClassName != profile.ClassName || variant.NormalizedTitle != profile.NormalizedTitle) ||
                    (value.Activation == ControlActivation.MenuItemMouse && !DialogStructuralIdentity.IsMenuWindow(profile.ClassName)) ||
                    value.AfterChild?.Activation == ControlActivation.MenuItemMouse ||
                    value.Then?.Activation == ControlActivation.MenuItemMouse ||
                    value.Then is { } then && (value.AfterChild is not null || then.Verify is null || string.IsNullOrWhiteSpace(then.Verify.Name) || string.IsNullOrWhiteSpace(then.ControlClass) || string.IsNullOrWhiteSpace(then.ControlText)))
                    throw new ApiException(400, "ACTION_DIALOG_DECLARATION_MISMATCH", action);
            }
            Action = action;
            // Several aliases may name one structure; keep one entry per structure and control.
            AllowList = allowList.GroupBy(value => (DialogStructuralIdentity.Require(value.IdentityAlias).Sha256, value.ControlClass, value.ControlText))
                .Select(group => group.First()).ToArray();
            Timeout = timeout;
            Deadline = DateTimeOffset.UtcNow + timeout;
            var root = Path.Combine(ServerConfig.Root, "action-dialog-expectations");
            Directory.CreateDirectory(root);
            ExpectationPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllBytes(ExpectationPath, JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "org.etch.action-dialog-expectation",
                version = "3.0.0",
                session_id = Path.GetFileNameWithoutExtension(ExpectationPath),
                process_id = Environment.ProcessId,
                process_started_utc = ProcessStartedUtc,
                action,
                expires_utc = DateTimeOffset.UtcNow + timeout,
                allow_list = AllowList.Select(value => new
                {
                    identity_alias = value.IdentityAlias,
                    structural_identity = DialogStructuralIdentity.Encode(DialogStructuralIdentity.Require(value.IdentityAlias)),
                    structural_identity_variants = Structures(value).Skip(1).Select(DialogStructuralIdentity.Encode).ToArray(),
                    dialog_class = value.DialogClass,
                    dialog_title = value.DialogTitle,
                    control_class = value.ControlClass,
                    control_text = value.ControlText,
                    activation = value.Activation.ToString(),
                    preparation = value.Prepare?.Name,
                    after_child = value.AfterChild,
                    deferred = value.Deferred
                }).ToArray()
            }, JsonOptions.Indented));
            // Ignore only windows that are already visible when the bounded action starts.
            // Delphi keeps hidden dialog HWNDs around and reuses them; treating every existing
            // handle as baseline would miss a later visible dialog episode entirely.
            Baseline = Windows().Where(value => value.Visible).Select(value => value.Handle).ToHashSet();
        }

        internal void Begin() => Task = System.Threading.Tasks.Task.Run(Observe);

        internal void Discard()
        {
            try { File.Delete(ExpectationPath); } catch { }
            Stop.Dispose();
        }

        private async Task Observe()
        {
            var deadline = DateTimeOffset.UtcNow + Timeout;
            var handlers = new Dictionary<nint, Task>();
            try
            {
                while (!Stop.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
                {
                    foreach (var leased in Leases.Keys.Where(handle => !IsWindow(handle) || !IsWindowVisible(handle)))
                    {
                        Leases.TryRemove(leased, out _);
                        Baseline.Remove(leased);
                    }
                    foreach (var window in Windows().Where(value => value.Visible && !Baseline.Contains(value.Handle)))
                    {
                        Baseline.Add(window.Handle);
                        var nativeClass = ClassName(window.Handle);
                        var nativeTitle = WindowText(window.Handle);
                        var nativeOwner = GetWindow(window.Handle, 4); // GW_OWNER
                        _ = GetWindowThreadProcessId(nativeOwner, out var ownerProcess);
                        var ownerSameProcess = nativeOwner != 0 && ownerProcess == Environment.ProcessId;
                        var ownerEnabledFirst = nativeOwner != 0 && IsWindowEnabled(nativeOwner);
                        var ownerSamples = 0;
                        if (DialogStructuralIdentity.NonModalDockFrameSettled(nativeClass, nativeTitle, ownerSameProcess,
                                () => { ownerSamples++; return nativeOwner != 0 && IsWindow(nativeOwner) && IsWindowEnabled(nativeOwner); }, Thread.Sleep))
                        {
                            NonDialogWindows.Enqueue(new { window_handle = window.Handle.ToInt64(), @class = nativeClass, title = nativeTitle,
                                owner_handle = nativeOwner.ToInt64(), owner_same_process = ownerSameProcess, owner_enabled = true,
                                owner_enabled_first_sample = ownerEnabledFirst, owner_samples = ownerSamples,
                                observed_utc = DateTimeOffset.UtcNow, classification = "non-modal-dock-frame", controls_pressed = false });
                            continue;
                        }
                        var current = CaptureFingerprint(window.Handle);
                        if (DialogStructuralIdentity.MenuShadow(current.ClassName, current.Title, (current.ExtendedStyle & WsExLayered) != 0, current.Controls.Length,
                                Windows().Any(value => value.Visible && DialogStructuralIdentity.IsMenuWindow(ClassName(value.Handle)))))
                        {
                            NonDialogWindows.Enqueue(new { window_handle = window.Handle.ToInt64(), @class = current.ClassName, title = current.Title,
                                extended_style = current.ExtendedStyle, observed_utc = DateTimeOffset.UtcNow, classification = "popup-menu-shadow", controls_pressed = false });
                            continue;
                        }
                        if (DialogStructuralIdentity.HeadsUpInfoOverlay(current.ClassName, current.Title, current.Controls.Length, current.AutomationElements.Length))
                        {
                            NonDialogWindows.Enqueue(new { window_handle = window.Handle.ToInt64(), @class = current.ClassName, title = current.Title,
                                observed_utc = DateTimeOffset.UtcNow, classification = "passive-heads-up-overlay", grant = "H88-B14C", controls_pressed = false });
                            continue;
                        }
                        // A deferred declaration is left for the action's own HandleDeclared call.
                        // A WinForms form is classified on a settled capture (its child windows appear after it is shown).
                        if (DialogStructuralIdentity.IsWinFormsForm(current.ClassName))
                            _ = WinFormsSettle.Run<ActionWindowFingerprint>(current, () => IsWindow(window.Handle) && IsWindowVisible(window.Handle) ? CaptureFingerprint(window.Handle) : null,
                                value => JsonSerializer.SerializeToElement(value, JsonOptions.Default), () => DateTimeOffset.UtcNow, Thread.Sleep, out current);
                        if (Denied(current.ClassName + "\n" + current.Title) || !AllowList.Any(value => value.Deferred && StructureMatches(value, current)))
                            handlers[window.Handle] = HandleSafe(window.Handle);
                    }
                    foreach (var completed in handlers.Where(value => value.Value.IsCompleted).ToArray())
                    {
                        await completed.Value.ConfigureAwait(false);
                        handlers.Remove(completed.Key);
                        if (!IsWindow(completed.Key) || !IsWindowVisible(completed.Key))
                        {
                            Baseline.Remove(completed.Key);
                            Leases.TryRemove(completed.Key, out _);
                        }
                    }
                    await System.Threading.Tasks.Task.Delay(5, Stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                Failure ??= error;
                CloseUntilStopped();
            }
        }

        /// <summary>RECOVER1I M2: an observer that died must not leave the action blocked behind a dialog the global
        /// monitor delegated to this session. Until the action stops the session, every new modal window of this
        /// process (owner disabled) is closed with WM_CLOSE: nothing is pressed, never Yes. The action then fails
        /// with <see cref="Failure"/>.</summary>
        private void CloseUntilStopped()
        {
            try
            {
                while (!Stop.IsCancellationRequested && DateTimeOffset.UtcNow < Deadline)
                {
                    foreach (var window in Windows().Where(value => value.Visible && !Baseline.Contains(value.Handle)))
                    {
                        var owner = GetWindow(window.Handle, 4); // GW_OWNER
                        if (owner == 0 || IsWindowEnabled(owner)) continue;
                        Baseline.Add(window.Handle);
                        var observed = DateTimeOffset.UtcNow;
                        // Fingerprint before the close so the failure names the window's content; never blocks the close.
                        var fingerprintHash = "";
                        try { fingerprintHash = "sha256:" + HashFingerprint(CaptureFingerprint(window.Handle)); } catch { }
                        var posted = PostMessage(window.Handle, WmClose, 0, 0);
                        Events.Enqueue(new("observer-failed-closed", fingerprintHash, DialogPrivacy.PublicText(ClassName(window.Handle)), DialogPrivacy.PublicText(WindowText(window.Handle)),
                            null, null, null, posted ? "WM_CLOSE" : "WM_CLOSE_REJECTED", observed, DateTimeOffset.UtcNow));
                    }
                    Stop.Token.WaitHandle.WaitOne(50);
                }
            }
            catch { }
        }

        private async Task HandleSafe(nint window)
        {
            try { await Handle(window).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception error) { Failure ??= error; }
        }

        internal async Task HandleDeclared(nint window, Allow declared)
        {
            try { await Handle(window, declared).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception error) { Failure ??= error; }
        }

        private Allow? Match(nint window, ActionWindowFingerprint fingerprint, Allow? preferred)
        {
            if (Denied(fingerprint.ClassName + "\n" + fingerprint.Title)) return null;
            _ = GetWindowThreadProcessId(window, out var process);
            if (process != Environment.ProcessId || GetAncestor(window, 2) != window) return null;
            if (!Leases.TryGetValue(window, out var lease))
            {
                // A WinForms form gets a lease only from a settled capture.
                if (DialogStructuralIdentity.IsWinFormsForm(fingerprint.ClassName) &&
                    !WinFormsSettle.Run<ActionWindowFingerprint>(fingerprint, () => IsWindow(window) && IsWindowVisible(window) ? CaptureFingerprint(window) : null,
                        value => JsonSerializer.SerializeToElement(value, JsonOptions.Default), () => DateTimeOffset.UtcNow, Thread.Sleep, out fingerprint))
                    return null;
                var structures = AllowList.Where(value => StructureMatches(value, fingerprint))
                    .Select(value => DialogStructuralIdentity.Require(value.IdentityAlias)).DistinctBy(value => value.Sha256).ToArray();
                if (structures.Length != 1) return null;
                lease = structures[0];
                Leases[window] = lease;
            }
            // A lease survives content/selection/disabled changes, never class/title
            // changes or the hard deny-list. Only a declared named control is usable.
            if (DialogStructuralIdentity.CanonicalClass(fingerprint.ClassName) != lease.ClassName || DialogStructuralIdentity.NormalizeTitle(fingerprint.Title, lease) != lease.NormalizedTitle) return null;
            var candidates = AllowList.Where(value => DialogStructuralIdentity.Require(value.IdentityAlias).Sha256 == lease.Sha256 &&
                (preferred is null ? !value.Deferred : value.ControlClass == preferred.ControlClass && value.ControlText == preferred.ControlText)).ToArray();
            // Several declarations may share one audited structure (the same dialog with another button caption):
            // the one whose named control is present exactly once wins; none or several stay unknown.
            if (candidates.Length > 1)
                candidates = candidates.Where(value => fingerprint.Controls.Count(control =>
                    DialogStructuralIdentity.SameControlClass(control.ClassName, value.ControlClass) && control.Text == value.ControlText) == 1).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }

        // An undeclared or denied window's title is free text: only its public form is recorded.
        private void Enqueue(Event value, ActionWindowFingerprint content, Allow? declared, nint window) => Events.Enqueue(value with {
            DialogTitle = declared is null ? DialogPrivacy.PublicText(value.DialogTitle) : value.DialogTitle,
            StructuralIdentitySha256 = declared is null ? null : DialogStructuralIdentity.Require(declared.IdentityAlias).Sha256,
            DeclaredIdentityAlias = declared?.IdentityAlias, ContentFingerprint = content, WindowHandle = window.ToInt64(),
            SettleMs = Settles.TryGetValue(window, out var settle) ? settle.SettleMs : null,
            TransientStructureSha256 = Settles.TryGetValue(window, out var transient) ? transient.Transient : null,
            MonitorSettleMs = MonitorSettles.TryGetValue(window, out var monitor) ? monitor : null,
            AckRechecks = AckRechecks.TryGetValue(window, out var rechecks) ? rechecks : null
        });

        /// <summary>Windows disables a dialog while its own modal child (for example a selector or a
        /// confirmation it opened) is active; its buttons stay enabled. A user cannot press the parent
        /// then, so neither does the driver.</summary>
        private static bool ModalChildOpen(nint window) => IsWindow(window) && !IsWindowEnabled(window);

        /// <summary>Enabled, or present and declared to be enabled by its own preparation (which runs
        /// before the press; the press itself still requires an enabled control).</summary>
        private static bool Usable(DeclaredControl? control, Allow declared) => control is not null && (control.Enabled || declared.Prepare?.EnablesControl == true);

        /// <summary>Wait while the dialog is disabled by a modal child, at most until the session deadline.</summary>
        private async Task<bool> WaitWhileModalChild(nint window)
        {
            while (ModalChildOpen(window) && DateTimeOffset.UtcNow < Deadline)
                await System.Threading.Tasks.Task.Delay(25, Stop.Token).ConfigureAwait(false);
            return !ModalChildOpen(window);
        }

        /// <summary>Fail the action and close the dialog without pressing anything.</summary>
        private void Abandon(nint window, ApiException failure)
        {
            if (IsWindow(window)) _ = PostMessage(window, WmClose, 0, 0);
            Failure ??= failure;
        }

        private async Task Handle(nint window, Allow? preferred = null)
        {
            // Let the dialog settle: a declared dialog until its control is enabled (bounded),
            // anything else for a short moment so its final class/title is classified.
            var unknownSettle = DateTimeOffset.UtcNow.AddSeconds(1.5);
            var settle = DateTimeOffset.UtcNow.AddSeconds(15);
            // Drawing race: a window with the EXACT class and normalized title of a declared profile
            // whose structure is not a declared one yet (a file dialog before its address band) gets at
            // most DialogDeclaredSettle.Window beyond the generic wait, re-captured every 100 ms. Only
            // captures happen here; an undeclared form breaks at unknownSettle exactly as before.
            var race = new DialogDeclaredSettle(AllowList.SelectMany(Structures));
            DateTimeOffset? matchedUtc = null;
            do
            {
                if (!IsWindow(window)) return;
                var current = CaptureFingerprint(window);
                if (Denied(current.ClassName + "\n" + current.Title)) break;
                var candidate = Match(window, current, preferred);
                if (candidate is not null)
                {
                    matchedUtc ??= DateTimeOffset.UtcNow;
                    if (!ModalChildOpen(window) && NamedControl(window, current, candidate.ControlClass, candidate.ControlText, candidate.Activation) is { } named && Usable(named, candidate)) break;
                }
                else
                {
                    var drawing = !AllowList.Any(value => StructureMatches(value, current)) &&
                        race.Unmatched(JsonSerializer.SerializeToElement(current, JsonOptions.Default), DateTimeOffset.UtcNow, unknownSettle);
                    if (DateTimeOffset.UtcNow >= unknownSettle && !drawing) break;
                }
                await System.Threading.Tasks.Task.Delay(DateTimeOffset.UtcNow >= unknownSettle ? DialogDeclaredSettle.Interval : TimeSpan.FromMilliseconds(25), Stop.Token).ConfigureAwait(false);
                // A declared dialog busy with its own modal child keeps waiting (session-bounded).
            } while (DateTimeOffset.UtcNow < settle || (ModalChildOpen(window) && Leases.ContainsKey(window) && DateTimeOffset.UtcNow < Deadline));
            // Delphi reuses HWNDs: an episode never inherits an earlier episode's settle record.
            if (race.FirstUnmatchedUtc is null) Settles.TryRemove(window, out _);
            else Settles[window] = (matchedUtc is { } matched ? race.SettleMs(matched) : null, race.TransientStructureSha256);

            var fingerprint = CaptureFingerprint(window);
            var hash = "sha256:" + HashFingerprint(fingerprint);
            var observed = DateTimeOffset.UtcNow;
            if (Denied(fingerprint.ClassName + "\n" + fingerprint.Title))
            {
                await CancelDenied(window, fingerprint, hash, observed).ConfigureAwait(false);
                return;
            }
            var allowed = Match(window, fingerprint, preferred);
            if (allowed is null)
            {
                var posted = PostMessage(window, WmClose, 0, 0);
                var closeDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (IsWindow(window) && DateTimeOffset.UtcNow < closeDeadline)
                    await System.Threading.Tasks.Task.Delay(15, Stop.Token).ConfigureAwait(false);
                var closed = !IsWindow(window);
                Enqueue(new(closed ? "unknown-closed" : "unknown-close-failed", hash, fingerprint.ClassName, fingerprint.Title, null, null, null, posted ? "WM_CLOSE" : "WM_CLOSE_REJECTED", observed, DateTimeOffset.UtcNow), fingerprint, null, window);
                // Structure only: an unknown window (a file dialog's folder list, an edit value) never leaves the process.
                Failure ??= new ApiException(422, closed ? "ACTION_DIALOG_UNKNOWN" : "ACTION_DIALOG_UNKNOWN_CLOSE_FAILED", DialogPrivacy.PublicText(fingerprint.Title),
                    DialogPrivacy.PublicIdentity(JsonSerializer.SerializeToElement(fingerprint, JsonOptions.Default), hash));
                return;
            }
            if (!Usable(NamedControl(window, fingerprint, allowed.ControlClass, allowed.ControlText, allowed.Activation), allowed))
            {
                Enqueue(new("declared-control-unavailable", hash, fingerprint.ClassName, fingerprint.Title, null, allowed.ControlClass, allowed.ControlText, "WM_CLOSE_CONTROL_UNAVAILABLE", observed, DateTimeOffset.UtcNow), fingerprint, allowed, window);
                Abandon(window, new ApiException(422, "ACTION_DIALOG_CONTROL_UNAVAILABLE", allowed.ControlText));
                return;
            }
            // The monitor confirms independently after its own full capture, which takes several
            // seconds on large dialogs; wait long enough, but bounded.
            var delegation = WaitForDelegation(window, allowed, TimeSpan.FromSeconds(30));
            if (delegation.Rechecks > 0) AckRechecks[window] = delegation.Rechecks; else AckRechecks.TryRemove(window, out _);
            if (!delegation.Acknowledged)
            {
                Abandon(window, new ApiException(422, "ACTION_DIALOG_DELEGATION_NOT_ACKNOWLEDGED", allowed.ControlText, new
                {
                    fingerprint_sha256 = hash, window_handle = window.ToInt64(), outcome = delegation.Outcome, waited_ms = delegation.WaitedMs,
                    rechecks = delegation.Rechecks, last_mismatch_structure_sha256 = delegation.LastMismatchStructureSha256
                }));
                return;
            }
            var preparation = "";
            if (allowed.Prepare is not null)
            {
                try { preparation = allowed.Prepare.Name + ":" + allowed.Prepare.Run(window) + ";"; }
                catch
                {
                    // Preparation is part of the declared dialog action. Never leave its modal
                    // window behind when the preparation cannot prove that it completed.
                    if (IsWindow(window)) _ = PostMessage(window, WmClose, 0, 0);
                    throw;
                }
            }
            // Preparation may take time, and may have opened a modal child of this dialog: never press
            // the parent before that child has closed. Then re-audit content and revalidate the raw
            // deny-list and the exact named control immediately before activation.
            if (!await WaitWhileModalChild(window).ConfigureAwait(false))
            {
                Abandon(window, new ApiException(422, "ACTION_DIALOG_PARENT_BUSY", allowed.ControlText, new { window_handle = window.ToInt64() }));
                return;
            }
            fingerprint = CaptureFingerprint(window);
            hash = "sha256:" + HashFingerprint(fingerprint);
            if (Denied(fingerprint.ClassName + "\n" + fingerprint.Title))
            {
                await CancelDenied(window, fingerprint, hash, observed).ConfigureAwait(false);
                return;
            }
            if (ModalChildOpen(window) || Match(window, fingerprint, preferred) is null || NamedControl(window, fingerprint, allowed.ControlClass, allowed.ControlText, allowed.Activation) is not { Enabled: true } control)
            {
                Enqueue(new("declared-control-unavailable", hash, fingerprint.ClassName, fingerprint.Title, null, allowed.ControlClass, allowed.ControlText, "WM_CLOSE_CONTROL_UNAVAILABLE", observed, DateTimeOffset.UtcNow), fingerprint, allowed, window);
                Abandon(window, new ApiException(422, "ACTION_DIALOG_CONTROL_MISMATCH", allowed.ControlText));
                return;
            }
            var primaryActivatedUtc = DateTimeOffset.UtcNow;
            var activation = allowed.Then is null
                ? await Activate(window, control, allowed.Activation).ConfigureAwait(false)
                : await ActivateThenPrimary(window, control, allowed.Activation).ConfigureAwait(false);
            if (!activation.Delivered)
            {
                Abandon(window, new ApiException(422, "ACTION_DIALOG_CONTROL_REJECTED", allowed.ControlText, new { route = activation.Route }));
                return;
            }
            var actionName = preparation + activation.Route;
            var childModalOpened = activation.ChildModalOpened;
            if (allowed.Then is { } then)
            {
                var followUp = await PressThen(window, allowed, then, childModalOpened, primaryActivatedUtc).ConfigureAwait(false);
                if (followUp is null) return;
                actionName += ";THEN_CONTROL=" + then.ControlText;
            }
            if (allowed.AfterChild is { } afterChild)
            {
                var followUp = await PressAfterChild(window, control.Handle, fingerprint, afterChild, childModalOpened, primaryActivatedUtc, allowed).ConfigureAwait(false);
                if (followUp is null) return;
                actionName += ";AFTER_CHILD_CONTROL=" + afterChild.ControlText;
                childModalOpened = false;
            }
            // A hidden window counts as closed: Delphi hides and reuses dialog and popup-menu windows.
            var closeDeadlineAfterPress = DateTimeOffset.UtcNow.AddSeconds(childModalOpened ? 30 : 10);
            while (IsWindow(window) && IsWindowVisible(window) && DateTimeOffset.UtcNow < closeDeadlineAfterPress)
                await System.Threading.Tasks.Task.Delay(15, Stop.Token).ConfigureAwait(false);
            if (IsWindow(window) && IsWindowVisible(window))
            {
                if (Failure is null)
                {
                    Abandon(window, new ApiException(422, "ACTION_DIALOG_REMAINED_OPEN", allowed.ControlText));
                    return;
                }
                // A child dialog of this episode already failed the action: close the parent too.
                _ = PostMessage(window, WmClose, 0, 0);
                var recoveryDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
                while (IsWindow(window) && DateTimeOffset.UtcNow < recoveryDeadline)
                    await System.Threading.Tasks.Task.Delay(15, Stop.Token).ConfigureAwait(false);
                actionName += IsWindow(window) ? "_PARENT_CLOSE_FAILED" : "_PARENT_CLOSED_AFTER_CHILD_FAILURE";
            }
            Enqueue(new("handled", hash, fingerprint.ClassName, fingerprint.Title, control.Path, allowed.ControlClass, allowed.ControlText, actionName, observed, DateTimeOffset.UtcNow) { InvokedControl = Invoked(fingerprint, control, allowed) }, fingerprint, allowed, window);
        }

        // Latch a child during the primary, including one that closes before Invoke returns.
        // The ordinary activation routes and all non-Then declarations remain unchanged.
        private async Task<(bool Delivered, bool ChildModalOpened, string Route)> ActivateThenPrimary(nint window, DeclaredControl target, ControlActivation route)
        {
            using var observationStop = CancellationTokenSource.CreateLinkedTokenSource(Stop.Token);
            var observedChild = 0;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = System.Threading.Tasks.Task.Run(async () => {
                ready.SetResult();
                try
                {
                    while (!observationStop.IsCancellationRequested)
                    {
                        if (ModalChildOpen(window)) Interlocked.Exchange(ref observedChild, 1);
                        await System.Threading.Tasks.Task.Delay(5, observationStop.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
            });
            await ready.Task.ConfigureAwait(false);
            try
            {
                var activation = await Activate(window, target, route).ConfigureAwait(false);
                return (activation.Delivered, activation.ChildModalOpened || Volatile.Read(ref observedChild) != 0, activation.Route);
            }
            finally { observationStop.Cancel(); await observer.ConfigureAwait(false); }
        }

        /// <summary>Follow a non-closing primary on the same independently delegated episode.
        /// No second acknowledgement or expectation schema is needed, like AfterChild.</summary>
        private async Task<string?> PressThen(nint window, Allow allowed, ThenControl declared, bool childModalOpened, DateTimeOffset primaryActivatedUtc)
        {
            try { return await PressThenCore(window, allowed, declared, childModalOpened, primaryActivatedUtc).ConfigureAwait(false); }
            catch (Exception error)
            {
                await FailThen(window, allowed, "ACTION_DIALOG_THEN_CHECK_FAILED", "Follow-up capture failed: " + error.Message, DateTimeOffset.UtcNow).ConfigureAwait(false);
                return null;
            }
        }

        private async Task<string?> PressThenCore(nint window, Allow allowed, ThenControl declared, bool childModalOpened, DateTimeOffset primaryActivatedUtc)
        {
            var observed = DateTimeOffset.UtcNow;
            bool ChildObserved() => childModalOpened || ModalChildOpen(window) || Events.Any(value => value.ObservedUtc >= primaryActivatedUtc && value.WindowHandle != window.ToInt64());
            bool Open() => IsWindow(window) && IsWindowVisible(window);
            bool Same(ActionWindowFingerprint content) => Failure is null && StructureMatches(allowed, content) && Match(window, content, allowed) is not null;
            if (!Open() || ChildObserved())
            {
                await FailThen(window, allowed, "ACTION_DIALOG_THEN_CHECK_FAILED", "Primary closed the dialog or opened a child.", observed).ConfigureAwait(false);
                return null;
            }
            var content = CaptureFingerprint(window);
            if (Denied(content.ClassName + "\n" + content.Title))
            {
                await CancelDenied(window, content, "sha256:" + HashFingerprint(content), observed).ConfigureAwait(false);
                return null;
            }
            if (!Same(content))
            {
                await FailThen(window, allowed, "ACTION_DIALOG_THEN_CHECK_FAILED", "Post-primary structural identity changed.", observed).ConfigureAwait(false);
                return null;
            }
            string verified;
            try { verified = declared.Verify!.Name + ":" + declared.Verify.Run(window); }
            catch (Exception error)
            {
                await FailThen(window, allowed, "ACTION_DIALOG_THEN_CHECK_FAILED", declared.Verify!.Name + ":" + error.Message, observed).ConfigureAwait(false);
                return null;
            }
            // The named check may take time: re-audit before the one follow-up press.
            if (!Open())
            {
                await FailThen(window, allowed, "ACTION_DIALOG_THEN_CHECK_FAILED", "Dialog closed during verification.", observed).ConfigureAwait(false);
                return null;
            }
            content = CaptureFingerprint(window);
            if (Denied(content.ClassName + "\n" + content.Title))
            {
                await CancelDenied(window, content, "sha256:" + HashFingerprint(content), observed).ConfigureAwait(false);
                return null;
            }
            if (ChildObserved() || !Same(content) || NamedControl(window, content, declared.ControlClass, declared.ControlText, declared.Activation) is not { Enabled: true } target)
            {
                await FailThen(window, allowed, "ACTION_DIALOG_THEN_CHECK_FAILED", "Follow-up identity, child or control check failed.", observed).ConfigureAwait(false);
                return null;
            }
            var activation = await Activate(window, target, declared.Activation).ConfigureAwait(false);
            if (!activation.Delivered)
            {
                await FailThen(window, allowed, "ACTION_DIALOG_THEN_CHECK_FAILED", "Follow-up activation rejected: " + activation.Route, observed).ConfigureAwait(false);
                return null;
            }
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (Open() && DateTimeOffset.UtcNow < deadline)
                await System.Threading.Tasks.Task.Delay(15, Stop.Token).ConfigureAwait(false);
            if (Open())
            {
                await FailThen(window, allowed, "ACTION_DIALOG_REMAINED_OPEN", declared.ControlText, observed).ConfigureAwait(false);
                return null;
            }
            Enqueue(new("handled", "sha256:" + HashFingerprint(content), content.ClassName, content.Title, target.Path, declared.ControlClass, declared.ControlText,
                "THEN_" + verified + ";" + activation.Route, observed, DateTimeOffset.UtcNow), content, allowed, window);
            return activation.Route;
        }

        /// <summary>Never try the follow-up after a mismatch. Use only an independently declared
        /// Cancel on this same structure, with its preparation and the modal-child guard.</summary>
        private async Task FailThen(nint window, Allow allowed, string code, string reason, DateTimeOffset observed)
        {
            // HWNDs can be reused after a primary closes: do not clean up another process.
            _ = GetWindowThreadProcessId(window, out var process);
            if (process != Environment.ProcessId)
            {
                Failure ??= new ApiException(422, code, reason + ";Window no longer belongs to this process.");
                return;
            }
            try
            {
                if (IsWindow(window) && IsWindowVisible(window))
                {
                    var content = CaptureFingerprint(window);
                    if (Denied(content.ClassName + "\n" + content.Title))
                    {
                        await CancelDenied(window, content, "sha256:" + HashFingerprint(content), observed).ConfigureAwait(false);
                        return;
                    }
                    var cancels = AllowList.Where(value => value.ControlText == "Cancel" && StructureMatches(value, content) && Match(window, content, value) is not null).ToArray();
                    if (!ModalChildOpen(window) && cancels.Length == 1)
                    {
                        var cancel = cancels[0];
                        try
                        {
                            var preparation = cancel.Prepare is null ? "" : cancel.Prepare.Name + ":" + cancel.Prepare.Run(window) + ";";
                            content = CaptureFingerprint(window);
                            if (Denied(content.ClassName + "\n" + content.Title))
                            {
                                await CancelDenied(window, content, "sha256:" + HashFingerprint(content), observed).ConfigureAwait(false);
                                return;
                            }
                            if (!ModalChildOpen(window) && StructureMatches(cancel, content) && Match(window, content, cancel) is not null &&
                                NamedControl(window, content, cancel.ControlClass, cancel.ControlText, cancel.Activation) is { Enabled: true } target)
                            {
                                var activation = await Activate(window, target, cancel.Activation).ConfigureAwait(false);
                                Enqueue(new(activation.Delivered ? "handled" : "declared-control-unavailable", "sha256:" + HashFingerprint(content), content.ClassName, content.Title,
                                    target.Path, cancel.ControlClass, cancel.ControlText, "THEN_FAILURE_CANCEL;" + preparation + activation.Route, observed, DateTimeOffset.UtcNow), content, cancel, window);
                            }
                        }
                        catch (Exception error) { reason += ";Cancel preparation failed: " + error.Message; }
                    }
                    Enqueue(new("then-check-failed", "sha256:" + HashFingerprint(content), content.ClassName, content.Title, null, allowed.ControlClass, allowed.ControlText,
                        code + ":" + reason, observed, DateTimeOffset.UtcNow), content, allowed, window);
                }
            }
            catch (Exception error) { reason += ";Cancel capture failed: " + error.Message; }
            Abandon(window, new ApiException(422, code, reason));
        }

        /// <summary>Press the declared follow-up control once the child modal opened by the first press has closed.</summary>
        private async Task<string?> PressAfterChild(nint window, nint primary, ActionWindowFingerprint before, AfterChildControl declared, bool childModalOpened, DateTimeOffset primaryActivatedUtc, Allow allowed)
        {
            var observed = DateTimeOffset.UtcNow;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            var childEpisodeObserved = childModalOpened;
            DeclaredControl? followUp = null;
            var content = before;
            while (IsWindow(window) && DateTimeOffset.UtcNow < deadline)
            {
                if (!IsWindowEnabled(window) || !IsWindowEnabled(primary))
                    childEpisodeObserved = true;
                childEpisodeObserved = childEpisodeObserved || Events.Any(value => value.ObservedUtc >= primaryActivatedUtc &&
                    (value.DialogClass != before.ClassName || value.DialogTitle != before.Title));
                if (childEpisodeObserved && IsWindowEnabled(window))
                {
                    content = CaptureFingerprint(window);
                    if (Denied(content.ClassName + "\n" + content.Title))
                    {
                        // OWNER H240: a parent that turned into a sign-in (or licence/account) window is closed by WM_CLOSE
                        // only (Abandon presses nothing), the incident is recorded and the action fails with the denied code.
                        Enqueue(new("denied-closed", "sha256:" + HashFingerprint(content), content.ClassName, content.Title, null, null, null,
                            "WM_CLOSE", observed, DateTimeOffset.UtcNow), content, null, window);
                        Abandon(window, new ApiException(403, DialogStructuralIdentity.DeniedCode(content.ClassName, content.Title), DialogStructuralIdentity.DeniedMessage(content.ClassName, content.Title, DialogPrivacy.PublicText(content.Title)), new { dialog_class = content.ClassName, dialog_title = DialogPrivacy.PublicText(content.Title) }));
                        return null;
                    }
                    followUp = NamedControl(window, content, declared.ControlClass, declared.ControlText, declared.Activation);
                    if (followUp is { Enabled: true }) break;
                }
                await System.Threading.Tasks.Task.Delay(15, Stop.Token).ConfigureAwait(false);
            }
            if (followUp is not { Enabled: true } target)
            {
                Abandon(window, new ApiException(422, "ACTION_DIALOG_AFTER_CHILD_CONTROL_UNAVAILABLE", declared.ControlText));
                return null;
            }
            // A failed child (its preparation refused, or an unknown dialog) ends the chain: the
            // follow-up is never pressed and the parent is closed without committing.
            if (Failure is not null)
            {
                Abandon(window, new ApiException(422, "ACTION_DIALOG_AFTER_CHILD_ABORTED", declared.ControlText));
                return null;
            }
            var activation = await Activate(window, target, declared.Activation).ConfigureAwait(false);
            if (!activation.Delivered)
            {
                Abandon(window, new ApiException(422, "ACTION_DIALOG_AFTER_CHILD_CONTROL_REJECTED", declared.ControlText, new { route = activation.Route }));
                return null;
            }
            Enqueue(new("handled", "sha256:" + HashFingerprint(content), content.ClassName, content.Title, target.Path, declared.ControlClass, declared.ControlText,
                "AFTER_CHILD_" + activation.Route, observed, DateTimeOffset.UtcNow), content, allowed, window);
            return activation.Route;
        }

        /// <summary>Denied (license/sign-in/account/365) dialog: press only its exact Cancel, close, record the incident and
        /// fail; a sign-in window fails with ALTIUM_SIGN_IN_REQUIRED, never an advisory pass (OWNER H240).</summary>
        private Task CancelDenied(nint window, ActionWindowFingerprint fingerprint, string hash, DateTimeOffset observed)
        {
            var cancel = fingerprint.Controls.Where(value => value.ClassName.Contains("Btn", StringComparison.OrdinalIgnoreCase) && value.Text.Equals("Cancel", StringComparison.OrdinalIgnoreCase)).ToArray();
            var action = "WM_CLOSE";
            if (cancel.Length == 1 && ResolveControl(window, cancel[0].Path) is var handle && handle != 0 &&
                SendMessageTimeout(handle, BmClick, UIntPtr.Zero, 0, SmtoAbortIfHung, 1000, out _) != 0)
                action = "EXACT_CANCEL";
            if (IsWindow(window)) _ = PostMessage(window, WmClose, 0, 0);
            var control = cancel.Length == 1 ? cancel[0] : null;
            Enqueue(new("denied-cancelled", hash, fingerprint.ClassName, fingerprint.Title, control?.Path, control?.ClassName, control?.Text, action, observed, DateTimeOffset.UtcNow), fingerprint, null, window);
            Failure ??= new ApiException(403, DialogStructuralIdentity.DeniedCode(fingerprint.ClassName, fingerprint.Title), DialogStructuralIdentity.DeniedMessage(fingerprint.ClassName, fingerprint.Title, DialogPrivacy.PublicText(fingerprint.Title)), new { dialog_class = fingerprint.ClassName, dialog_title = DialogPrivacy.PublicText(fingerprint.Title) });
            return Task.CompletedTask;
        }

        /// <summary>Press <paramref name="target"/> once through the declared route.</summary>
        private async Task<(bool Delivered, bool ChildModalOpened, string Route)> Activate(nint window, DeclaredControl target, ControlActivation activation)
        {
            if (activation == ControlActivation.MenuItemMouse)
                return await ActivateMenuItem(window, target).ConfigureAwait(false);
            if (activation == ControlActivation.WindowClose)
            {
                var posted = PostMessage(window, WmClose, 0, 0);
                await System.Threading.Tasks.Task.Delay(250, Stop.Token).ConfigureAwait(false);
                return (posted, false, "WM_CLOSE_DECLARED");
            }
            bool ChildModal() => IsWindow(window) && (!IsWindowEnabled(window) || !target.Enabled);
            if (activation == ControlActivation.UiaInvoke)
            {
                if (target.Element is null || !target.Element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                    return (false, false, "UIA_INVOKE_UNAVAILABLE");
                // Invoke returns once the button handled the click; a button that opens another modal
                // may not return until it closes, so wait bounded and judge by the window state.
                var invoke = System.Threading.Tasks.Task.Run(() => ((InvokePattern)pattern).Invoke());
                var returned = await System.Threading.Tasks.Task.WhenAny(invoke, System.Threading.Tasks.Task.Delay(5000, Stop.Token)).ConfigureAwait(false) == invoke;
                await System.Threading.Tasks.Task.Delay(250, Stop.Token).ConfigureAwait(false);
                var child = ChildModal();
                var delivered = (returned && invoke.IsCompletedSuccessfully) || child || !IsWindow(window) || !IsWindowVisible(window);
                return (delivered, child, child ? "UIA_INVOKE_CHILD_MODAL_OPENED" : "UIA_INVOKE");
            }
            if (activation == ControlActivation.ButtonMessage)
            {
                // A control that opens a modal blocks the send until the modal closes,
                // so a timed-out send with a modal now open still counts as delivered.
                var sent = SendMessageTimeout(target.Handle, BmClick, UIntPtr.Zero, 0, SmtoAbortIfHung, 1000, out _) != 0;
                await System.Threading.Tasks.Task.Delay(250, Stop.Token).ConfigureAwait(false);
                var child = ChildModal();
                return (sent || child, child, child ? "BM_CLICK_CHILD_MODAL_OPENED" : "BM_CLICK");
            }
            if (!GetClientRect(target.Handle, out var bounds))
                return (false, false, "EXACT_CONTROL_MOUSE_BOUNDS_UNAVAILABLE");
            var point = (nint)(((Math.Max(0, bounds.Bottom - bounds.Top) / 2) << 16) | (Math.Max(0, bounds.Right - bounds.Left) / 2 & 0xffff));
            var down = SendMessageTimeout(target.Handle, WmLButtonDown, (UIntPtr)1, point, SmtoAbortIfHung, 1000, out _) != 0;
            await System.Threading.Tasks.Task.Delay(25, Stop.Token).ConfigureAwait(false);
            if (down && ChildModal())
                return (true, true, "EXACT_CONTROL_MOUSE_DOWN_CHILD_MODAL_OPENED");
            var up = SendMessageTimeout(target.Handle, WmLButtonUp, UIntPtr.Zero, point, SmtoAbortIfHung, 1000, out _) != 0;
            await System.Threading.Tasks.Task.Delay(250, Stop.Token).ConfigureAwait(false);
            var opened = ChildModal();
            return (down && (up || opened), opened, opened ? "EXACT_CONTROL_MOUSE_CHILD_MODAL_OPENED" : "EXACT_CONTROL_MOUSE");
        }

        /// <summary>Press one menu item: left-button down/up messages to the popup window at the item's
        /// centre. The centre must lie inside exactly this one item and inside the window's client area.
        /// No cursor movement or global input; the popup handles the messages like a click.</summary>
        private async Task<(bool Delivered, bool ChildModalOpened, string Route)> ActivateMenuItem(nint window, DeclaredControl target)
        {
            if (target.Element is null)
                return (false, false, "MENU_ITEM_MOUSE_UNAVAILABLE");
            System.Windows.Rect bounds;
            try { bounds = target.Element.Current.BoundingRectangle; }
            catch (ElementNotAvailableException) { return (false, false, "MENU_ITEM_MOUSE_UNAVAILABLE"); }
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
                return (false, false, "MENU_ITEM_MOUSE_BOUNDS_UNAVAILABLE");
            var centre = new MenuPoint { X = checked((int)Math.Floor(bounds.Left + bounds.Width / 2)), Y = checked((int)Math.Floor(bounds.Top + bounds.Height / 2)) };
            var hits = DialogAutomationCapture.Descendants(window).Elements.Where(value => value.ControlType == "ControlType.MenuItem" && Contains(value.Native, centre)).ToArray();
            var point = centre;
            if (hits.Length != 1 || !Automation.Compare(hits[0].Native, target.Element) || !ScreenToClient(window, ref point) || !GetClientRect(window, out var client) ||
                point.X < client.Left || point.X >= client.Right || point.Y < client.Top || point.Y >= client.Bottom)
                return (false, false, "MENU_ITEM_MOUSE_CENTRE_AMBIGUOUS");
            var packed = (nint)((point.Y << 16) | (point.X & 0xffff));
            var delivered = PostMessage(window, WmLButtonDown, 1, packed) && PostMessage(window, WmLButtonUp, 0, packed);
            await System.Threading.Tasks.Task.Delay(250, Stop.Token).ConfigureAwait(false);
            return (delivered, false, "MENU_ITEM_MOUSE");
        }

        private static bool Contains(AutomationElement element, MenuPoint point)
        {
            try { return element.Current.BoundingRectangle.Contains(point.X, point.Y); }
            catch (ElementNotAvailableException) { return false; }
        }

        /// <summary>A declared control: a child window (Win32/VCL) or a UI Automation button (WPF).</summary>
        internal sealed record DeclaredControl(string Path, nint Handle, AutomationElement? Element)
        {
            internal bool Enabled
            {
                get
                {
                    if (Handle != 0) return IsWindowEnabled(Handle);
                    try { return Element?.Current.IsEnabled == true; }
                    catch (ElementNotAvailableException) { return false; }
                }
            }
        }

        /// <summary>The pressed control, described by its own label from the capture that preceded the press
        /// (never other window text). NamedControl already proved the label equals the declared text.</summary>
        private static DialogInvokedControl Invoked(ActionWindowFingerprint fingerprint, DeclaredControl control, Allow allowed)
        {
            var activation = allowed.Activation.ToString();
            if (allowed.Activation is ControlActivation.UiaInvoke or ControlActivation.MenuItemMouse)
            {
                var element = fingerprint.AutomationElements.FirstOrDefault(value => value.Path == control.Path);
                return (element is null ? null : DialogInvokedControl.Uia(element.Name, element.ClassName, element.ControlType, element.AutomationId, allowed.ControlText, allowed.ControlClass, activation))
                    ?? new(allowed.ControlText, null, null, allowed.ControlClass, DialogInvokedControl.MatchedByUiaName, activation);
            }
            var child = fingerprint.Controls.FirstOrDefault(value => value.Path == control.Path);
            return (child is null ? null : DialogInvokedControl.Win32(child.Text, child.ClassName, child.ControlId, allowed.ControlText, allowed.ControlClass, activation))
                ?? new(allowed.ControlText, null, null, allowed.ControlClass, DialogInvokedControl.MatchedByWindowText, activation);
        }

        /// <summary>The control with exactly this class and caption, when it is unique in the dialog.</summary>
        private static DeclaredControl? NamedControl(nint window, ActionWindowFingerprint fingerprint, string controlClass, string controlText, ControlActivation activation)
        {
            if (activation is ControlActivation.UiaInvoke or ControlActivation.MenuItemMouse)
            {
                var windowClass = fingerprint.ClassName;
                bool IsTarget(string type, string kind, string name) => (activation == ControlActivation.MenuItemMouse
                    ? DialogStructuralIdentity.IsMenuItemTarget(windowClass, type)
                    : DialogStructuralIdentity.IsUiaInvokeTarget(windowClass, type)) && DialogStructuralIdentity.SameControlClass(kind, controlClass) && name == controlText;
                if (fingerprint.AutomationElements.Count(value => IsTarget(value.ControlType, value.ClassName, value.Name)) != 1)
                    return null;
                var live = DialogAutomationCapture.Descendants(window).Elements.Where(value => IsTarget(value.ControlType, value.ClassName, value.Name)).ToArray();
                return live.Length == 1 ? new(live[0].Path, 0, live[0].Native) : null;
            }
            var named = fingerprint.Controls.Where(value => DialogStructuralIdentity.SameControlClass(value.ClassName, controlClass) && value.Text == controlText).ToArray();
            if (named.Length != 1) return null;
            var handle = ResolveControl(window, named[0].Path);
            return handle == 0 ? null : new(named[0].Path, handle, null);
        }

        /// <summary>Outcome of <see cref="WaitForDelegation"/>: <c>acknowledged</c>, <c>not-acknowledged</c> (no
        /// acknowledgement before the deadline), <c>acknowledged-not-matching</c> (acknowledged, but no later
        /// capture matched the declared structure and control), <c>expired</c>, <c>window-gone</c>,
        /// <c>session-stopped</c> or <c>invalid</c>. <c>Rechecks</c> counts captures after the acknowledgement that
        /// did not match yet (a repaint); <c>LastMismatchStructureSha256</c> is the last such structure.</summary>
        internal sealed record DelegationWait(bool Acknowledged, string Outcome, int WaitedMs, int Rechecks, string? LastMismatchStructureSha256);

        /// <summary>Wait for <see cref="DialogPolicyMonitor"/>'s independent acknowledgement of this exact episode.</summary>
        internal DelegationWait WaitForDelegation(nint window, Allow allowed, TimeSpan timeout)
        {
            var path = ExpectationPath + ".delegated-" + window.ToInt64().ToString() + ".json";
            var started = DateTimeOffset.UtcNow;
            var deadline = started + timeout;
            var acknowledged = false;
            var rechecks = 0;
            string? lastMismatch = null;
            DelegationWait Result(string outcome) => new(outcome == "acknowledged", outcome, (int)(DateTimeOffset.UtcNow - started).TotalMilliseconds, rechecks, lastMismatch);
            while (!Stop.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                    var root = document.RootElement;
                    if (root.GetProperty("schema").GetString() == "org.etch.action-dialog-delegation" && root.GetProperty("version").GetString() == "3.0.0" &&
                        root.GetProperty("process_id").GetInt32() == Environment.ProcessId && root.GetProperty("action").GetString() == Action &&
                        root.GetProperty("session_id").GetString() == Path.GetFileNameWithoutExtension(ExpectationPath) &&
                        root.GetProperty("process_started_utc").GetDateTimeOffset() == ProcessStartedUtc &&
                        root.GetProperty("window_handle").GetInt64() == window.ToInt64() &&
                        Structures(allowed).Any(profile => profile.Sha256 == root.GetProperty("structural_identity_sha256").GetString()) &&
                        root.GetProperty("allowed_controls").EnumerateArray().Any(value => value.GetProperty("control_class").GetString() == allowed.ControlClass && value.GetProperty("control_text").GetString() == allowed.ControlText))
                    {
                        if (root.GetProperty("expires_utc").GetDateTimeOffset() <= DateTimeOffset.UtcNow) return Result("expired");
                        acknowledged = true;
                        if (root.TryGetProperty("settle_ms", out var monitorSettle) && monitorSettle.ValueKind == JsonValueKind.Number)
                            MonitorSettles[window] = monitorSettle.GetInt32();
                        else
                            MonitorSettles.TryRemove(window, out _);
                        // A capture taken while the dialog repaints (a large selector filling its rows) may not
                        // match for a moment. One such capture used to fail the episode; it is re-checked until
                        // the deadline instead. Nothing is pressed unless a capture matches.
                        var current = CaptureFingerprint(window);
                        if (StructureMatches(allowed, current) && Match(window, current, allowed) is not null) return Result("acknowledged");
                        if (!IsWindow(window)) return Result("window-gone");
                        rechecks++;
                        try { lastMismatch = DialogStructuralIdentity.FromContent(JsonSerializer.SerializeToElement(current, JsonOptions.Default)).Sha256; }
                        catch (InvalidDataException) { lastMismatch = null; }
                        Thread.Sleep(DialogDeclaredSettle.Interval);
                        continue;
                    }
                }
                catch (IOException) { }      // not written yet
                catch (JsonException) { }    // partially written
                catch (KeyNotFoundException) { return Result("invalid"); }
                Thread.Sleep(10);
            }
            return Result(Stop.IsCancellationRequested ? "session-stopped" : acknowledged ? "acknowledged-not-matching" : "not-acknowledged");
        }
    }

    internal sealed class Driver : IDisposable
    {
        private readonly Session session;
        private bool disposed;
        internal Driver(Session session) => this.session = session;
        /// <summary>Wait up to <paramref name="settle"/> for late dialogs, stop observing, and throw the first failure.</summary>
        internal Event[] Complete(TimeSpan settle)
        {
            var deadline = DateTimeOffset.UtcNow + settle;
            while (DateTimeOffset.UtcNow < deadline && session.Failure is null)
                Thread.Sleep(20);
            session.Stop.Cancel();
            try { session.Task.Wait(TimeSpan.FromSeconds(2)); } catch { }
            if (session.Failure is not null) throw session.Failure;
            return session.Events.ToArray();
        }
        internal Event[] Snapshot() => session.Events.ToArray();
        /// <summary>Handle a <see cref="Allow.Deferred"/> declaration on a dialog the action opened itself.</summary>
        internal Task HandleDeclared(nint window, Allow declared) => session.HandleDeclared(window, declared);
        internal Exception? Failure => session.Failure;
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            session.Stop.Cancel();
            try { session.Task.Wait(500); } catch { }
            lock (Gate) if (ReferenceEquals(Active, session)) Active = null;
            try { foreach (var path in Directory.GetFiles(Path.GetDirectoryName(session.ExpectationPath)!, Path.GetFileName(session.ExpectationPath) + ".delegated-*.json")) File.Delete(path); } catch { }
            try { File.Delete(session.ExpectationPath); } catch { }
            session.Stop.Dispose();
        }
    }

    private static readonly DateTimeOffset ProcessStartedUtc = new(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());

    /// <summary>The one visible top-level window of this process with exactly this (canonical) class
    /// and title, or 0.</summary>
    internal static nint OwnVisibleWindow(string className, string title)
    {
        var matches = Windows().Where(value => value.Visible && DialogStructuralIdentity.CanonicalClass(ClassName(value.Handle)) == className && WindowText(value.Handle) == title).Select(value => value.Handle).ToArray();
        return matches.Length == 1 ? matches[0] : 0;
    }

    private static bool Denied(string value) => DialogStructuralIdentity.Denied(value, "");
    /// <summary>The structural identity this policy computes for a live dialog (census/profile capture).</summary>
    internal static DialogStructuralIdentity.Profile IdentityOf(nint window) =>
        DialogStructuralIdentity.FromContent(JsonSerializer.SerializeToElement(CaptureFingerprint(window), JsonOptions.Default));

    private static ActionWindowFingerprint CaptureFingerprint(nint window)
    {
        var controls = new List<ActionControlFingerprint>();
        EnumerateChildren(window, "", controls);
        var automation = CaptureAutomation(window);
        return new(ClassName(window), WindowText(window), StableControlId(window), Style(window), ExtendedStyle(window), automation.Status, automation.Elements, controls.ToArray());
    }
    private static void EnumerateChildren(nint parent, string parentPath, List<ActionControlFingerprint> output)
    {
        var children = new List<nint>();
        _ = EnumChildWindows(parent, (window, _) => { if (GetParent(window) == parent) children.Add(window); return true; }, IntPtr.Zero);
        for (var index = 0; index < children.Count; index++)
        {
            var child = children[index];
            var path = string.IsNullOrEmpty(parentPath) ? index.ToString() : parentPath + "/" + index;
            output.Add(new(path, ClassName(child), WindowText(child), StableControlId(child), Style(child), ExtendedStyle(child)));
            EnumerateChildren(child, path, output);
        }
    }
    private static (string Status, ActionAutomationFingerprint[] Elements) CaptureAutomation(nint window)
    {
        var (status, elements) = DialogAutomationCapture.Descendants(window);
        return (status, elements.Select(value => new ActionAutomationFingerprint(value.Path, value.ControlType, value.ClassName, value.Name, value.AutomationId, value.FrameworkId)).ToArray());
    }
    private static nint ResolveControl(nint root, string path)
    {
        var current = root;
        foreach (var value in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(value, out var index) || index < 0) return IntPtr.Zero;
            var children = new List<nint>();
            _ = EnumChildWindows(current, (window, _) => { if (GetParent(window) == current) children.Add(window); return true; }, IntPtr.Zero);
            if (index >= children.Count) return IntPtr.Zero;
            current = children[index];
        }
        return current;
    }
    /// <summary>WM_GETTEXT with a 250 ms bound; when a busy window does not answer in time, the caption stored in the
    /// window itself (InternalGetWindowText, no message), so a slow editor is not captured with an empty title.</summary>
    private static string WindowText(nint window)
    {
        var value = new StringBuilder(4096);
        if (SendMessageTimeoutText(window, 0x000d, (UIntPtr)value.Capacity, value, SmtoAbortIfHung, 250, out _) != IntPtr.Zero) return value.ToString();
        value.Clear();
        return InternalGetWindowText(window, value, value.Capacity) > 0 ? value.ToString() : "";
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int InternalGetWindowText(nint window, StringBuilder text, int capacity);
    private static string ClassName(nint window) { var value = new StringBuilder(256); _ = GetClassName(window, value, value.Capacity); return value.ToString(); }
    private static int? StableControlId(nint window) { var value = GetDlgCtrlID(window); return value is >= 0 and <= ushort.MaxValue ? value : null; }
    private static long Style(nint window) => GetWindowLongPtr(window, -16).ToInt64();
    private static long ExtendedStyle(nint window) => GetWindowLongPtr(window, -20).ToInt64();
    /// <summary>The full content fingerprint (class, title, structure and every control text) of one window, as recorded in incidents.</summary>
    internal static string ContentSha256(nint window) => "sha256:" + HashFingerprint(CaptureFingerprint(window));

    private static string HashFingerprint(ActionWindowFingerprint value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions.Default))).ToLowerInvariant();
    private static Window[] Windows()
    {
        var values = new List<Window>();
        _ = EnumWindows((window, ignored) => { _ = GetWindowThreadProcessId(window, out var process); if (process == (uint)Environment.ProcessId) values.Add(new(window, IsWindowVisible(window))); return true; }, IntPtr.Zero);
        return values.ToArray();
    }
    private sealed record Window(nint Handle, bool Visible);
    private sealed record ActionWindowFingerprint(string ClassName, string Title, int? ControlId, long Style, long ExtendedStyle, string AutomationStatus, ActionAutomationFingerprint[] AutomationElements, ActionControlFingerprint[] Controls);
    private sealed record ActionAutomationFingerprint(string Path, string ControlType, string ClassName, string Name, string AutomationId, string FrameworkId);
    private sealed record ActionControlFingerprint(string Path, string ClassName, string Text, int? ControlId, long Style, long ExtendedStyle);
    private delegate bool WindowCallback(nint window, nint parameter);
    private struct Rect { internal int Left; internal int Top; internal int Right; internal int Bottom; }
    private struct MenuPoint { internal int X; internal int Y; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, WindowCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern nint GetParent(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rectangle);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint window, ref MenuPoint point);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] private static extern nint SendMessageTimeout(nint window, uint message, UIntPtr wParam, nint lParam, uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)] private static extern nint SendMessageTimeoutText(nint window, uint message, UIntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out UIntPtr result);
}
