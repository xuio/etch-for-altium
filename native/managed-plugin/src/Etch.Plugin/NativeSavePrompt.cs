using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// Close modified native documents through Altium's own save prompt and answer it with one
/// declared control (verified against live captures). One modified document: the WPF "Unsaved Changes"
/// prompt after Document close, answered Save or Don’t Save after an exact-path check. N modified
/// documents: the per-count "Confirm Save Locally for (N) Modified Documents" prompt after Project
/// close, answered Save All or Save None, then OK only after every row is verified to list exactly
/// the expected documents with the expected choice (ThenControl + Verify). Counts without an
/// audited capture fail closed before any close command (recapture per count). Unknown dialogs
/// fail closed; Confirm Save As is never answered here.
/// </summary>
internal static class NativeSavePrompt
{
    internal const string WpfDialogClass = "HwndWrapper[DefaultDomain;;*]";
    internal const string SingleTitle = "Unsaved Changes";
    internal const string SingleAlias = "sha256:16cf7a2931fd12d56d2527d654161b81f853f6a85ff3108753bdfdf4b853df5f";
    internal const string DontSave = "Don’t Save";
    private static readonly IReadOnlyDictionary<int, string> MultiAliases = new Dictionary<int, string>
    {
        [2] = "sha256:1578148bf2ea730f02d926b0e8f4ee12fc5ac173ccd4a60bf4e4d8cc8a946e42",
        [4] = "sha256:00cbe5b2af8c3d6d3237a9dc5c3ff5dc4bac920ff9b7ef2dbbf63ff60ce2b532"
    };
    internal static IReadOnlyCollection<int> SupportedCounts => [1, .. MultiAliases.Keys];

    internal static string MultiTitle(int count) => $"Confirm Save Locally for ({count}) Modified Documents";
    internal static string DiscardTitle(int count) => $"Confirm Not Saving ({count}) Modified Documents";

    /// <summary>Close the exact modified roster of <paramref name="project"/> through the native prompt.
    /// <paramref name="save"/> false discards; true saves (design rule: Save All → OK).</summary>
    internal static JsonObject Close(IClient client, string action, IProject project, string[] expectedModified, bool save)
    {
        var projectPath = project.DM_ProjectFullPath();
        var expected = expectedModified.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (expected.Length == 0 || expected.Length != expectedModified.Length)
            throw new ApiException(409, "SAVE_PROMPT_ROSTER_INVALID", string.Join(";", expectedModified));
        if (!SupportedCounts.Contains(expected.Length))
            throw new ApiException(409, "SAVE_PROMPT_COUNT_UNSUPPORTED", $"No audited save prompt capture for {expected.Length} modified documents.", new { supported = SupportedCounts });
        foreach (var path in expected)
            if (!(path.Equals(projectPath, StringComparison.OrdinalIgnoreCase) ? IProjectHelper.DM_ServerDocument(project)?.GetModified() == true : IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true))
                throw new ApiException(409, "SAVE_PROMPT_DOCUMENT_NOT_MODIFIED", path);
        return expected.Length == 1 ? CloseOne(client, action, project, expected[0], save) : CloseMany(client, action, project, expected, save);
    }

    private static JsonObject CloseOne(IClient client, string action, IProject project, string path, bool save)
    {
        if (path.Equals(project.DM_ProjectFullPath(), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "SAVE_PROMPT_COUNT_UNSUPPORTED", "A lone modified project file has no audited single-document capture.");
        var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "SAVE_PROMPT_DOCUMENT_UNAVAILABLE", path);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        if (!string.Equals(WorkspaceActions.CurrentViewDocumentPath(client), path, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "SAVE_PROMPT_CLOSE_CONTEXT_MISMATCH", path);
        var button = save ? "Save" : DontSave;
        var allow = new ActionDialogPolicy.Allow(SingleAlias, WpfDialogClass, SingleTitle, "Button", button, ActionDialogPolicy.ControlActivation.UiaInvoke,
            Prepare: new("save-prompt-exact-document", window => { RequireSingle(window, path); return "EXACT_DOCUMENT"; }), Deferred: true);
        var events = Drive(client, action, [allow], allow, SingleTitle, "ObjectKind=Document", IClientHelper.GetCurrentView(client));
        if (events.Count(value => value.Status == "handled" && value.ControlText == button) != 1)
            throw new ApiException(422, "SAVE_PROMPT_EVENTS_INCOMPLETE", button);
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "SAVE_PROMPT_DOCUMENT_STILL_OPEN", path);
        return Receipt(events, [path], save, "document");
    }

