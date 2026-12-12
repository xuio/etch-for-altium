using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>Shared read-only guard (ReadOnlyGuardCore decides). Begin before the read, then Seal/Verify before the result
/// is returned or written as an artifact. A flag set during the call is cleared only when the file on disk and the in-memory
/// design fingerprint (ReadOnlyJobFlags) are both unchanged, so the read leaves the document as it found it; any other change
/// fails the action with the caller's *_MUTATED_* code and the flag stays set in Altium. The failure factory is passed by the caller so each
/// action keeps its own literal error code (the catalogue derives errors from ApiException literals).</summary>
internal sealed class ReadOnlyDocumentGuard
{
    private readonly IServerDocument document;
    private readonly string path;
    private readonly string action;
    private readonly Func<string, object, ApiException> fail;
    private readonly JsonObject evidence = new();

    private ReadOnlyDocumentGuard(IServerDocument document, string path, string action, Func<string, object, ApiException> fail)
    {
        this.document = document;
        this.path = path;
        this.action = action;
        this.fail = fail;
        InitiallyModified = document.GetModified();
        HashBefore = Hash(path);
        fingerprintBefore = InitiallyModified ? null : ReadOnlyJobFlags.Fingerprint(path);
    }

    private readonly string? fingerprintBefore;

    internal bool InitiallyModified { get; }

    /// <summary>Lowercase hex SHA-256 of the on-disk file when the guard began.</summary>
    internal string HashBefore { get; }

    /// <summary>Attach step evidence (e.g. the connectivity refresh flags) to the mutation error's details under
    /// "evidence", so a failure records which step flipped the flag. Never part of a successful result.</summary>
    internal void Note(string key, JsonNode? value) => evidence[key] = value;

    private bool reportModifiedAfter;

    /// <summary>SCH-RENDER-DIRTY: Seal also states documents_modified_after (the guarded document when it is still modified
    /// after the verify, i.e. only when it was modified before the call; otherwise []).</summary>
    internal ReadOnlyDocumentGuard ReportingModifiedAfter()
    {
        reportModifiedAfter = true;
        return this;
    }

    internal static ReadOnlyDocumentGuard Begin(IServerDocument document, string path, string action, Func<string, object, ApiException> fail) =>
        new(document, path, action, fail);

    /// <summary>Throws the caller's mutation error when the file hash changed or the flag became set; otherwise returns
    /// the read_only_unchanged value (true, or "unverified_document_already_modified").</summary>
    internal JsonNode Verify()
    {
        var after = Hash(path);
        var modifiedAfter = document.GetModified();
        // Only Altium's flag changed (e.g. a connectivity refresh): restore it, nothing was saved or edited.
        if (!InitiallyModified && modifiedAfter)
        {
            if (ReadOnlyJobFlags.TryRestore(document, path, HashBefore, after, fingerprintBefore, out var restoreRefusal))
            {
                modifiedAfter = false;
                evidence["modified_flag_restored"] = true;
                ReadOnlyJobFlags.NoteGuardRestored(path);
            }
            else
                evidence["modified_flag_restore_refused"] = restoreRefusal;
        }
        var verdict = ReadOnlyGuardCore.Evaluate(InitiallyModified, modifiedAfter, HashBefore, after);
        if (verdict.Mutated)
        {
            var details = ReadOnlyGuardCore.MutationDetails(HashBefore, after, InitiallyModified, modifiedAfter);
            if (evidence.Count > 0)
                details["evidence"] = evidence.DeepClone();
            throw fail(ReadOnlyGuardCore.MutationMessage(action, path), details);
        }
        return verdict.ReadOnlyUnchanged;
    }

    /// <summary>Verify, then return the result with read_only_unchanged set (serialised with the response options).</summary>
    internal JsonObject Seal(object result)
    {
        var unchanged = Verify();
        using var profSerialize = Prof.Span("readonly_guard.to_node");
        var node = result as JsonObject ?? JsonSerializer.SerializeToNode(result, JsonOptions.Default)?.AsObject()
            ?? throw new InvalidOperationException("Read-only result must serialise to a JSON object.");
        node["read_only_unchanged"] = unchanged;
        if (reportModifiedAfter)
            node["documents_modified_after"] = document.GetModified() ? new JsonArray(JsonValue.Create(path)) : new JsonArray();
        return node;
    }

    /// <summary>Typed failures instead of an untyped 500: a missing file is 404 FILE_NOT_FOUND; a file another process
    /// holds open exclusively (or denies read access to) is 409 DOCUMENT_LOCKED. The flag is not touched.</summary>
    private static string Hash(string path)
    {
        using var profHash = Prof.Span("readonly_guard.hash");
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ApiException(404, "FILE_NOT_FOUND", "Read-only guard cannot hash a missing file: " + path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ApiException(409, "DOCUMENT_LOCKED", "Read-only guard cannot read the file to hash it (locked or access denied): " + path, new { path, reason = error.GetType().Name + ": " + error.Message });
        }
    }
}

/// <summary>Job documents that this job's own open call brought up (SCH-REFRESH-TITLE). Altium may set the modified flag
/// during the open itself or only later, while it finishes loading the document after the action returned (live
/// 2026-12-08: a sheet etch had written earlier opened unmodified and was modified by the time the job ended). The worker
/// therefore records EVERY document its open call loaded, with the on-disk hash taken BEFORE the open, a read-only
/// in-memory fingerprint taken right AFTER it and whether the flag was already set then, and <see cref="ManagedActions.Execute"/> reports them as resource_actuals.opened_modified_documents
/// (always overwritten from this record, never taken from an action result). The host lifecycle may then close such a
/// document without saving (DocumentLifecycleCore.OpenedModifiedRefusal decides); nothing here clears a flag or saves.</summary>
internal static class OpenedModifiedDocuments
{
    internal const string ResultKey = "opened_modified_documents";
    internal sealed record Entry(string Sha256BeforeOpen, string? FingerprintAtOpen, bool ModifiedAtOpen = true);
    [ThreadStatic] private static Dictionary<string, Entry>? entries;
    [ThreadStatic] private static int depth;

