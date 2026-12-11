using System.Text.Json.Nodes;
using System.Text.Json;

namespace Etch.ProviderData;

/// <summary>Pure decisions behind the read-action modified-flag restore and the read-action FILE_NOT_FOUND mapping.</summary>
public static class ReadOnlyFlagsCore
{
    /// <summary>Read actions known to set Altium's modified flag on a document they only looked at (connectivity refresh,
    /// DRC markers). Only these may have a flag cleared; every other read keeps the flag and reports it.
    /// pcb.routing.context refreshes connectivity like pcb.connectivity.inspect (BATCH-FIX9: a fresh copy failed
    /// READ_ONLY_INSPECTION_MUTATED_FILE with the disk file unchanged); pcb.routing.quality refreshes it the same way
    /// (BATCH-FIX10 read-only sweep, job 8d381c87). design.state.inspect runs that refresh in its
    /// pcb-geometry-placement scope (BATCH-FIX11 F4, job 51cbd6bc: restore refused as action-not-allowed).
    /// pcb.readouts.inspect refreshes connectivity for the board group's unrouted count (RO-BOARD4B: a board with open
    /// connections failed READ_ONLY_INSPECTION_MUTATED_FILE).</summary>
    public static readonly IReadOnlySet<string> RestoreActions = new HashSet<string>(StringComparer.Ordinal)
    {
        "pcb.connectivity.inspect",
        "pcb.drc",
        "pcb.components.validate_placement",
        "pcb.routing.context",
        "pcb.routing.quality",
        "design.state.inspect",
        "pcb.readouts.inspect"
    };

    public static bool RestoreAllowed(string? action) => action is not null && RestoreActions.Contains(action);

