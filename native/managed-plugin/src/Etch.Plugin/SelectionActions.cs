using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>altium.selection.get</c> / <c>altium.selection.validate</c> (C6 §3.6, digest
/// B-selection-C6; selection research S1–S6). Reads the operator's current selection in the
/// current view's document as an immutable, paged snapshot of <see cref="ObjectRecords"/>.
/// Passive: no Show/Open/Compile, no foreground lease, no selection or view writes, no dialogs
/// (no allow-list; the global dialog monitor fails unknown dialogs closed).
/// </summary>
internal static class SelectionActions
{
    internal const string Schema = "org.etch.selection";
    internal const string ValidationSchema = "org.etch.selection-validation";
    internal const string Version = "1.0.0";
    internal const int MaxSnapshots = 16;
    internal const int DefaultPageSize = 200;
    internal const int MaxPageSize = 1000;
    internal const int MaxValidateObjects = 5000;

    internal sealed record Snapshot(string snapshot_id, string document_path, string document_kind, string document_sha256, bool document_modified, DateTimeOffset utc,
        object context, object summary, ObjectRecords.Record[] objects);

    private sealed class Entry(Snapshot value, long touched)
    {
        internal Snapshot Value { get; } = value;
        internal long Touched { get; set; } = touched;
    }

    // In memory only: a Worker reload loses every snapshot (→ SNAPSHOT_MISSING). Bounded by
    // count (least recently used is evicted), never by object count or age.
    private static readonly Dictionary<string, Entry> Snapshots = new(StringComparer.Ordinal);
    private static readonly object Gate = new();
    private static long _clock;

    internal static object Get(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "altium.selection.get", "snapshot_id", "page", "page_size");
        var pageSize = JsonFields.Int(parameters, "page_size", DefaultPageSize);
        var page = JsonFields.Int(parameters, "page", 0);
        if (pageSize is < 1 or > MaxPageSize || page < 0)
            throw new ApiException(400, "PAGE_INVALID", $"page must be >= 0 (0-based) and page_size 1..{MaxPageSize}.");
        var requested = JsonFields.String(parameters, "snapshot_id");
        object? guard = null;
        Snapshot snapshot;
        if (requested is not null)
            snapshot = Find(requested);
        else
            (snapshot, guard) = Take(client);
        var total = snapshot.objects.Length;
        var pageCount = (total + pageSize - 1) / pageSize;
        if (page > 0 && page >= pageCount)
            throw new ApiException(400, "PAGE_INVALID", $"page {page} is beyond the last page.", new { snapshot.snapshot_id, page, page_size = pageSize, page_count = pageCount, total });
        return new
        {
            schema = Schema,
            version = Version,
            record_schema = new { schema = ObjectRecords.Schema, version = ObjectRecords.Version },
            instance = InstanceConfiguration.Id,
            snapshot.snapshot_id,
            fresh = requested is null,
            snapshot.utc,
            snapshot_age_s = Math.Round((DateTimeOffset.UtcNow - snapshot.utc).TotalSeconds, 3),
            active_document = snapshot.document_path,
            snapshot.document_kind,
            snapshot.document_sha256,
            snapshot.document_modified,
            snapshot.context,
            snapshot.summary,
            page = new { page, page_size = pageSize, page_count = pageCount, total, next_page = page + 1 < pageCount ? (int?)(page + 1) : null },
            objects = snapshot.objects.Skip(page * pageSize).Take(pageSize).ToArray(),
            units = "mm",
            read_only_guard = guard,
            read_only = true
        };
    }

    /// <summary>Read-only check of locators (a snapshot's objects, or records/locators passed in)
    /// against the open documents; every object must be <c>unchanged</c>, else 409 SELECTION_STALE with the diff.</summary>
    internal static object Validate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "altium.selection.validate", "snapshot_id", "objects");
        var snapshotId = JsonFields.String(parameters, "snapshot_id");
        var hasObjects = parameters.TryGetProperty("objects", out var objects);
        if ((snapshotId is null) == !hasObjects)
            throw new ApiException(400, "VALIDATE_TARGET_REQUIRED", "Pass exactly one of snapshot_id or objects.");
        var targets = snapshotId is not null ? SnapshotTargets(snapshotId) : ParseTargets(objects);
        var verdicts = RequireFresh(client, targets, "altium.selection.validate");
        return new { schema = ValidationSchema, version = Version, snapshot_id = snapshotId, status = "fresh", total = verdicts.Length, objects = verdicts, read_only = true };
    }

    // ---- snapshot -------------------------------------------------------------------------

    private static (Snapshot snapshot, object guard) Take(IClient client)
    {
        var view = IClientHelper.GetCurrentView(client) ?? throw new ApiException(409, "ACTIVE_VIEW_MISSING", "No current document view.");
        var owner = IServerDocumentViewHelper.GetOwnerDocument(view) ?? throw new ApiException(409, "ACTIVE_DOCUMENT_MISSING", "The current view has no owner document.");
        var path = owner.GetFileName();
        if (string.IsNullOrWhiteSpace(path))
            throw new ApiException(409, "ACTIVE_DOCUMENT_MISSING", "The current view's document has no file name.");
        var kind = DocumentKind(path) ?? throw new ApiException(422, "SELECTION_DOCUMENT_UNSUPPORTED", path, new { document = path, native_kind = owner.GetKind(), supported = new[] { "PcbDoc", "SchDoc" } });
        if (!File.Exists(path))
            throw new ApiException(409, "SELECTION_DOCUMENT_UNSAVED", "The current document has no file on disk; save it first.", new { document = path });
        path = ServerConfig.Load().RequireAllowedPath(path);
        AutomationModule.LeaseDocumentPaths([path]);
        var before = HashFile(path);
        // Read-only guard (ReadOnlyDocumentGuard): changed bytes or a flag set during the read fail with SELECTION_READ_MUTATED;
        // the flag is never reset (it stays set in Altium).
        var guard = ReadOnlyDocumentGuard.Begin(owner, path, "altium.selection.get", static (message, details) => new ApiException(500, "SELECTION_READ_MUTATED", message, details));
        var wasModified = guard.InitiallyModified;
        var timer = Stopwatch.StartNew();
        {
            var context = Context(view, path, kind);
            var (records, equal) = kind == "pcb" ? ReadPcb(path, before) : ReadSch(path, before);
            var unchanged = guard.Verify();
            if (!equal)
                throw new ApiException(500, "SELECTION_READ_MUTATED", path, new { selection_equal = equal, file_sha256_before = before, file_sha256_after = HashFile(path), modified_before = wasModified, modified_after = owner.GetModified() });
            var snapshot = new Snapshot(Guid.NewGuid().ToString("N"), path, kind, before, wasModified, DateTimeOffset.UtcNow, context, Summary(records, kind), records);
            Store(snapshot);
            return (snapshot, new { selection_equal = true, file_sha256_equal = true, modified_equal = true, read_only_unchanged = unchanged, reads = 2, read_ms = Math.Round(timer.Elapsed.TotalMilliseconds, 1) });
        }
    }

    /// <summary>PCB authority: Altium's selected-object list. The board iterator misses a
    /// selected board outline (S1 68ac22cc), so the list is not filtered by kind; a component's
    /// children appear only when their own flag is set.</summary>
    private static (ObjectRecords.Record[] records, bool equal) ReadPcb(string path, string sha)
    {
        var board = Board(path);
        ObjectRecords.Record[] Read()
        {
            var count = board.GetState_SelectecObjectCount();
            var result = new ObjectRecords.Record[count];
            for (var index = 0; index < count; index++)
            {
                var primitive = PCB.IPCB_BoardHelper.GetState_SelectecObject(board, index)
                    ?? throw new ApiException(500, "SELECTION_READ_MUTATED", path, new { reason = "selected list changed during the read", index, count });
                result[index] = ObjectRecords.Pcb(board, primitive, path, sha);
            }
            return Order(result);
        }
        var first = Read();
        var second = Read();
        return (first, CanonicalJson.Hash(first) == CanonicalJson.Hash(second));
    }

    /// <summary>Schematic: every selectable object with its selection flag set (a selected
    /// parent suppresses its children's flags). The two guard reads compare records without the
    /// compiled mapping; the mapping is computed once, afterwards, for the first read's objects.</summary>
    private static (ObjectRecords.Record[] records, bool equal) ReadSch(string path, string sha)
    {
        var sheet = Sheet(path);
        (SCH.ISch_GraphicalObject value, SCH.ISch_BasicContainer? owner)[] Selected()
        {
            var owners = new Dictionary<object, SCH.ISch_BasicContainer>(ReferenceEqualityComparer.Instance);
            return ObjectRecords.SchObjects(sheet, owners).Where(ObjectRecords.IsSchSelectable).Cast<SCH.ISch_GraphicalObject>()
                .Where(value => value.GetState_Selection()).Select(value => (value, owners.GetValueOrDefault(value))).ToArray();
        }
        var first = Selected();
        var second = Selected();
        var equal = CanonicalJson.Hash(Order(first.Select(item => ObjectRecords.Sch(item.value, item.owner, path, sha)).ToArray())) ==
                    CanonicalJson.Hash(Order(second.Select(item => ObjectRecords.Sch(item.value, item.owner, path, sha)).ToArray()));
        if (!equal)
            return ([], false);
        var mapping = new SelectionMapping(path);
        var records = first.Select(item =>
        {
            var designator = item.value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent") ? SCH.ISch_ComponentHelper.GetState_SchDesignator((SCH.ISch_Component)item.value)?.GetState_Text() : null;
            var result = mapping.For(item.value, designator);
            return ObjectRecords.Sch(item.value, item.owner, path, sha, result, SelectionMapping.SingleNet(result.logical.nets));
        }).ToArray();
        return (Order(records), true);
    }

    private static object Context(IServerDocumentView view, string path, string kind)
    {
        string? layer = null;
        double[]? viewport = null;
        if (kind == "pcb")
        {
            var board = Board(path);
            var rectangle = PCB.IPCB_BoardHelper.GraphicalView_ViewportRect(board);
            viewport = new[] { rectangle.X1, rectangle.Y1, rectangle.X2, rectangle.Y2 }.Select(NativeUnits.CoordToMillimeters).ToArray();
            layer = board.LayerName(PCB.IPCB_BoardHelper.GetState_CurrentLayerV7(board));
        }
        int[]? pixels = null;
        try
        {
            int left = 0, top = 0, width = 0, height = 0;
            view.GetBounds(ref left, ref top, ref width, ref height);
            pixels = [left, top, width, height];
        }
        catch (COMException) { }
        var (project, variant) = SelectionMapping.ProjectContext(path);
        return new
        {
            document_kind = kind,
            current_layer = layer,
            // Schematic: no viewport. Graphical_VirtualRectangle is a padded canvas, not the view.
            viewport_mm = viewport,
            view_pixels = pixels,
            project,
            active_variant = variant,
            authority = "current view owner document; IPCB_Board.GraphicalView_ViewportRect/GetState_CurrentLayerV7; DM_CurrentProjectVariant; captured once, no Show/Open/Compile/foreground lease"
        };
    }

    private static object Summary(ObjectRecords.Record[] records, string kind)
    {
        var bounded = records.Where(record => record.bounds_mm is { Length: 4 }).Select(record => record.bounds_mm!).ToArray();
        return new
        {
            total = records.Length,
            kinds = Counts(records.Select(record => record.kind)),
            nets = Counts(records.Select(record => record.net).OfType<string>()),
            components = Counts(records.Select(record => record.designator ?? record.owner?.designator).OfType<string>()),
            bounds_mm = bounded.Length == 0 ? null : new[]
            {
                bounded.Min(value => Math.Min(value[0], value[2])), bounded.Min(value => Math.Min(value[1], value[3])),
                bounded.Max(value => Math.Max(value[0], value[2])), bounded.Max(value => Math.Max(value[1], value[3]))
            },
            identities = Counts(records.Select(record => record.locator.identity)),
            // Schematic components only; pins/wires/labels carry logical nets, never a physical peer.
            physical = kind != "sch" ? null : records.Where(record => record.kind == "component").Select(record => (record.mapping as SelectionMapping.Result)?.physical)
                .OfType<SelectionMapping.Physical>().GroupBy(value => (value.status, value.reason))
                .OrderBy(group => group.Key.status, StringComparer.Ordinal).ThenBy(group => group.Key.reason, StringComparer.Ordinal)
                .Select(group => new { group.Key.status, group.Key.reason, count = group.Count() }).ToArray()
        };
    }

    private static object[] Counts(IEnumerable<string> values) => values.GroupBy(value => value, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => (object)new { name = group.Key, count = group.Count() }).ToArray();

    /// <summary>Deterministic order: kind, unique id, GUID, fingerprint (GUID breaks ties between equal records).</summary>
    private static ObjectRecords.Record[] Order(ObjectRecords.Record[] records) => records
        .OrderBy(record => record.kind, StringComparer.Ordinal).ThenBy(record => record.unique_id, StringComparer.Ordinal)
        .ThenBy(record => record.locator.guid, StringComparer.Ordinal).ThenBy(record => record.locator.fingerprint_sha256, StringComparer.Ordinal).ToArray();

    private static void Store(Snapshot snapshot)
    {
        lock (Gate)
        {
            while (Snapshots.Count >= MaxSnapshots)
                Snapshots.Remove(Snapshots.MinBy(entry => entry.Value.Touched).Key);
            Snapshots[snapshot.snapshot_id] = new Entry(snapshot, ++_clock);
        }
    }

    private static Snapshot Find(string id)
    {
        lock (Gate)
        {
            if (!Snapshots.TryGetValue(id, out var entry))
                throw new ApiException(404, "SNAPSHOT_MISSING", "Snapshot is unknown: evicted (16 kept) or the Worker reloaded. Take a fresh snapshot.", new { snapshot_id = id, retained = Snapshots.Count, max_snapshots = MaxSnapshots });
            entry.Touched = ++_clock;
            return entry.Value;
        }
    }

    // ---- locator re-validation (internal API for later mutating actions) ------------------

    /// <summary>One object to re-validate: its locator plus, when known, the kind and the record it was read as.</summary>
    internal sealed record Target(string? kind, ObjectRecords.Locator locator, ObjectRecords.Record? expected);

    /// <summary><c>status</c>: <c>unchanged</c>, <c>changed</c>, <c>missing</c>, <c>ambiguous</c>
    /// (identity matches several objects) or <c>unverifiable</c> (fingerprint-only locator).</summary>
    internal sealed record Verdict(int index, string? kind, string document_path, string identity, string status, bool document_sha256_changed,
        string expected_fingerprint, string? actual_fingerprint, string[] changed_fields, ObjectRecords.Record? current)
    {
        /// <summary>Read-only guard verdict of the target's document (true, or "unverified_document_already_modified").</summary>
        public JsonNode? read_only_unchanged { get; init; }
    }

    internal sealed record Resolved(Verdict verdict, object? native);

    internal static readonly string[] Identities = ["unique_id", "fingerprint", "guid", "dimension_parent", "fingerprint_only"];

    internal static Target[] SnapshotTargets(string snapshotId) => Find(snapshotId).objects.Select(record => new Target(record.kind, record.locator, record)).ToArray();

    internal static Verdict[] ValidateLocators(IClient client, IReadOnlyList<Target> targets) => Resolve(client, targets).Select(value => value.verdict).ToArray();

    /// <summary>For mutating follow-ups: every target unchanged, else 409 SELECTION_STALE with the per-object diff.</summary>
    internal static Verdict[] RequireFresh(IClient client, IReadOnlyList<Target> targets, string action)
    {
        var verdicts = ValidateLocators(client, targets);
        var stale = verdicts.Where(verdict => verdict.status != "unchanged").ToArray();
        if (stale.Length > 0)
            throw new ApiException(409, "SELECTION_STALE", $"{stale.Length} of {verdicts.Length} selected objects are no longer unchanged.", new
            {
                action,
                total = verdicts.Length,
                stale_count = stale.Length,
                counts = Counts(verdicts.Select(verdict => verdict.status)),
                stale
            });
        return verdicts;
    }

    /// <summary>Finds each target in its (already open) document by its locator identity and
    /// compares fingerprints. Never opens a document; ambiguity and fingerprint-only identities
    /// are refused. A document SHA change alone is not stale: each target is re-validated.</summary>
    internal static Resolved[] Resolve(IClient client, IReadOnlyList<Target> targets)
    {
        if (targets.Count is < 1 or > MaxValidateObjects)
            throw new ApiException(400, "VALIDATE_TARGET_COUNT_INVALID", $"1..{MaxValidateObjects} objects.");
        var results = new Resolved[targets.Count];
        foreach (var group in targets.Select((target, index) => (target, index)).GroupBy(item => item.target.locator.document_path, StringComparer.OrdinalIgnoreCase))
        {
            var path = ServerConfig.Load().RequireAllowedPath(group.Key);
            var kind = DocumentKind(path) ?? throw new ApiException(422, "SELECTION_DOCUMENT_UNSUPPORTED", path);
            var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(409, "DOCUMENT_NOT_OPEN", path);
            if (!File.Exists(path))
                throw new ApiException(409, "SELECTION_DOCUMENT_UNSAVED", path);
            AutomationModule.LeaseDocumentPaths([path]);
            var sha = HashFile(path);
            // Read-only guard (ReadOnlyDocumentGuard): changed bytes or a flag set during resolution fail; the flag is never reset.
            var guard = ReadOnlyDocumentGuard.Begin(document, path, "altium.selection.validate", static (message, details) => new ApiException(500, "SELECTION_READ_MUTATED", message, details));
            var resolver = kind == "pcb" ? (Func<Target, int, string, Resolved>)new PcbResolver(path).Resolve : new SchResolver(path).Resolve;
            foreach (var (target, index) in group)
                results[index] = resolver(target, index, sha);
            var unchanged = guard.Verify();
            foreach (var (_, index) in group)
                results[index] = results[index] with { verdict = results[index].verdict with { read_only_unchanged = unchanged } };
        }
        return results;
    }

    internal static Target[] ParseTargets(JsonElement objects)
    {
        if (objects.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_FIELD_TYPE", "objects must be an array of object records or locators.");
        var result = new List<Target>();
        foreach (var item in objects.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "LOCATOR_INVALID", $"objects[{result.Count}] must be an object.");
            // A full object record (with kind and its locator) or a bare locator.
            var record = item.TryGetProperty("locator", out var locator);
            var value = record ? locator : item;
            string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            var parsed = new ObjectRecords.Locator(Text(value, "document_path") ?? "", Text(value, "document_sha256") ?? "", Text(value, "identity") ?? "",
                Text(value, "unique_id"), Text(value, "guid"), Text(value, "dimension_guid"), Text(value, "fingerprint_sha256") ?? "");
            if (parsed.document_path.Length == 0 || parsed.fingerprint_sha256.Length == 0 || !Identities.Contains(parsed.identity) ||
                parsed.identity == "unique_id" && parsed.unique_id is null || parsed.identity == "guid" && parsed.guid is null || parsed.identity == "dimension_parent" && parsed.dimension_guid is null)
                throw new ApiException(400, "LOCATOR_INVALID", $"objects[{result.Count}] is not a complete object-record locator.");
            ObjectRecords.Record? expected = null;
            if (record)
            {
                try { expected = item.Deserialize<ObjectRecords.Record>(JsonOptions.Default); }
                catch (JsonException) { }
            }
            result.Add(new Target(record ? Text(item, "kind") : null, parsed, expected));
        }
        return [.. result];
    }

    private static Verdict Judge(Target target, int index, string sha, string status, ObjectRecords.Record? current) =>
        new(index, target.kind ?? current?.kind, target.locator.document_path, target.locator.identity,
            status == "matched" ? current!.locator.fingerprint_sha256 == target.locator.fingerprint_sha256 ? "unchanged" : "changed" : status,
            !string.Equals(sha, target.locator.document_sha256, StringComparison.OrdinalIgnoreCase),
            target.locator.fingerprint_sha256, current?.locator.fingerprint_sha256, ChangedFields(target, current), current);

    private static string[] ChangedFields(Target target, ObjectRecords.Record? current)
    {
        if (current is null || current.locator.fingerprint_sha256 == target.locator.fingerprint_sha256)
            return [];
        if (target.expected is not { } expected)
            return ["fingerprint"];
        var fields = new List<string>();
        void Compare(string name, object? before, object? after)
        {
            if (CanonicalJson.Hash(new { value = before }) != CanonicalJson.Hash(new { value = after }))
                fields.Add(name);
        }
        Compare("kind", expected.kind, current.kind);
        Compare("designator", expected.designator, current.designator);
        Compare("owner", expected.owner, current.owner);
        Compare("pad", expected.pad, current.pad);
        Compare("net", expected.net, current.net);
        Compare("layer", expected.layer, current.layer);
        Compare("bounds_mm", expected.bounds_mm, current.bounds_mm);
        return fields.Count == 0 ? ["geometry"] : [.. fields];
    }

    private sealed class PcbResolver(string path)
    {
        private readonly PCB.IPCB_Board _board = Board(path);
        private List<PCB.IPCB_Primitive>? _objects;
        private Dictionary<string, List<PCB.IPCB_Primitive>>? _byUniqueId;
        private Dictionary<string, List<PCB.IPCB_Primitive>>? _byGuid;

        private List<PCB.IPCB_Primitive> Objects => _objects ??= ObjectRecords.PcbObjects(_board);
        private Dictionary<string, List<PCB.IPCB_Primitive>> ByUniqueId => _byUniqueId ??= Index(primitive => primitive.GetState_UniqueId());
        private Dictionary<string, List<PCB.IPCB_Primitive>> ByGuid => _byGuid ??= Index(Guid);
        private Dictionary<string, List<PCB.IPCB_Primitive>>? _byFingerprint;
        private Dictionary<string, List<PCB.IPCB_Primitive>> ByFingerprint => _byFingerprint ??= Index(primitive => ObjectRecords.Pcb(_board, primitive, "", "").locator.fingerprint_sha256);

        private Dictionary<string, List<PCB.IPCB_Primitive>> Index(Func<PCB.IPCB_Primitive, string?> key)
        {
            var index = new Dictionary<string, List<PCB.IPCB_Primitive>>(StringComparer.OrdinalIgnoreCase);
            foreach (var primitive in Objects)
            {
                var value = key(primitive);
                if (string.IsNullOrWhiteSpace(value))
                    continue;
                if (!index.TryGetValue(value, out var list))
                    index[value] = list = [];
                list.Add(primitive);
            }
            return index;
        }

        private static string? Guid(PCB.IPCB_Primitive primitive)
        {
            try { return ((PCB.IPCB_Primitive2)primitive).GetGUID(); }
            catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
        }

        internal Resolved Resolve(Target target, int index, string sha)
        {
            var locator = target.locator;
            if (locator.identity == "fingerprint_only")
                return new(Judge(target, index, sha, "unverifiable", null), null);
            if (locator.identity == "dimension_parent")
            {
                var dimensions = (ByGuid.GetValueOrDefault(locator.dimension_guid!) ?? []).Where(primitive => primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDimensionObject")).ToArray();
                if (dimensions.Length != 1)
                    return new(Judge(target, index, sha, dimensions.Length == 0 ? "missing" : "ambiguous", null), null);
                // Generated dimension tracks/text regenerate their own GUIDs; find the child
                // through its owning dimension and compare fingerprints among its children.
                var children = Objects.Where(primitive => AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID()) is "eTrackObject" or "eTextObject" && primitive.GetState_InDimension())
                    .Where(primitive => PCB.IPCB_PrimitiveHelper.GetState_Dimension(primitive) is { } owner && string.Equals(Guid(owner), locator.dimension_guid, StringComparison.OrdinalIgnoreCase))
                    .Select(primitive => (primitive, record: ObjectRecords.Pcb(_board, primitive, path, sha))).Where(item => target.kind is null || item.record.kind == target.kind).ToArray();
                var same = children.FirstOrDefault(item => item.record.locator.fingerprint_sha256 == locator.fingerprint_sha256);
                if (same.record is not null)
                    return new(Judge(target, index, sha, "matched", same.record), same.primitive);
                return new(Judge(target, index, sha, children.Length == 0 ? "missing" : "changed", null), null);
            }
            var candidates = (locator.identity switch
            {
                "unique_id" => ByUniqueId.GetValueOrDefault(locator.unique_id!),
                "fingerprint" => ByFingerprint.GetValueOrDefault(locator.fingerprint_sha256),
                _ => ByGuid.GetValueOrDefault(locator.guid!)
            }) ?? [];
            var matches = candidates.Select(primitive => (primitive, record: ObjectRecords.Pcb(_board, primitive, path, sha)))
                .Where(item => target.kind is null || item.record.kind == target.kind).ToArray();
            if (matches.Length != 1)
                return new(Judge(target, index, sha, matches.Length == 0 ? "missing" : "ambiguous", null), null);
            return new(Judge(target, index, sha, "matched", matches[0].record), matches[0].primitive);
        }
    }

    private sealed class SchResolver(string path)
    {
        private readonly SCH.ISch_Document _sheet = Sheet(path);
        private readonly SelectionMapping _mapping = new(path);
        private Dictionary<object, SCH.ISch_BasicContainer>? _owners;
        private Dictionary<string, List<SCH.ISch_GraphicalObject>>? _byUniqueId;

        private Dictionary<string, List<SCH.ISch_GraphicalObject>> ByUniqueId
        {
            get
            {
                if (_byUniqueId is not null)
                    return _byUniqueId;
                _owners = new(ReferenceEqualityComparer.Instance);
                _byUniqueId = new(StringComparer.OrdinalIgnoreCase);
                foreach (var value in ObjectRecords.SchObjects(_sheet, _owners).Where(ObjectRecords.IsSchSelectable).Cast<SCH.ISch_GraphicalObject>())
                {
                    var id = value.GetState_UniqueId();
                    if (string.IsNullOrWhiteSpace(id))
                        continue;
                    if (!_byUniqueId.TryGetValue(id, out var list))
                        _byUniqueId[id] = list = [];
                    list.Add(value);
                }
                return _byUniqueId;
            }
        }

        internal Resolved Resolve(Target target, int index, string sha)
        {
            var locator = target.locator;
            // Schematic locators are unique_id or fingerprint_only; the source handle is advisory (S4 46c0d971).
            if (locator.identity != "unique_id")
                return new(Judge(target, index, sha, "unverifiable", null), null);
            var matches = (ByUniqueId.GetValueOrDefault(locator.unique_id!) ?? [])
                .Select(value => (value, record: ObjectRecords.Sch(value, _owners!.GetValueOrDefault(value), path, sha, null, SelectionMapping.SingleNet(_mapping.Nets(value)))))
                .Where(item => target.kind is null || item.record.kind == target.kind).ToArray();
            if (matches.Length != 1)
                return new(Judge(target, index, sha, matches.Length == 0 ? "missing" : "ambiguous", null), null);
            return new(Judge(target, index, sha, "matched", matches[0].record), matches[0].value);
        }
    }

    // ---- shared helpers -------------------------------------------------------------------

    private static string? DocumentKind(string path) =>
        path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? "pcb" : path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) ? "sch" : null;

    private static PCB.IPCB_Board Board(string path) =>
        PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable."), path)
        ?? throw new ApiException(422, "BOARD_MISSING", path);

    /// <summary>The SCH server is never started here: a schematic in the current view implies it runs.</summary>
    private static SCH.ISch_Document Sheet(string path) =>
        SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable."), path)
        ?? throw new ApiException(422, "SCHEMATIC_MISSING", path);

    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}