    /// <summary>Return the open document, or open it and record it (whether or not the open already set the modified
    /// flag: Altium can set it after the action returned). The record only lets the host lifecycle close the document
    /// without saving when it is modified at the end of a read-only job AND hash and fingerprint are unchanged.</summary>
    internal static IServerDocument? Open(IClient client, string kind, string path)
    {
        if (IClientHelper.GetDocumentByPath(client, path) is { } existing)
            return existing;
        var before = DocumentLifecycleCore.TryFileSha256(path);
        var document = IClientHelper.OpenDocument(client, kind, path);
        if (document is not null && before is not null)
            Record(path, before, InMemoryFingerprint(path), document.GetModified());
        return document;
    }

    /// <summary>LOADMOD1 (DF6SMOKE1 855d85ee): true when this job's own recorded open loaded the document (it was not open
    /// when that open ran). A write action's "already modified" refusal exempts such a document: its flag is Altium's
    /// load flag, not operator changes. A document the user had open is never recorded, so it keeps the refusal.</summary>
    internal static bool OpenedByThisJob(string path) => depth > 0 && entries is not null && entries.ContainsKey(Path.GetFullPath(path));

    internal static void Record(string path, string sha256Before, string? fingerprintAtOpen, bool modifiedAtOpen = true)
    {
        if (depth > 0)
            (entries ??= new(StringComparer.OrdinalIgnoreCase))[Path.GetFullPath(path)] = new(sha256Before, fingerprintAtOpen, modifiedAtOpen);
    }

    /// <summary>Read-only fingerprint of a loaded SchDoc's in-memory primitives: count plus SHA-256 over object id,
    /// UniqueId and bounding rectangle of every primitive in iterator order. Null when it cannot be read (the host then
    /// refuses to discard). Used at the open site and again by the host lifecycle before a close-without-save.</summary>
    internal static string? InMemoryFingerprint(string path)
    {
        if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) || SCH.GlobalVars.SchServer is not { } server)
            return null;
        try
        {
            if (SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) is not { } schematic)
                return null;
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
            if (iterator is null)
                return null;
            var text = new System.Text.StringBuilder();
            var count = 0;
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator), count++)
                {
                    text.Append(value.Internal_GetState_ObjectId()).Append('|').Append(value.GetState_UniqueId()).Append('|');
                    if (value is SCH.ISch_GraphicalObject graphical)
                    {
                        // Some primitives have no bounding rectangle (BoundingRectangle throws "Interface not supported",
                        // live 2026-12-07 on a repeated-channel project); a fixed marker keeps the fingerprint
                        // deterministic instead of making the whole document unverifiable.
                        try
                        {
                            var box = SCH.ISch_GraphicalObjectHelper.BoundingRectangle(graphical);
                            text.Append(box.X1).Append(',').Append(box.Y1).Append(',').Append(box.X2).Append(',').Append(box.Y2);
                        }
                        catch (System.Runtime.InteropServices.COMException) { text.Append("no-bounds"); }
                    }
                    text.Append('\n');
                }
            }
            finally
            {
                var owned = iterator;
                SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
            }
            return count + ":sha256:" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
        }
        catch (Exception error) when (error is not ApiException) { return null; }
    }

    /// <summary>Run one top-level action; nested Execute calls (change sets) share the outer record.</summary>
    internal static object Track(Func<object> action)
    {
        if (depth++ == 0)
            entries = null;
        try
        {
            var result = action();
            return depth == 1 ? Attach(result, entries) : result;
        }
        finally
        {
            if (--depth == 0)
                entries = null;
        }
    }

    /// <summary>Overwrite resource_actuals.opened_modified_documents with what this worker recorded, or remove a value
    /// an action result carried itself: only the open site can declare a document opened-modified.</summary>
    internal static object Attach(object result, IReadOnlyDictionary<string, Entry>? recorded)
    {
        var hasRecord = recorded is { Count: > 0 };
        JsonObject? node = result as JsonObject;
        if (node is null)
        {
            // Typed/anonymous results cannot carry the key: no source outside this class names it (enforced by
            // tests/test_lifecycle_open_close.py), so only JSON-node results need the runtime strip.
            if (!hasRecord)
                return result!;
            node = JsonSerializer.SerializeToNode(result, JsonOptions.Default) as JsonObject;
            if (node is null)
                return result!;
        }
        var actuals = node["resource_actuals"] as JsonObject;
        if (!hasRecord)
        {
            if (actuals?.ContainsKey(ResultKey) == true)
                actuals.Remove(ResultKey);
            return node;
        }
        actuals ??= new JsonObject();
        actuals[ResultKey] = new JsonArray(recorded!.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Select(item => (JsonNode?)new JsonObject { ["path"] = item.Key, ["sha256_before_open"] = item.Value.Sha256BeforeOpen, ["fingerprint_at_open"] = item.Value.FingerprintAtOpen, ["modified_at_open"] = item.Value.ModifiedAtOpen }).ToArray());
        node["resource_actuals"] = actuals;
        return node;
    }
}
