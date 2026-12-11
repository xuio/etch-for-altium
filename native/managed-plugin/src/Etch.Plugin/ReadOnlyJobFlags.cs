using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Some native reads set Altium's modified flag on a document they only looked at (a connectivity refresh, DRC
/// markers), and the next close then refuses with UNSAVED_DOCUMENT_CHANGES. For the read actions in
/// ReadOnlyFlagsCore.RestoreActions only, this records before the action, for every declared .PcbDoc/.SchDoc that is
/// already open and not modified, its on-disk hash and an in-memory fingerprint; afterwards a flag that became set is
/// cleared only when both are unchanged. The fingerprint covers, per PCB object, id, kind, layer, net, bounding box, via
/// size, text strings, component designator and comment, and rule name/enabled/comment/scopes/descriptor; per SchDoc
/// object, id, UniqueId, bounding box, and every label/text-frame/parameter string at sheet level and inside components.
/// An edit those fields do not see (Altium's undo depth is not readable through the API) is not detected, which is why
/// the restore is limited to the listed actions. Otherwise the flag stays and the reason is reported. Nothing is ever
/// saved. Documents the action opened itself stay with the job lifecycle's opened-modified rule.</summary>
internal sealed class ReadOnlyJobFlags
{
    internal const string ResultKey = "read_only_modified_flags";

    /// <summary>Success-reply key: the documents whose refresh-only modified flag this action cleared (BATCH-FIX10).</summary>
    internal const string RestoredKey = "read_only_restored";

    /// <summary>Paths whose flag a ReadOnlyDocumentGuard cleared during the outermost action (nested calls included).</summary>
    [ThreadStatic] private static List<string>? guardRestoredPaths;

    internal static void ResetGuardRestored() => guardRestoredPaths = null;

    internal static void NoteGuardRestored(string path) => (guardRestoredPaths ??= []).Add(path);

    internal static IReadOnlyList<string> TakeGuardRestored()
    {
        IReadOnlyList<string> paths = guardRestoredPaths ?? [];
        guardRestoredPaths = null;
        return paths;
    }
    private sealed record Entry(string Path, string? Sha256, string? Fingerprint);
    private readonly IClient client;
    private readonly List<Entry> entries;

    private ReadOnlyJobFlags(IClient client, List<Entry> entries)
    {
        this.client = client;
        this.entries = entries;
    }

    /// <summary>The outermost catalogue action running on this thread (set by ManagedActions.Execute): the
    /// ReadOnlyDocumentGuard restore applies only while it is one of ReadOnlyFlagsCore.RestoreActions.</summary>
    [ThreadStatic] internal static string? CurrentAction;

    internal static bool Covers(string action) => ReadOnlyFlagsCore.RestoreAllowed(action);

    internal static ReadOnlyJobFlags? Begin(IClient client, string action, JsonElement parameters)
    {
        if (!Covers(action))
            return null;
        using var prof = Prof.Span("readonly_flags.begin");
        var entries = new List<Entry>();
        foreach (var path in DeclaredDocuments(parameters))
        {
            if (IClientHelper.GetDocumentByPath(client, path) is not { } document || document.GetModified())
                continue;
            entries.Add(new(path, DocumentLifecycleCore.TryFileSha256(path), Fingerprint(path)));
        }
        return entries.Count == 0 ? null : new(client, entries);
    }

    /// <summary>Restore what can be proven unchanged; returns the report (null when no flag changed).</summary>
    internal JsonObject? Finish()
    {
        using var prof = Prof.Span("readonly_flags.finish");
        var restored = new JsonArray();
        var kept = new JsonArray();
        foreach (var entry in entries)
        {
            if (IClientHelper.GetDocumentByPath(client, entry.Path) is not { } document || !document.GetModified())
                continue;
            var reason = Refusal(entry.Sha256, DocumentLifecycleCore.TryFileSha256(entry.Path), entry.Fingerprint, Fingerprint(entry.Path));
            if (reason is null)
            {
                document.SetModified(false);
                if (!document.GetModified())
                {
                    restored.Add(entry.Path);
                    continue;
                }
                reason = "flag-did-not-clear";
            }
            kept.Add(new JsonObject { ["path"] = entry.Path, ["reason"] = reason });
        }
        return restored.Count + kept.Count == 0 ? null : new JsonObject { ["restored"] = restored, ["kept_modified"] = kept };
    }

    /// <summary>The ReadOnlyDocumentGuard step: clear a flag the read set when file (sha256 hex, as the guard hashes it)
    /// and design fingerprint are unchanged. True when the flag is now clear.</summary>
    internal static bool TryRestore(IServerDocument document, string path, string hashBefore, string hashAfter, string? fingerprintBefore) =>
        TryRestore(document, path, hashBefore, hashAfter, fingerprintBefore, out _);

    /// <summary>As above; <paramref name="refusal"/> names why the flag stays set (null when it is now clear).</summary>
    internal static bool TryRestore(IServerDocument document, string path, string hashBefore, string hashAfter, string? fingerprintBefore, out string? refusal)
    {
        refusal = !ReadOnlyFlagsCore.RestoreAllowed(CurrentAction) ? "action-not-allowed" : Refusal(hashBefore, hashAfter, fingerprintBefore, Fingerprint(path));
        if (refusal is not null)
            return false;
        document.SetModified(false);
        if (!document.GetModified())
            return true;
        refusal = "flag-did-not-clear";
        return false;
    }

    internal static string? Refusal(string? hashBefore, string? hashAfter, string? fingerprintBefore, string? fingerprintAfter) =>
        ReadOnlyFlagsCore.Refusal(hashBefore, hashAfter, fingerprintBefore, fingerprintAfter);

