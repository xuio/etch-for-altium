using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>Pure, shared dialog structure matcher. Content is audit, never authority.</summary>
internal static class DialogStructuralIdentity
{
    internal sealed record Profile(string ClassName, string NormalizedTitle, string? TitlePattern, string[] Skeleton)
    {
        internal string Sha256 => "sha256:" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { className = ClassName, title = NormalizedTitle, skeleton = Skeleton.Order(StringComparer.Ordinal).Distinct().ToArray() }))).ToLowerInvariant();
    }

    private static readonly Lazy<Dictionary<string, Profile>> Profiles = new(LoadProfiles);
    private static readonly HashSet<string> Adornments = new(StringComparer.Ordinal) { "ScrollBar", "TThemedScrollBar", "tooltips_class32" };

    // Checked against raw class/title BEFORE normalization, profile lookup or a lease.
    internal static bool Denied(string className, string title) => DialogTextMatch.Deny(className + "\n" + title, DeniedPattern) || CamelSignIn(className);

    internal const string DeniedPattern = @"license|licensing|sign[\s_-]*in|signin|\blog[\s_-]*in\b|\blogin\b|\ba365\b|account|altium[\s_-]*365|enterprise[\s_-]*login|workspace[\s_-]*(login|sign)";
    internal const string SignInPattern = @"\bsign[\s_-]*in\b|\bsignin\b|\blog[\s_-]*in\b|\blogin\b|\ba365\b|altium[\s_-]*365|enterprise[\s_-]*login|workspace[\s_-]*(login|sign)|account";
    internal const string CamelDeniedPattern = @"Sign_?[Ii]n|Log_?[Ii]n|A365|Account|Licen[cs]";
    internal const string CamelSignInPattern = @"Sign_?[Ii]n|Log_?[Ii]n|A365|Account";

    /// <summary>Precompile the deny patterns (the monitor calls this once at start).</summary>
    internal static void WarmDenyPatterns()
    {
        DialogTextMatch.Warm([DeniedPattern, SignInPattern]);
        DialogTextMatch.Warm([CamelDeniedPattern, CamelSignInPattern], ignoreCase: false);
    }

    // Form class names are CamelCase without word breaks (TEnterpriseSignInForm, TA365LoginDlg).
    private static bool CamelSignIn(string className) => DialogTextMatch.Deny(className, CamelDeniedPattern, ignoreCase: false);

    // Altium 365 / account sign-in (owner rule 2026-12-06, OWNER H240 2026-12-11): etch never triggers, uses or completes
    // a sign-in. A matching window is closed by WM_CLOSE without any input (the only button etch may ever press on it is
    // the exact Cancel), the incident is recorded and the job FAILS with SignInCode: no advisory pass, no resubmit.
    internal const string SignInCode = "ALTIUM_SIGN_IN_REQUIRED";
    internal const string SignInMessage = "Altium opened an Altium 365 / account sign-in window. etch never signs in: it closed the window without typing anything, recorded the incident and stopped this job (owner rule H240). Sign in to Altium yourself, then retry.";
    internal static bool SignIn(string className, string title) => DialogTextMatch.Deny(className + "\n" + title, SignInPattern)
        || DialogTextMatch.Deny(className, CamelSignInPattern, ignoreCase: false);

    // A WinForms window class carries a per-build app-domain suffix: WindowsForms10.Window.8.app.0.1320344_r3_ad1.
    private static readonly Regex WinFormsClass = new(@"^WindowsForms10\.(?<kind>[A-Za-z0-9]+(\.[0-9a-f]+)?)\.app\.[0-9]+\.[0-9a-f]+(_r[0-9]+_ad[0-9]+)?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    internal static bool IsWinFormsWindow(string className) => WinFormsClass.IsMatch(className) && className.StartsWith("WindowsForms10.Window.", StringComparison.Ordinal);

    /// <summary>Titles of native progress windows etch waits for (they close by themselves and have nothing to press).</summary>
    internal static readonly string[] ProgressWindowTitles = ["Draftsman"];

    /// <summary>A pure progress window: Draftsman's "Updating Board Information" ("Waiting for background
    /// tasks") is a WinForms window with exactly one progress bar, text labels and nothing that takes input.
    /// It disables Altium's main window while Draftsman finishes, then closes by itself. etch waits for it;
    /// it never presses, closes or types into it. Anything else (a button, edit, list, menu, a denied
    /// class/title, a second progress bar or another title) is not a progress window and is classified as usual.</summary>
    internal static bool ProgressWindow(JsonElement content)
    {
        var className = Text(content, "className");
        var title = Text(content, "title");
        if (Denied(className, title) || !IsWinFormsWindow(className) || !ProgressWindowTitles.Contains(title, StringComparer.Ordinal)) return false;
        if (!content.TryGetProperty("automationElements", out var automation) || automation.ValueKind != JsonValueKind.Array) return false;
        var progressBars = 0;
        foreach (var element in automation.EnumerateArray())
        {
            var type = Text(element, "controlType");
            if (type == "ControlType.ProgressBar") { progressBars++; continue; }
            if (type is not ("ControlType.Pane" or "ControlType.Text" or "ControlType.TitleBar")) return false;
            if (Denied("", Text(element, "name"))) return false;
        }
        if (progressBars != 1) return false;
        if (!content.TryGetProperty("controls", out var controls) || controls.ValueKind != JsonValueKind.Array) return false;
        foreach (var control in controls.EnumerateArray())
        {
            var kind = Text(control, "className");
            if (!WinFormsClass.IsMatch(kind)) return false;
            var part = WinFormsClass.Match(kind).Groups["kind"].Value;
            // Window = panel/progress bar host, Static = label; nothing else (no BUTTON, EDIT, COMBOBOX, ...).
            if (!(part.StartsWith("Window", StringComparison.Ordinal) || part == "Static")) return false;
        }
        return true;
    }
    /// <summary>The job error code of a denied window: the sign-in code for sign-in/account windows, else the licence deny code.</summary>
    internal static string DeniedCode(string className, string title) => SignIn(className, title) ? SignInCode : "ACTION_DIALOG_SIGNIN_LICENSE_DENIED";
    internal static string DeniedMessage(string className, string title, string other) => SignIn(className, title) ? SignInMessage : other;

    // Native floating dock frames are not dialogs. Keep this exception narrower
    // than the host monitor's existing TClientBarControl exclusion: never ignore
    // a denied title, an unowned frame, or a frame with a disabled native owner.
    internal static bool NonModalDockFrame(string className, string title, bool ownerSameProcess, bool ownerEnabled) =>
        !Denied(className, title) && className == "TClientBarControl" && ownerSameProcess && ownerEnabled;

    // CSTRSCH9: Altium disables a dock frame's owner for a moment while it closes a document, so a single sample can
    // see an owned frame with a disabled owner. Re-sample the owner's enabled state at most `samples` times,
    // `settleMs` apart, before failing closed. An unowned frame, a denied title or another class is never re-sampled.
    internal static bool NonModalDockFrameSettled(string className, string title, bool ownerSameProcess, Func<bool> ownerEnabled,
        Action<int> sleep, int samples = 2, int settleMs = 250)
    {
        if (!NonModalDockFrame(className, title, ownerSameProcess, true))
            return false;
        if (ownerEnabled())
            return true;
        for (var sample = 0; sample < samples; sample++)
        {
            sleep(settleMs);
            if (ownerEnabled())
                return true;
        }
        return false;
    }

    // DevExpress draws a popup menu's drop shadow as separate layered, child-less top-level
    // windows. They are decoration, not dialogs, but only while a popup menu of this process is
    // visible; anything else with that class is still classified (and fails closed) as usual.
    internal static bool MenuShadow(string className, string title, bool layered, int childWindows, bool menuVisible) =>
        !Denied(className, title) && className == "TdxBarShadowPart" && title.Length == 0 && layered && childWindows == 0 && menuVisible;

    // Grant H88-B14C (main ruling 2026-12-09): Altium's heads-up info overlay, shown over the PCB
    // editor while a board saves, is a passive translucent window, not a modal dialog. Only the exact
    // class with zero child windows and zero UI Automation elements is passive (no click, no close);
    // any other variant is still classified and fails closed as ACTION_DIALOG_UNKNOWN.
    internal static bool HeadsUpInfoOverlay(string className, string title, int childWindows, int automationElements) =>
        !Denied(className, title) && className == "TForm_HeadsUpInfoTranslucent" && childWindows == 0 && automationElements == 0;

    private static readonly Regex WpfHostClass = new(@"^HwndWrapper\[(?<domain>[^;\]]*);;[0-9A-Fa-f-]{36}\]$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>Window class with per-process parts removed: a WPF host window is
    /// <c>HwndWrapper[&lt;domain&gt;;;&lt;guid&gt;]</c> with a new GUID in every Altium process.</summary>
    internal static string CanonicalClass(string className)
    {
        var winForms = WinFormsSuffixClass.Match(className);
        if (winForms.Success) return $"WindowsForms10.{winForms.Groups["kind"].Value}.app";
        var match = WpfHostClass.Match(className);
        return match.Success ? $"HwndWrapper[{match.Groups["domain"].Value};;*]" : className;
    }

    // A WinForms class carries the app-domain suffix of the process that registered it
    // (WindowsForms10.Window.8.app.0.1320344_r3_ad1). Identity uses the class without it
    // (WindowsForms10.Window.8.app); no other class is rewritten.
    private static readonly Regex WinFormsSuffixClass = new(@"^WindowsForms10\.(?<kind>[A-Za-z]+(?:\.[0-9a-f]+)?)\.app\.0\.[0-9a-f]+_r[0-9]+_ad[0-9]+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>A window whose class is a WinForms class with its app-domain suffix (the KiCad Import Wizard form).</summary>
    internal static bool IsWinFormsForm(string className) => WinFormsSuffixClass.IsMatch(className);

    /// <summary>The raw class of a captured control is the declared control class: equal, or for a WinForms
    /// control the same class without its app-domain suffix. Every other class compares exactly as before.</summary>
    internal static bool SameControlClass(string raw, string declared) =>
        raw == declared || (IsWinFormsForm(raw) && CanonicalClass(raw) == declared);

    // system.dialog.dismiss target class (DISMISS-WPF-CLASS): a plain Win32 class name, or the raw WPF host class exactly as
    // GetClassName reports it, HwndWrapper[<app-domain>;;<guid>] (an 8-4-4-4-12 GUID; no canonical '*', no other bracket or
    // semicolon form). \z, not $: .NET $ also matches before a trailing newline.
    private static readonly Regex RecoveryWin32Class = new(@"^[A-Za-z0-9_.:#$@-]{1,128}\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex RecoveryWpfHostClass = new(@"^HwndWrapper\[[A-Za-z0-9_.-]{1,64};;[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\]\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>True when <paramref name="className"/> has the shape of a window class recovery may target.</summary>
    internal static bool IsRecoveryWindowClass(string className) =>
        RecoveryWin32Class.IsMatch(className) || RecoveryWpfHostClass.IsMatch(className);

    internal static bool IsWpfWindow(string className) => CanonicalClass(className).StartsWith("HwndWrapper[", StringComparison.Ordinal);

    /// <summary>Altium's popup menus (DevExpress bars: for example the Rules Editor tree's context menu,
    /// and the multi-board assembly editor's menus). Their entries are UI Automation menu items without
    /// child windows.</summary>
    internal static bool IsMenuWindow(string className) => className is "TdxBarSubMenuControl" or "TxpBarSubMenuControl";

    /// <summary>Element types a declared <c>MenuItemMouse</c> control may be: a menu item in a popup menu window.</summary>
    internal static bool IsMenuItemTarget(string windowClass, string controlType) =>
        controlType == "ControlType.MenuItem" && IsMenuWindow(windowClass);

    /// <summary>Element types a declared <c>UiaInvoke</c> control may be: a button, or a menu item
    /// in a popup menu window.</summary>
    internal static bool IsUiaInvokeTarget(string windowClass, string controlType) =>
        controlType == "ControlType.Button" || (controlType == "ControlType.MenuItem" && IsMenuWindow(windowClass));

    internal static Profile Require(string alias)
    {
        if (!Profiles.Value.TryGetValue(alias, out var profile)) throw new InvalidDataException("DIALOG_STRUCTURE_PROFILE_MISSING: " + alias);
        return profile;
    }

    internal static bool Matches(Profile expected, JsonElement content)
    {
        var className = Text(content, "className");
        var title = Text(content, "title");
        if (Denied(className, title) || CanonicalClass(className) != expected.ClassName) return false;
        var normalized = NormalizeTitle(title, expected);
        return normalized == expected.NormalizedTitle &&
            Comparable(expected.ClassName, Skeleton(content)).SequenceEqual(Comparable(expected.ClassName, expected.Skeleton.Order(StringComparer.Ordinal).Distinct()));
    }

    /// <summary>A Windows file dialog shows its address bar either as a breadcrumb or, in edit mode, with an extra
    /// ComboBoxEx32/ComboBox/Edit under the address band; Windows keeps that mode per user and folder history. Those
    /// three rows are view state, not structure, so they are left out of the comparison (the declared control and
    /// every other row still have to match exactly). Profile hashes are unchanged.</summary>
    internal static IEnumerable<string> Comparable(string className, IEnumerable<string> rows) =>
        className == "#32770" ? rows.Where(row => !AddressBarEditRow(row)) : rows;

    internal static bool AddressBarEditRow(string row) =>
        (row.StartsWith("[\"ComboBoxEx32\",", StringComparison.Ordinal) || row.StartsWith("[\"ComboBox\",", StringComparison.Ordinal) || row.StartsWith("[\"Edit\",", StringComparison.Ordinal)) &&
        row.Contains("/Address Band Root/msctls_progress32", StringComparison.Ordinal);

    internal static string? NormalizeTitle(string title, Profile profile)
    {
        if (profile.TitlePattern is null) return title;
        // A per-dialog, fully anchored pattern is mandatory; no generic digit/file stripping.
        if (!profile.TitlePattern.StartsWith('^') || !profile.TitlePattern.EndsWith('$')) throw new InvalidDataException("DIALOG_STRUCTURE_TITLE_PATTERN_UNBOUNDED");
        return DialogTextMatch.Allow(title, profile.TitlePattern, ignoreCase: false) ? profile.NormalizedTitle : null;
    }

    internal static Profile FromContent(JsonElement content, string? normalizedTitle = null, string? titlePattern = null) =>
        new(CanonicalClass(Text(content, "className")), normalizedTitle ?? Text(content, "title"), titlePattern, Skeleton(content));

    internal static string[] Skeleton(JsonElement content)
    {
        // HWND controls, not virtual UIA rows: no tree/list contents, edit values,
        // selection/focus, styles/enabled state, geometry or painted label text.
        // Paths are class ancestry, not sibling enumeration indices. Duplicate
        // identical entries and scrollbar adornments are order/state irrelevant.
        var controls = content.GetProperty("controls").EnumerateArray().ToArray();
        // WinForms: classes without their app-domain suffix, and no control id (WinForms ids are window handles).
        var winForms = IsWinFormsForm(Text(content, "className"));
        string Kind(string value) => winForms ? CanonicalClass(value) : value;
        var byPath = controls.ToDictionary(value => Text(value, "path"));
        var rows = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var control in controls)
        {
            var kind = Text(control, "className");
            if (Adornments.Contains(kind)) continue;
            // Rules Editor creates/removes this category-specific helper when
            // tree selection changes. It is not part of the persistent skeleton,
            // and is never the declared control in our Rules Editor actions.
            if (Text(content, "className") == "TForm_DesignRules" && kind == "TXPBitBtn" && Text(control, "text") == "Add Rule") continue;
            var path = Text(control, "path");
            var ancestors = new List<string>();
            while (path.Contains('/'))
            {
                path = path[..path.LastIndexOf('/')];
                if (!byPath.TryGetValue(path, out var ancestor)) throw new InvalidDataException("DIALOG_STRUCTURE_PARENT_PATH_MISSING");
                var ancestorClass = Text(ancestor, "className");
                if (!Adornments.Contains(ancestorClass)) ancestors.Insert(0, Kind(ancestorClass));
            }
            var id = winForms ? "" : control.TryGetProperty("controlId", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is > 0 and <= ushort.MaxValue ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
            // Button captions are stable names, not their enabled/checked state.
            // All other displayed text is excluded. Declared control is checked
            // independently for exact class/caption immediately before activation.
            var name = kind.Contains("Btn", StringComparison.Ordinal) || kind is "Button" or "TVistaSpeedButton" ? Text(control, "text") : "";
            rows.Add(JsonSerializer.Serialize(new[] { Kind(kind), id, string.Join("/", ancestors), name }));
        }
        // A WinForms form's stable names are its designer control names (UI Automation ids such as
        // ImporterWizardForm_KiCad, button_Next, treeList_DesignFiles); list/tree rows stay content.
        // Only WinForms forms get these rows, so every other profile is unchanged.
        if (winForms && content.TryGetProperty("automationElements", out var forms))
            foreach (var element in forms.EnumerateArray())
            {
                var id = Text(element, "automationId");
                if (Text(element, "frameworkId") != "WinForm" || id.Length == 0 ||
                    Text(element, "controlType") is "ControlType.TreeItem" or "ControlType.ListItem" or "ControlType.DataItem") continue;
                rows.Add(JsonSerializer.Serialize(new[] { "winforms-name", Text(element, "controlType"), CanonicalClass(Text(element, "className")), id }));
            }
        // Include available stable Delphi/Win32 component names. Virtual tree,
        // list and grid rows are not controls and cannot supply identity. UIA
        // ordering/paths and displayed names remain audit-only.
        // A WPF host window has no child HWNDs: its stable structure is the WPF element tree's
        // automation ids and button captions. Text, list/grid rows and edit values stay content.
        // Only WPF windows get these rows, so Win32 dialog profiles are unchanged.
        if (IsWpfWindow(Text(content, "className")) && content.TryGetProperty("automationElements", out var wpf))
            foreach (var element in wpf.EnumerateArray())
            {
                if (Text(element, "frameworkId") != "WPF") continue;
                var controlType = Text(element, "controlType");
                if (controlType is "ControlType.Text" or "ControlType.ListItem" or "ControlType.DataItem" or "ControlType.TreeItem" or "ControlType.Document") continue;
                var id = Text(element, "automationId");
                if (id.Length != 0)
                    rows.Add(JsonSerializer.Serialize(new[] { "wpf-name", controlType, Text(element, "className"), id }));
                if (controlType == "ControlType.Button" && Text(element, "name").Length != 0)
                    rows.Add(JsonSerializer.Serialize(new[] { "wpf-button", Text(element, "className"), Text(element, "name") }));
            }
        // A popup menu has no child windows: its structure is the complete set of its entries
        // (class and caption), so a menu with any entry added, removed or renamed is a different
        // menu. Only menu windows get these rows, so dialog profiles are unchanged.
        if (IsMenuWindow(Text(content, "className")) && content.TryGetProperty("automationElements", out var menu))
            foreach (var element in menu.EnumerateArray())
                if (Text(element, "controlType") == "ControlType.MenuItem")
                    rows.Add(JsonSerializer.Serialize(new[] { "menu-item", Text(element, "className"), Text(element, "name") }));
        if (content.TryGetProperty("automationElements", out var automation))
            foreach (var element in automation.EnumerateArray())
            {
                var kind = Text(element, "className");
                var id = Text(element, "automationId");
                if (Text(element, "frameworkId") != "Win32" || kind.Length == 0 || id.Length == 0 ||
                    Adornments.Contains(kind) || Text(element, "controlType") is "ControlType.TreeItem" or "ControlType.ListItem" or "ControlType.DataItem") continue;
                if (Text(content, "className") == "TForm_DesignRules" && kind == "TXPBitBtn" && id == "Button_AddRule") continue;
                rows.Add(JsonSerializer.Serialize(new[] { "stable-name", Kind(kind), id }));
            }
        return rows.ToArray();
    }

    internal static JsonElement Encode(Profile profile) => JsonSerializer.SerializeToElement(new {
        class_name = profile.ClassName, normalized_title = profile.NormalizedTitle, title_pattern = profile.TitlePattern,
        skeleton = profile.Skeleton, sha256 = profile.Sha256
    });

    internal static Profile Decode(JsonElement value)
    {
        var profile = new Profile(Text(value, "class_name"), Text(value, "normalized_title"),
            value.TryGetProperty("title_pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String ? pattern.GetString() : null,
            value.GetProperty("skeleton").EnumerateArray().Select(item => item.GetString() ?? throw new InvalidDataException("DIALOG_STRUCTURE_SKELETON_INVALID")).ToArray());
        if (Denied(profile.ClassName, profile.NormalizedTitle) || profile.Skeleton.Length == 0 || profile.Skeleton.Distinct().Count() != profile.Skeleton.Length)
            throw new InvalidDataException("DIALOG_STRUCTURE_PROFILE_INVALID");
        if (value.TryGetProperty("sha256", out var hash) && hash.GetString() != profile.Sha256) throw new InvalidDataException("DIALOG_STRUCTURE_HASH_MISMATCH");
        _ = NormalizeTitle(profile.NormalizedTitle, profile);
        return profile;
    }

    private static Dictionary<string, Profile> LoadProfiles()
    {
        using var stream = typeof(DialogStructuralIdentity).Assembly.GetManifestResourceStream("Etch.DialogStructures.json")
            ?? throw new InvalidDataException("DIALOG_STRUCTURE_MANIFEST_MISSING");
        using var document = JsonDocument.Parse(stream);
        if (Text(document.RootElement, "schema") != "org.etch.dialog-structural-identities" || Text(document.RootElement, "version") != "1.0.0") throw new InvalidDataException("DIALOG_STRUCTURE_MANIFEST_INVALID");
        var profiles = new Dictionary<string, Profile>(StringComparer.Ordinal);
        foreach (var entry in document.RootElement.GetProperty("profiles").EnumerateArray())
        {
            var profile = Decode(entry);
            foreach (var alias in entry.GetProperty("aliases").EnumerateArray())
                if (!profiles.TryAdd(alias.GetString()!, profile)) throw new InvalidDataException("DIALOG_STRUCTURE_ALIAS_DUPLICATE");
        }
        return profiles;
    }

    internal static string Text(JsonElement value, string key) => value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() ?? "" : "";
}

/// <summary>A WinForms form creates its child windows after it is shown, so its first captures differ
/// (6 rows in one capture, 10 in the next). Its structure is used only when two captures at least
/// <see cref="Gap"/> apart have the same class, title and skeleton, within <see cref="Timeout"/>.
/// Pure: it only re-captures; it never presses, closes or types. Any other window is returned
/// unchanged on the first capture, without a re-capture.</summary>
internal static class WinFormsSettle
{
    internal static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    internal static bool Run<T>(T first, Func<T?> capture, Func<T, JsonElement> content, Func<DateTimeOffset> clock, Action<TimeSpan> sleep, out T last) where T : class
    {
        last = first;
        var element = content(first);
        if (!DialogStructuralIdentity.IsWinFormsForm(DialogStructuralIdentity.Text(element, "className"))) return true;
        var start = clock();
        var previous = Shape(element);
        var previousUtc = start;
        while (clock() - start < Timeout)
        {
            sleep(Gap);
            if (capture() is not { } next) return false;
            last = next;
            var now = clock();
            var shape = Shape(content(next));
            if (shape is not null && previous is not null && now - previousUtc >= Gap && shape.SequenceEqual(previous, StringComparer.Ordinal)) return true;
            previous = shape;
            previousUtc = now;
        }
        return false;
    }

    /// <summary>True only for a settled WinForms capture (or any other window) that matches <paramref name="profile"/>.</summary>
    internal static bool Matches<T>(DialogStructuralIdentity.Profile profile, T first, Func<T?> capture, Func<T, JsonElement> content, Func<DateTimeOffset> clock, Action<TimeSpan> sleep, out T last) where T : class =>
        Run(first, capture, content, clock, sleep, out last) && DialogStructuralIdentity.Matches(profile, content(last));

    private static string[]? Shape(JsonElement content)
    {
        try { return [DialogStructuralIdentity.Text(content, "className"), DialogStructuralIdentity.Text(content, "title"), .. DialogStructuralIdentity.Skeleton(content)]; }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or InvalidOperationException) { return null; }
    }
}

/// <summary>Bounded drawing-race settle for a dialog whose class and normalized title are EXACTLY
/// those of a profile declared by the running action, but whose structure has not finished drawing
/// (for example a file dialog captured before Windows adds its address band). Pure: it only
/// re-captures and re-classifies; it has no way to press, close or send input. A form that is not
/// declared, or is denied, never settles; a structure that does not become a declared one within
/// <see cref="Window"/> is left to the caller's unchanged fail-closed path.</summary>
internal sealed class DialogDeclaredSettle
{
    internal static readonly TimeSpan Window = TimeSpan.FromMilliseconds(1500);
    internal static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    internal enum Outcome { Matched, NotDeclared, TimedOut, Denied, Gone }

    private readonly DialogStructuralIdentity.Profile[] declared;
    private readonly List<string> transient = new();
    internal DialogDeclaredSettle(IEnumerable<DialogStructuralIdentity.Profile> declaredProfiles) => declared = declaredProfiles.ToArray();

    /// <summary>When the first capture of a declared form that did not match was recorded.</summary>
    internal DateTimeOffset? FirstUnmatchedUtc { get; private set; }
    /// <summary>Structural sha256 of each distinct unmatched capture of a declared form (audit only).</summary>
    internal string[] TransientStructureSha256 => transient.ToArray();

    /// <summary>Exact class and normalized title of a declared profile; never a denied raw class/title.</summary>
    internal bool DeclaredForm(JsonElement content)
    {
        var className = DialogStructuralIdentity.Text(content, "className");
        var title = DialogStructuralIdentity.Text(content, "title");
        if (DialogStructuralIdentity.Denied(className, title)) return false;
        var canonical = DialogStructuralIdentity.CanonicalClass(className);
        return declared.Any(profile => canonical == profile.ClassName && DialogStructuralIdentity.NormalizeTitle(title, profile) == profile.NormalizedTitle);
    }

    /// <summary>Record one capture that matched no declared structure. True while the bounded settle
    /// may continue: the capture has a declared form and <paramref name="nowUtc"/> is still inside the
    /// window that started at <paramref name="windowStartUtc"/>.</summary>
    internal bool Unmatched(JsonElement content, DateTimeOffset nowUtc, DateTimeOffset windowStartUtc)
    {
        if (!DeclaredForm(content)) return false;
        FirstUnmatchedUtc ??= nowUtc;
        var structure = DialogStructuralIdentity.FromContent(content).Sha256;
        if (!transient.Contains(structure)) transient.Add(structure);
        return nowUtc < windowStartUtc + Window;
    }

    /// <summary>Milliseconds from the first unmatched declared-form capture to the match; null when the first capture matched.</summary>
    internal int? SettleMs(DateTimeOffset matchedUtc) => FirstUnmatchedUtc is { } first ? (int)Math.Max(0, (matchedUtc - first).TotalMilliseconds) : null;

    /// <summary>Settle a window whose <paramref name="initial"/> capture matched nothing: re-capture every
    /// <see cref="Interval"/> for at most <see cref="Window"/> and stop at the first capture
    /// <paramref name="matched"/> accepts. <paramref name="capture"/> returns null when the window is gone.
    /// Nothing is pressed here; the caller handles a match normally or fails closed exactly as before.</summary>
    internal static Outcome Run<T>(DialogDeclaredSettle state, T initial, Func<T?> capture, Func<T, JsonElement> content, Func<T, bool> matched,
        Func<DateTimeOffset> clock, Action<TimeSpan> sleep, out T last) where T : class
    {
        last = initial;
        var start = clock();
        var element = content(initial);
        if (DialogStructuralIdentity.Denied(DialogStructuralIdentity.Text(element, "className"), DialogStructuralIdentity.Text(element, "title"))) return Outcome.Denied;
        if (!state.Unmatched(element, start, start)) return Outcome.NotDeclared;
        while (true)
        {
            sleep(Interval);
            if (capture() is not { } next) return Outcome.Gone;
            last = next;
            element = content(next);
            if (DialogStructuralIdentity.Denied(DialogStructuralIdentity.Text(element, "className"), DialogStructuralIdentity.Text(element, "title"))) return Outcome.Denied;
            if (matched(next)) return Outcome.Matched;
            if (!state.Unmatched(element, clock(), start)) return state.DeclaredForm(element) ? Outcome.TimedOut : Outcome.NotDeclared;
        }
    }
}

/// <summary>What of a captured window may leave the process: structure, never free text. Errors, receipts,
/// health events and evidence carry the form class, a redacted title, the structural identity (its button
/// captions and stable names) and counts; displayed text, edit values, tree/list rows (for example a file
/// dialog's folder list) and paths stay inside the process.</summary>
internal static class DialogPrivacy
{
    internal const string Redacted = "<redacted>";
    private const int MaxText = 120;
    // A path: drive or UNC prefix (to the end of the line), any token with a backslash, or a token that
    // starts with a slash. "Import/Export" style labels stay. A file name is a token with an extension.
    private static readonly Regex PathToken = new(@"(?:[A-Za-z]:[\\/]|\\\\)[^""<>|\r\n]*|[^\s""<>|]*\\[^\s""<>|]*|(?<!\S)/[^\s""<>|]+", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex FileToken = new(@"[^\s\\/:*?""<>|()\[\]]+\.[A-Za-z][A-Za-z0-9]{1,7}\b", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>A caption or title with paths and file names replaced, control characters folded and the
    /// length capped. Plain UI labels ("Export", "Select Design Rules") pass unchanged.</summary>
    internal static string PublicText(string? value) => PublicText(value, MaxText);

    /// <summary><see cref="PublicText(string?)"/> with a caller bound (a message box text: <see cref="MaxMessageText"/>).</summary>
    internal static string PublicText(string? value, int maxText)
    {
        if (string.IsNullOrEmpty(value)) return "";
        string text;
        try { text = FileToken.Replace(PathToken.Replace(value, Redacted), Redacted); }
        catch (RegexMatchTimeoutException) { return Redacted; }
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= maxText ? text : text[..maxText] + "…";
    }

    internal const int MaxMessageText = 512;

    /// <summary>The message text of a VCL message box (TMessageForm) for its incident record: the texts of the form's
    /// own non-button elements read in process (UIA/MSAA), without the title and the button captions, redacted like the
    /// title (paths and file names replaced, whitespace folded) and bounded to <see cref="MaxMessageText"/> chars.
    /// Texts that are VCL class names (<see cref="IsVclClassName"/>, UIA's name for an unnamed VCL control) are skipped;
    /// a non-windowed VCL label is not visible to UIA or WM_GETTEXT, so such a form yields null, never a class name.
    /// Null for any other dialog class or when no label text was read.</summary>
    /// <summary>A Delphi/VCL class name as UIA reports it for an unnamed control: <c>TXPExtPanel</c> or the unit-qualified
    /// <c>XPPanels.TXPExtPanel</c> (identifier segments, the last one a <c>T</c>-prefixed class name, no spaces).</summary>
    internal static bool IsVclClassName(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, @"^(?:[A-Za-z_][A-Za-z0-9_]*\.)*T[A-Z][A-Za-z0-9_]*$");

    internal static string? MessageText(string className, string title, IEnumerable<(string Path, string ControlType, string ClassName, string[] Texts)> elements)
    {
        if (!string.Equals(className, "TMessageForm", StringComparison.Ordinal))
            return null;
        var rows = elements.ToArray();
        static bool Button((string Path, string ControlType, string ClassName, string[] Texts) row) =>
            row.ControlType == "ControlType.Button" || row.ClassName.Contains("Btn", StringComparison.Ordinal) || row.ClassName.Contains("Button", StringComparison.Ordinal);
        var excluded = new HashSet<string>(StringComparer.Ordinal) { title.Trim() };
        foreach (var row in rows.Where(Button))
            foreach (var caption in row.Texts.Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                excluded.Add(caption.Trim());
                excluded.Add(caption.Replace("&", "", StringComparison.Ordinal).Trim());
            }
        var parts = new List<string>();
        foreach (var row in rows.Where(row => !Button(row)))
            foreach (var value in row.Texts)
            {
                var text = value?.Trim() ?? "";
                // UIA names VCL controls by their (qualified) class name ("XPPanels.TXPExtPanel", F25A-LIVE3): never message text.
                if (text.Length != 0 && !excluded.Contains(text) && !parts.Contains(text) && !IsVclClassName(text) &&
                    !string.Equals(text, row.ClassName, StringComparison.Ordinal))
                    parts.Add(text);
            }
        if (parts.Count == 0)
            return null;
        var joined = string.Join(" | ", parts);
        return PublicText(joined, MaxMessageText);
    }

    /// <summary>The structural identity of <paramref name="content"/> (a captured window fingerprint) without
    /// its free text. <c>structural_identity</c> is the profile a dialog manifest entry needs; when a title or a
    /// caption had to be redacted it is marked <c>redacted</c> (capture that dialog on the host instead).</summary>
    internal static Dictionary<string, object?> PublicIdentity(JsonElement content, string? contentSha256 = null)
    {
        var className = DialogStructuralIdentity.Text(content, "className");
        var title = DialogStructuralIdentity.Text(content, "title");
        var publicTitle = PublicText(title);
        string[] skeleton;
        string? structure = null;
        try
        {
            var profile = DialogStructuralIdentity.FromContent(content);
            structure = profile.Sha256;
            skeleton = profile.Skeleton;
        }
        catch (Exception error) when (error is InvalidDataException or KeyNotFoundException or InvalidOperationException) { skeleton = []; }
        var redacted = publicTitle != title;
        var rows = skeleton.Select(row =>
        {
            var cells = JsonSerializer.Deserialize<string[]>(row) ?? [];
            // The caption/name cell of a row: buttons [kind,id,ancestors,caption], wpf-button/menu-item [tag,class,name].
            var index = cells.Length == 4 && cells[0] is not ("wpf-name" or "winforms-name") ? 3 : cells.Length == 3 && cells[0] is "wpf-button" or "menu-item" ? 2 : -1;
            if (index >= 0)
            {
                var clean = PublicText(cells[index]);
                if (clean != cells[index]) { redacted = true; cells[index] = clean; }
            }
            return JsonSerializer.Serialize(cells);
        }).ToArray();
        var buttons = rows.Select(row => JsonSerializer.Deserialize<string[]>(row) ?? [])
            .Select(cells => cells.Length == 4 && cells[0] is not ("wpf-name" or "winforms-name") ? cells[3] : cells.Length == 3 && cells[0] is "wpf-button" or "menu-item" ? cells[2] : "")
            .Where(value => value.Length != 0).Distinct().Order(StringComparer.Ordinal).ToArray();
        int Count(string key) => content.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
        return new Dictionary<string, object?>
        {
            ["dialog_class"] = className,
            ["dialog_title"] = publicTitle,
            ["content_sha256"] = contentSha256,
            ["structural_identity_sha256"] = structure,
            ["structural_identity"] = new Dictionary<string, object?>
            {
                ["class_name"] = DialogStructuralIdentity.CanonicalClass(className), ["normalized_title"] = publicTitle,
                ["skeleton"] = rows, ["sha256"] = structure, ["redacted"] = redacted
            },
            ["buttons"] = buttons,
            ["control_count"] = Count("controls"),
            ["automation_element_count"] = Count("automationElements"),
            ["text_withheld"] = "displayed text, edit values, list/tree rows and paths are not reported"
        };
    }
}