    /// <summary>The documents whose refresh-only modified flag this action cleared, for the success reply's
    /// read_only_restored note: the ReadOnlyDocumentGuard restores first, then the job report's "restored" paths, each
    /// path once (case-insensitive, first spelling kept). Empty when nothing was cleared.</summary>
    public static IReadOnlyList<string> RestoredPaths(IReadOnlyList<string> guardRestored, JsonObject? report)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>();
        var fromReport = (report?["restored"] as JsonArray ?? []).Select(node => node?.GetValue<string>()).OfType<string>();
        foreach (var path in guardRestored.Concat(fromReport))
            if (seen.Add(path))
                paths.Add(path);
        return paths;
    }

    /// <summary>Null when the flag may be cleared: the file on disk and the in-memory design are both unchanged.</summary>
    public static string? Refusal(string? hashBefore, string? hashAfter, string? fingerprintBefore, string? fingerprintAfter)
    {
        if (string.IsNullOrWhiteSpace(hashBefore) || string.IsNullOrWhiteSpace(hashAfter))
            return "file-unreadable";
        if (!string.Equals(hashBefore, hashAfter, StringComparison.OrdinalIgnoreCase))
            return "file-hash-changed";
        if (string.IsNullOrWhiteSpace(fingerprintBefore) || string.IsNullOrWhiteSpace(fingerprintAfter))
            return "in-memory-unverifiable";
        return string.Equals(fingerprintBefore, fingerprintAfter, StringComparison.Ordinal) ? null : "in-memory-changed";
    }

    /// <summary>PCB object kinds whose bounding box Altium derives from their members on demand: 0,0,0,0 right after the
    /// open, the members' extent once a DRC or connectivity pass has computed it. Their members are fingerprinted
    /// themselves, so the read-flag fingerprint leaves these boxes out (with them, the restore after DRC always refused).</summary>
    public static readonly IReadOnlySet<string> DerivedExtentKinds = new HashSet<string>(StringComparer.Ordinal) { "eNetObject", "eDifferentialPairObject" };

    /// <summary>A per-object fingerprint line "id|kind|union|layer|net|left,bottom,right,top[|...]" with the bounding box
    /// blanked for a <see cref="DerivedExtentKinds"/> kind; every other line unchanged.</summary>
    public static string WithoutDerivedExtent(string line)
    {
        var parts = line.Split('|');
        if (parts.Length < 6 || !DerivedExtentKinds.Contains(parts[1]))
            return line;
        parts[5] = "";
        return string.Join("|", parts);
    }

    /// <summary>What a read action that runs DRC (pcb.components.validate_placement) does with a document whose modified
    /// flag the run set. "unchanged": the flag is clear, or was already set before the action (never touched).
    /// "restored": file and design fingerprint unchanged, the flag is cleared and the job lifecycle closes or keeps the
    /// document as usual. "discard-close": the action opened the document itself and the file bytes are unchanged, so
    /// memory holds nothing but this read's own state; it is closed without saving (an in-memory difference such as a
    /// DRC side effect cannot be the user's). "kept-modified": the document was open before the action (or its file
    /// changed): the flag stays and the reason is reported. Nothing is ever saved.</summary>
    public static string DrcReadFlagOutcome(bool initiallyModified, bool modifiedNow, bool openedByAction, string? refusal)
    {
        if (initiallyModified || !modifiedNow)
            return "unchanged";
        if (refusal is null)
            return "restored";
        return openedByAction && refusal is not ("file-unreadable" or "file-hash-changed") ? "discard-close" : "kept-modified";
    }

    /// <summary>validate_placement failed after it opened the document itself (a bad parameter, a render or DRC error):
    /// "discard-close" while the file bytes are unchanged (a read never meant to edit it), "kept-file-changed" when the
    /// bytes changed or cannot be read (the job lifecycle reports it), "none" when the action did not open it or it is closed.</summary>
    public static string FailedReadOutcome(bool openedByAction, bool stillOpen, string? hashAtStart, string? hashNow)
    {
        if (!openedByAction || !stillOpen)
            return "none";
        return hashAtStart is not null && string.Equals(hashAtStart, hashNow, StringComparison.OrdinalIgnoreCase) ? "discard-close" : "kept-file-changed";
    }

    /// <summary>Absolute Windows paths (drive or UNC) in string values whose key contains "path", at any depth, in order,
    /// without duplicates (case-insensitive). With extensions, only paths ending in one of them (case-insensitive).</summary>
    public static IReadOnlyList<string> DeclaredPaths(JsonElement parameters, params string[] extensions)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        Walk(parameters, null);
        return result;
        void Walk(JsonElement node, string? key)
        {
            if (node.ValueKind == JsonValueKind.Object)
                foreach (var property in node.EnumerateObject())
                    Walk(property.Value, property.Name);
            else if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray())
                    Walk(item, key);
            else if (node.ValueKind == JsonValueKind.String && key?.Contains("path", StringComparison.OrdinalIgnoreCase) == true
                && node.GetString() is { Length: > 0 } value && IsAbsoluteWindowsPath(value)
                && (extensions.Length == 0 || extensions.Any(extension => value.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                && seen.Add(value))
                result.Add(value);
        }
    }

    public static bool IsAbsoluteWindowsPath(string value) =>
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/'
        || value.Length >= 3 && value[0] is '\\' && value[1] is '\\' && value[2] is not ('\\' or '/');

    /// <summary>.NET names the missing path in single quotes ("Could not find a part of the path 'C:\x'.").</summary>
    public static string? QuotedPath(string message)
    {
        var start = message.IndexOf('\'');
        var end = message.LastIndexOf('\'');
        return start >= 0 && end > start + 1 ? message[(start + 1)..end] : null;
    }

    /// <summary>A missing file is the caller's bad path (404) only for a read action and only when the missing path is one
    /// the caller declared (same path, or a declared file under a missing directory). Anything else (an assembly load,
    /// an internal temp or backup file) stays the action's own failure.</summary>
    public static bool MissingIsDeclared(bool readAction, string? missingPath, IEnumerable<string> declared)
    {
        if (!readAction || string.IsNullOrWhiteSpace(missingPath))
            return false;
        var missing = Normalize(missingPath);
        return declared.Select(Normalize).Any(path => path.Equals(missing, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(missing + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string path) => path.Replace('/', '\\').TrimEnd('\\');
}

/// <summary>When the library writer may switch a pad back to Simple after its per-layer stack writes.</summary>
public static class PadModeCore
{
    /// <summary>True when the plan says pad_mode 0 explicitly, or (pad_mode absent) top, mid and bottom stack entries are
    /// identical, so Simple loses nothing. A missing pad_mode with differing layers keeps the stack.</summary>
    public static bool SwitchBackToSimple(JsonElement item)
    {
        if (item.TryGetProperty("pad_mode", out var mode) && mode.ValueKind == JsonValueKind.Number)
            return mode.GetInt32() == 0;
        var x = Long(item, "x_size_internal", 0);
        var y = Long(item, "y_size_internal", 0);
        var shape = Text(item, "shape", "");
        var top = (x, y, Text(item, "top_shape", shape));
        var mid = (Long(item, "mid_x_size_internal", x), Long(item, "mid_y_size_internal", y), Text(item, "mid_shape", shape));
        var bottom = (Long(item, "bottom_x_size_internal", x), Long(item, "bottom_y_size_internal", y), Text(item, "bottom_shape", shape));
        return top == mid && top == bottom;
    }

    private static long Long(JsonElement item, string name, long fallback) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : fallback;

    private static string Text(JsonElement item, string name, string fallback) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : fallback;
}

/// <summary>How change_set.apply leaves each resource at its end (after the reopen readback, or after a rollback).</summary>
public static class ChangeSetEndCore
{
    public const string Closed = "closed";
    public const string NotOpen = "not-open";
    public const string OpenSaved = "open-saved";
    public const string OpenModified = "open-modified";
    public const string ReopenFailed = "reopen-failed";
    public const string CloseFailed = "close-failed";
    /// <summary>A step other than reopen or close failed (file hash, modified flag read or clear).</summary>
    public const string EndFailed = "end-failed";
    public const string ClosedNotReopenable = "closed-not-reopenable";

    /// <summary>reopen: open the document again (with OpenKind) when the end finds it closed; close: close it;
    /// UnavailableState: the state to report when a document the user had open cannot be reopened.</summary>
    public sealed record Decision(bool Reopen, bool Close, string? OpenKind, string? UnavailableState);

    /// <summary>The Altium document kind etch reopens a resource kind with; null when etch has no reopen route
    /// (projects, packages, integrated libraries, harness and multi-board assembly files).</summary>
    public static string? OpenKind(string kind) => kind switch
    {
        "SchDoc" or "SchLib" => "SCH",
        "PcbDoc" or "PcbLib" => "PCB",
        "OutJob" => "OUTPUTJOB",
        "MbsDoc" => "SdDoc",
        _ => null
    };

    /// <summary>Kinds whose readback reopens the saved file natively before the hash check.</summary>
    public static bool NativeReadback(string kind) => kind is "SchDoc" or "PcbDoc" or "SchLib" or "PcbLib";

    /// <summary>A user-opened document etch cannot reopen is not closed for the readback (its file hash is still checked).</summary>
    public static bool KeepOpenThroughVerify(bool openBefore, string kind) => openBefore && OpenKind(kind) is null;

    /// <summary>Same rule on success and after a rollback: what the user had open is open again, what the apply opened is
    /// closed. The difference: after a rollback a user-opened document without a reopen route was closed to restore its
    /// file, so it is reported closed-not-reopenable; on success it never left (KeepOpenThroughVerify).</summary>
    public static Decision Decide(bool openBefore, string kind, bool rolledBack)
    {
        if (!openBefore)
            return new(false, true, null, null);
        var openKind = OpenKind(kind);
        return new(openKind is not null, false, openKind, openKind is null && rolledBack ? ClosedNotReopenable : null);
    }

    /// <summary>A document the apply opened is closed; one that was open before stays open (saved, or modified when
    /// Altium would not clear the reopen flag); a resource that is not open is reported not open.</summary>
    public static string State(bool openBeforeApply, bool openNow, bool modifiedNow) =>
        !openNow ? NotOpen : !openBeforeApply ? Closed : modifiedNow ? OpenModified : OpenSaved;
}