    internal static object Attach(object result, JsonObject? report, IReadOnlyList<string> guardRestored)
    {
        var restoredPaths = ReadOnlyFlagsCore.RestoredPaths(guardRestored, report);
        if (report is null && restoredPaths.Count == 0)
            return result;
        var serialized = result as JsonNode ?? JsonSerializer.SerializeToNode(result, JsonOptions.Default);
        var node = serialized as JsonObject ?? new JsonObject { ["result"] = serialized?.DeepClone() };
        if (report is not null)
        {
            var actuals = node["resource_actuals"] as JsonObject ?? new JsonObject();
            actuals[ResultKey] = report;
            node["resource_actuals"] = actuals;
        }
        if (restoredPaths.Count > 0)
            node[RestoredKey] = new JsonArray(restoredPaths.Select(path => (JsonNode?)path).ToArray());
        return node;
    }

    private static IEnumerable<string> DeclaredDocuments(JsonElement parameters) =>
        ReadOnlyFlagsCore.DeclaredPaths(parameters, ".PcbDoc", ".SchDoc").Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Design objects of a loaded PcbDoc (violation markers and connection lines excluded: they are what a read
    /// refreshes; net and differential-pair extents blanked: ReadOnlyFlagsCore.DerivedExtentKinds) or a loaded SchDoc; null when the document cannot be read.</summary>
    internal static string? Fingerprint(string path)
    {
        if (path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            return OpenedModifiedDocuments.InMemoryFingerprint(path) is { } shape && SchContent(path) is { } content ? shape + "+" + content : null;
        return PcbFingerprintText(path, out var count) is { } text
            ? count + ":sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()
            : null;
    }

    /// <summary>The PcbDoc part of <see cref="Fingerprint"/>: one line per design object; null when it cannot be read.</summary>
    internal static string? PcbFingerprintText(string path, out int count)
    {
        count = 0;
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || PCB.GlobalVars.PCBServer is not { } server)
            return null;
        try
        {
            if (PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) is not { } board)
                return null;
            var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board);
            if (iterator is null)
                return null;
            var skip = new HashSet<int> { (int)AltiumEnum.Value<PCB.TObjectId>("eViolationObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eConnectionObject") };
            var text = new StringBuilder();
            try
            {
                iterator.SetState_FilterAll();
                for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                {
                    if (skip.Contains(value.Internal_GetState_ObjectID()))
                        continue;
                    text.Append(ReadOnlyFlagsCore.WithoutDerivedExtent(PcbBoardFinishActions.Fingerprint(board, value))).Append('|').Append(PcbContent(value)).Append('\n');
                    count++;
                }
            }
            finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
            return text.ToString();
        }
        catch (Exception error) when (error is not ApiException) { return null; }
    }
    /// <summary>What a same-size edit changes on a PCB object: text strings, component designator and comment, and rule
    /// name, enabled state, comment, scopes and descriptor (the descriptor carries the rule's values).</summary>
    private static string PcbContent(PCB.IPCB_Primitive value)
    {
        if (AltiumCast.Pcb<PCB.IPCB_Text>(value, "eTextObject") is { } text)
            return "t:" + text.GetState_Text();
        if (AltiumCast.Pcb<PCB.IPCB_Component>(value, "eComponentObject") is { } component)
            return "c:" + PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() + "\u001f" + PCB.IPCB_ComponentHelper.GetState_Comment(component)?.GetState_Text();
        if (AltiumCast.Pcb<PCB.IPCB_Rule>(value, "eRuleObject") is { } rule)
            return "r:" + rule.GetState_Name() + "\u001f" + rule.GetState_DRCEnabled() + "\u001f" + rule.GetState_Comment() + "\u001f" + rule.GetState_Scope1Expression()
                + "\u001f" + rule.GetState_Scope2Expression() + "\u001f" + rule.GetState_DescriptorString();
        return "";
    }

    /// <summary>SHA-256 over the strings of a loaded SchDoc: every label/text/parameter string at sheet level and every
    /// component's designator, comment and parameter name=value. Null when it cannot be read.</summary>
    private static string? SchContent(string path)
    {
        if (SCH.GlobalVars.SchServer is not { } server)
            return null;
        try
        {
            if (SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) is not { } schematic)
                return null;
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
            if (iterator is null)
                return null;
            var text = new StringBuilder();
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    text.Append(SchStrings(value)).Append('\n');
                    if (AltiumCast.Sch<SCH.ISch_Component>(value, "eSchComponent") is not { } component)
                        continue;
                    var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
                    if (children is null)
                        return null;
                    try
                    {
                        for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
                            text.Append(' ').Append(SchStrings(child));
                    }
                    finally { var ownedChildren = children; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref ownedChildren); }
                    text.Append('\n');
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
            return "s:sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
        }
        catch (Exception error) when (error is not ApiException) { return null; }
    }

    private static string SchStrings(SCH.ISch_BasicContainer value)
    {
        if (AltiumCast.Sch<SCH.ISch_Parameter>(value, "eParameter", "eDesignator") is { } parameter)
            return "p:" + parameter.GetState_Name() + "=" + parameter.GetState_Text();
        if (AltiumCast.Sch<SCH.ISch_Port>(value, "ePort") is { } port)
            return "o:" + port.GetState_Name();
        if (AltiumCast.Sch<SCH.ISch_TextFrame>(value, SchTextIdentity.FrameKinds) is { } frame)
            return "f:" + frame.GetState_Text();
        if (AltiumCast.Sch<SCH.ISch_Label>(value, SchTextIdentity.LabelKinds) is { } label)
            return "l:" + label.GetState_Text();
        return "";
    }
}