    private static JsonObject CloseMany(IClient client, string action, IProject project, string[] expected, bool save)
    {
        var projectPath = project.DM_ProjectFullPath();
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        ((RT_Workspace.IProject)(object)project).DM_SetAsCurrentProject();
        if (!string.Equals(IWorkspaceHelper.DM_FocusedProject(workspace)?.DM_ProjectFullPath(), projectPath, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "SAVE_PROMPT_CLOSE_CONTEXT_MISMATCH", projectPath);
        var count = expected.Length;
        var alias = MultiAliases[count];
        var title = MultiTitle(count);
        var button = save ? "Save All" : "Save None";
        var choice = save ? "sddSaveLocally" : "sddDiscardChanges";
        var allow = new ActionDialogPolicy.Allow(alias, WpfDialogClass, title, "Button", button, ActionDialogPolicy.ControlActivation.UiaInvoke,
            Prepare: new("save-prompt-exact-documents", window => { _ = Rows(window, expected); return "EXACT_DOCUMENT_SET"; }),
            Deferred: true,
            Then: new("Button", "OK", ActionDialogPolicy.ControlActivation.UiaInvoke, new("save-prompt-documents-and-choices", window =>
            {
                var rows = Rows(window, expected);
                if (rows.Any(row => row.Choice != choice))
                    throw new ApiException(422, "SAVE_PROMPT_CHOICE_MISMATCH", string.Join(";", rows.Select(row => row.Path + "=" + row.Choice)));
                var nativeTitle = AutomationElement.FromHandle(window).Current.Name;
                if (nativeTitle != (save ? title : DiscardTitle(count)))
                    throw new ApiException(422, "SAVE_PROMPT_TITLE_MISMATCH", nativeTitle);
                return "EXACT_DOCUMENTS_AND_CHOICES";
            })));
        // Independently declared Cancel: the only control the driver may use after a failed check.
        var cancel = new ActionDialogPolicy.Allow(alias, WpfDialogClass, title, "Button", "Cancel", ActionDialogPolicy.ControlActivation.UiaInvoke, Deferred: true);
        var events = Drive(client, action, [allow, cancel], allow, title, "ObjectKind=Project", null);
        if (events.Count(value => value.Status == "handled" && value.ControlText == button) != 1 || events.Count(value => value.Status == "handled" && value.ControlText == "OK") != 1)
            throw new ApiException(422, "SAVE_PROMPT_EVENTS_INCOMPLETE", button);
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
            if (IWorkspaceHelper.DM_Projects(workspace, index) is { } open && string.Equals(open.DM_ProjectFullPath(), projectPath, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "SAVE_PROMPT_PROJECT_STILL_OPEN", projectPath);
        return Receipt(events, expected, save, "project");
    }

    private static ActionDialogPolicy.Event[] Drive(IClient client, string action, ActionDialogPolicy.Allow[] allowList, ActionDialogPolicy.Allow primary, string title, string arguments, IServerDocumentView? view)
    {
        using var policy = ActionDialogPolicy.Start(action, allowList, TimeSpan.FromSeconds(180));
        var dispatched = 0;
        var handler = Task.Run(() =>
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
            nint window;
            while ((window = ActionDialogPolicy.OwnVisibleWindow(WpfDialogClass, title)) == 0 && DateTimeOffset.UtcNow < deadline && policy.Failure is null && Volatile.Read(ref dispatched) == 0)
                Thread.Sleep(25);
            if (window == 0)
                throw new ApiException(422, "SAVE_PROMPT_NOT_SHOWN", title);
            policy.HandleDeclared(window, primary).GetAwaiter().GetResult();
        });
        Exception? handlerFailure = null;
        try
        {
            var args = arguments;
            using (EtchSelfWriteGuard.BeginSelfSave())
                NativeProcessPolicy.Dispatch(client, "WorkspaceManager:CloseObject", ref args, view);
        }
        finally
        {
            Interlocked.Exchange(ref dispatched, 1);
            try { handler.Wait(TimeSpan.FromSeconds(60)); }
            catch (AggregateException error) { handlerFailure = error.InnerException ?? error; }
        }
        var events = policy.Complete(TimeSpan.FromMilliseconds(500));
        if (handlerFailure is not null) throw handlerFailure;
        return events;
    }

    private static JsonObject Receipt(ActionDialogPolicy.Event[] events, string[] documents, bool save, string route) => new()
    {
        { "route", route },
        { "answer", save ? "save" : "discard" },
        { "documents", new JsonArray(documents.Order(StringComparer.OrdinalIgnoreCase).Select(value => (JsonNode?)value).ToArray()) },
        { "events", new JsonArray(events.Select(value => (JsonNode?)new JsonObject { { "status", value.Status }, { "dialog_title", value.DialogTitle }, { "control", value.ControlText }, { "action", value.Action }, { "identity_alias", value.DeclaredIdentityAlias }, { "structural_identity_sha256", value.StructuralIdentitySha256 } }).ToArray()) }
    };

    /// <summary>The single-document prompt lists exactly this document (its full path in HelpText).</summary>
    private static void RequireSingle(nint window, string path)
    {
        var (status, nodes) = DialogAutomationCapture.Descendants(window);
        var help = nodes.Select(node => { try { return node.Native.Current.HelpText ?? ""; } catch (ElementNotAvailableException) { return ""; } })
            .Where(value => value.Length > 0 && Path.IsPathFullyQualified(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (status != "ok" || help.Length != 1 || !help[0].Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "SAVE_PROMPT_DOCUMENT_MISMATCH", path, new { listed = help });
    }

    private sealed record Row(string Path, string Choice);

    /// <summary>Every DataGrid row names exactly one expected document (full path and file name) and
    /// shows one selected choice; together the rows are a bijection with the expected set.</summary>
    private static Row[] Rows(nint window, string[] expected)
    {
        var (status, nodes) = DialogAutomationCapture.Descendants(window);
        if (status != "ok")
            throw new ApiException(409, "SAVE_PROMPT_UIA_UNAVAILABLE", status);
        var rows = new List<Row>();
        foreach (var row in nodes.Where(node => node.ControlType == "ControlType.DataItem" && node.ClassName == "DataGridRow"))
        {
            var children = row.Native.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>().ToArray();
            var texts = children.Where(value => value.Current.ControlType == ControlType.Text).Select(value => value.Current.Name ?? "").ToArray();
            var paths = texts.Where(value => Path.IsPathFullyQualified(value)).ToArray();
            if (paths.Length != 1 || texts.Count(value => value.Equals(Path.GetFileName(paths[0]), StringComparison.OrdinalIgnoreCase)) != 1)
                throw new ApiException(409, "SAVE_PROMPT_ROW_PATH_REQUIRED", row.Path);
            var combos = children.Where(value => value.Current.ControlType == ControlType.ComboBox).ToArray();
            if (combos.Length != 1 || !combos[0].TryGetCurrentPattern(SelectionPattern.Pattern, out var pattern))
                throw new ApiException(409, "SAVE_PROMPT_ROW_CHOICE_REQUIRED", paths[0]);
            var selected = ((SelectionPattern)pattern).Current.GetSelection().Select(value => value.Current.Name).ToArray();
            if (selected.Length != 1)
                throw new ApiException(409, "SAVE_PROMPT_ROW_CHOICE_REQUIRED", paths[0]);
            rows.Add(new(paths[0], selected[0]));
        }
        if (!ExactSet(expected, rows.Select(row => row.Path)))
            throw new ApiException(409, "SAVE_PROMPT_DOCUMENT_SET_MISMATCH", "The prompt does not list exactly the expected modified documents.", new
            {
                // Only this job's own documents are named; other open documents are counted, never listed.
                expected,
                listed_expected = rows.Select(row => row.Path).Where(path => expected.Contains(path, StringComparer.OrdinalIgnoreCase)).ToArray(),
                listed_other_count = rows.Count(row => !expected.Contains(row.Path, StringComparer.OrdinalIgnoreCase))
            });
        return rows.ToArray();
    }

    internal static bool ExactSet(IEnumerable<string> expected, IEnumerable<string> listed)
    {
        var own = expected.ToArray();
        var rows = listed.ToArray();
        return own.Length > 0 && rows.Length == own.Length && own.All(value => !string.IsNullOrWhiteSpace(value)) &&
            own.Distinct(StringComparer.OrdinalIgnoreCase).Count() == own.Length && rows.Distinct(StringComparer.OrdinalIgnoreCase).Count() == rows.Length &&
            own.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(rows.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
    }
}
