using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// Altium-free core of <c>multiboard.system.plan</c> / <c>.apply</c>: the declarative system (modules bound to child
/// projects, connections between module entries), its diff against an MbsDoc readback, the plan hash and the
/// post-apply check. The plugin feeds it the <c>multiboard.inspect</c> readback and the child projects' connectors;
/// tools/MultiBoardSystemPlanTests runs the same source without Altium.
/// </summary>
internal static class MultiBoardSystemPlan
{
    /// <summary>Connection kinds the system diagram draws (Altium's connection types without the "sdct" prefix).</summary>
    internal static readonly string[] Kinds = ["direct", "wire", "cable", "harness"];

    internal sealed record Module(string Designator, string? Title, string ChildProject, string? BoardFile, double X, double Y, double Width, double Height);

    internal sealed record Connection(string FromModule, string FromEntry, string ToModule, string ToEntry, string Kind)
    {
        internal string From => FromModule + "." + FromEntry;
        internal string To => ToModule + "." + ToEntry;
        /// <summary>Direction-free identity: a connection drawn from either end is the same connection.</summary>
        internal string Key => PairKey(From, To);
    }

    internal sealed record Desired(Module[] Modules, Connection[] Connections);

    /// <summary>A module as read back: designator, title, the child project it is bound to (full path, or null) and its entries.</summary>
    internal sealed record ExistingModule(string Designator, string? Title, string? Source, string[] Entries, string? BoardFile = null);

    /// <summary>A connection as read back: its endpoints as module.entry and its kind (null when unknown).</summary>
    internal sealed record ExistingConnection(string? Designator, string[] Endpoints, string? Kind)
    {
        internal string? Key => Endpoints.Length == 2 ? PairKey(Endpoints[0], Endpoints[1]) : null;
    }

    internal sealed record Change(string Object, string Action, string Key, object Detail);

    internal sealed record Conflict(string Code, string Key, string Message);

    internal sealed record Result(Change[] Changes, Conflict[] Conflicts, string[] Kept, string[] Unmanaged, string[] Warnings);

    internal static string PairKey(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? a + "<>" + b : b + "<>" + a;

    /// <summary>Parse and validate the declarative part of the request (<c>modules</c>, <c>connections</c>).</summary>
    internal static Desired Parse(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "multiboard.system params must be an object.");
        var modules = new List<Module>();
        if (parameters.TryGetProperty("modules", out var moduleValues))
        {
            if (moduleValues.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "modules must be an array.");
            foreach (var value in moduleValues.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Object)
                    throw new ApiException(400, "INVALID_FIELD_TYPE", "every module must be an object.");
                JsonFields.Only(value, "multiboard.system module", "designator", "title", "child_project", "board_file", "x", "y", "width", "height");
                var designator = Name(value, "designator");
                var child = JsonFields.String(value, "child_project");
                if (string.IsNullOrWhiteSpace(child) || !child.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(400, "MULTIBOARD_SYSTEM_CHILD_NOT_PRJPCB", $"Module {designator}: child_project must be a .PrjPcb path.", new { module = designator, child_project = child });
                var board = JsonFields.String(value, "board_file");
                if (board is not null && !board.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(400, "MULTIBOARD_SYSTEM_BOARD_NOT_PCBDOC", $"Module {designator}: board_file must be a .PcbDoc path.", new { module = designator, board_file = board });
                var width = Number(value, "width", designator);
                var height = Number(value, "height", designator);
                if (width <= 0 || height <= 0)
                    throw new ApiException(400, "MULTIBOARD_SYSTEM_MODULE_SIZE_INVALID", $"Module {designator}: width and height must be positive.", new { module = designator, width, height });
                var title = JsonFields.String(value, "title");
                modules.Add(new Module(designator, string.IsNullOrWhiteSpace(title) ? null : title, child.Trim(), board?.Trim(), Number(value, "x", designator), Number(value, "y", designator), width, height));
            }
        }
        var duplicate = modules.GroupBy(m => m.Designator, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new ApiException(400, "MULTIBOARD_SYSTEM_DUPLICATE_MODULE", $"Module {duplicate.Key} is listed twice.", new { module = duplicate.Key });
        var overlap = modules.SelectMany((a, i) => modules.Skip(i + 1).Where(b => Overlaps(a, b)).Select(b => (a.Designator, b.Designator))).FirstOrDefault();
        if (overlap != default)
            throw new ApiException(400, "MULTIBOARD_SYSTEM_MODULES_OVERLAP", $"Modules {overlap.Item1} and {overlap.Item2} overlap on the sheet.", new { modules = new[] { overlap.Item1, overlap.Item2 } });
        var connections = new List<Connection>();
        if (parameters.TryGetProperty("connections", out var connectionValues))
        {
            if (connectionValues.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "connections must be an array.");
            foreach (var value in connectionValues.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Object)
                    throw new ApiException(400, "INVALID_FIELD_TYPE", "every connection must be an object.");
                JsonFields.Only(value, "multiboard.system connection", "from", "to", "kind");
                var (fromModule, fromEntry) = Endpoint(value, "from");
                var (toModule, toEntry) = Endpoint(value, "to");
                if (fromModule == toModule && fromEntry == toEntry)
                    throw new ApiException(400, "MULTIBOARD_SYSTEM_CONNECTION_SELF", $"Connection {fromModule}.{fromEntry} starts and ends on the same entry.");
                var kind = (JsonFields.String(value, "kind") ?? "wire").Trim().ToLowerInvariant();
                if (!Kinds.Contains(kind))
                    throw new ApiException(400, "MULTIBOARD_SYSTEM_CONNECTION_KIND_UNKNOWN", $"Connection kind '{kind}' is not one of {string.Join(", ", Kinds)}.", new { kind, known = Kinds });
                connections.Add(new Connection(fromModule, fromEntry, toModule, toEntry, kind));
            }
        }
        var twice = connections.GroupBy(c => c.Key, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null)
            throw new ApiException(400, "MULTIBOARD_SYSTEM_DUPLICATE_CONNECTION", $"Connection {twice.Key} is listed twice.", new { connection = twice.Key });
        if (modules.Count == 0 && connections.Count == 0)
            throw new ApiException(400, "MULTIBOARD_SYSTEM_EMPTY", "Provide at least one module or connection.");
        return new Desired([.. modules], [.. connections]);
    }

    /// <summary>
    /// Diff the desired system against the readback. Modules are matched by designator; an existing module with the same
    /// child project (and title, when one is asked for) is kept, anything else under that designator is a conflict (this
    /// route never rebinds or moves an existing module). Connections are matched by their endpoint pair in either
    /// direction. An endpoint must name an entry the module has, or, for a module this plan creates, a connector of its
    /// child project (<paramref name="childConnectors"/>: full child path -> connector designators). Modules and
    /// connections that are not listed stay as they are (<c>unmanaged</c>).
    /// </summary>
    internal static Result Diff(Desired desired, IReadOnlyList<ExistingModule> modules, IReadOnlyList<ExistingConnection> connections,
        Func<string, string> fullPath, IReadOnlyDictionary<string, string[]> childConnectors)
    {
        var changes = new List<Change>();
        var conflicts = new List<Conflict>();
        var kept = new List<string>();
        var warnings = new List<string>();
        var byDesignator = modules.GroupBy(m => m.Designator, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var entries = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var module in modules)
            entries[module.Designator] = module.Entries;
        var created = new HashSet<string>(StringComparer.Ordinal);
        foreach (var want in desired.Modules)
        {
            var child = fullPath(want.ChildProject);
            if (!byDesignator.TryGetValue(want.Designator, out var have))
            {
                created.Add(want.Designator);
                entries[want.Designator] = childConnectors.TryGetValue(child, out var connectors) ? connectors : [];
                if (entries[want.Designator].Length == 0)
                    warnings.Add($"Module {want.Designator}: its child project has no connectors (no part with the parameter System=Connector); the module is created without entries.");
                changes.Add(new Change("module", "create", want.Designator, new
                {
                    designator = want.Designator,
                    title = want.Title,
                    child_project = child,
                    board_file = want.BoardFile is null ? null : fullPath(want.BoardFile),
                    x = want.X,
                    y = want.Y,
                    width = want.Width,
                    height = want.Height,
                    connectors = entries[want.Designator]
                }));
                continue;
            }
            if (have.Source is null || !string.Equals(fullPath(have.Source), child, StringComparison.OrdinalIgnoreCase))
                conflicts.Add(new Conflict("MULTIBOARD_SYSTEM_MODULE_CONFLICT", want.Designator, $"Module {want.Designator} exists bound to '{have.Source ?? "(nothing)"}', not '{child}'; this route does not rebind modules."));
            else if (want.Title is not null && !string.Equals(have.Title, want.Title, StringComparison.Ordinal))
                conflicts.Add(new Conflict("MULTIBOARD_SYSTEM_MODULE_CONFLICT", want.Designator, $"Module {want.Designator} exists with title '{have.Title}', not '{want.Title}'."));
            else
            {
                kept.Add(want.Designator);
                if (want.BoardFile is not null && have.BoardFile is not null && !string.Equals(fullPath(want.BoardFile), fullPath(have.BoardFile), StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"Module {want.Designator}: kept with its board '{have.BoardFile}'; the requested board_file '{want.BoardFile}' is not applied to an existing module.");
            }
        }
        var existing = connections.Where(c => c.Key is not null).GroupBy(c => c.Key!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var want in desired.Connections)
        {
            var missing = new[] { (want.FromModule, want.FromEntry), (want.ToModule, want.ToEntry) }
                .Select(end => EndpointProblem(end.Item1, end.Item2, entries, created)).FirstOrDefault(problem => problem is not null);
            if (missing is not null)
            {
                conflicts.Add(missing with { Key = want.Key });
                continue;
            }
            if (existing.TryGetValue(want.Key, out var have))
            {
                if (have.Kind is not null && !string.Equals(have.Kind, want.Kind, StringComparison.OrdinalIgnoreCase))
                    conflicts.Add(new Conflict("MULTIBOARD_SYSTEM_CONNECTION_CONFLICT", want.Key, $"Connection {want.From} - {want.To} exists as '{have.Kind}', not '{want.Kind}'."));
                else
                    kept.Add(want.Key);
                continue;
            }
            changes.Add(new Change("connection", "create", want.Key, new { from = want.From, to = want.To, kind = want.Kind }));
        }
        // Altium accepts an entry in more than one connection (live: direct + wire on one entry, compile 0 violations);
        // the plan names every entry the result would share, so a typo in an endpoint does not pass silently.
        warnings.AddRange(SharedEntryWarnings(connections, changes.Where(c => c.Object == "connection").Select(c => c.Key)));
        var listedModules = desired.Modules.Select(m => m.Designator).ToHashSet(StringComparer.Ordinal);
        var listedConnections = desired.Connections.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var unmanaged = modules.Select(m => m.Designator).Where(d => !listedModules.Contains(d))
            .Concat(connections.Where(c => c.Key is null || !listedConnections.Contains(c.Key)).Select(c => c.Designator ?? c.Key ?? "?"))
            .ToArray();
        return new Result([.. changes], [.. conflicts], [.. kept], unmanaged, [.. warnings]);
    }

    /// <summary>Warnings for entries that the existing plus the created connections would use more than once.</summary>
    internal static string[] SharedEntryWarnings(IEnumerable<ExistingConnection> existing, IEnumerable<string> createdKeys)
    {
        var ends = existing.Select(c => c.Endpoints).Concat(createdKeys.Select(key => key.Split("<>")))
            .SelectMany(pair => pair.Distinct(StringComparer.Ordinal));
        return ends.GroupBy(end => end, StringComparer.Ordinal).Where(g => g.Count() > 1).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"Entry {g.Key} would be used by {g.Count()} connections (Altium allows it; check the endpoints).").ToArray();
    }

    /// <summary>The plan hash binds the MbsDoc bytes, the normalized request and the change list.</summary>
    internal static string Hash(string mbsdocSha256, Desired desired, Result result, Func<string, string> fullPath,
        IReadOnlyDictionary<string, string[]>? childConnectors = null, IReadOnlyList<string>? pendingImport = null) => CanonicalJson.Hash(new
    {
        mbsdoc_sha256 = mbsdocSha256.ToLowerInvariant(),
        child_connectors = (childConnectors ?? new Dictionary<string, string[]>()).OrderBy(p => p.Key.ToLowerInvariant(), StringComparer.Ordinal)
            .Select(p => new { child = p.Key.ToLowerInvariant(), connectors = p.Value.Order(StringComparer.Ordinal).ToArray() }).ToArray(),
        pending_import = (pendingImport ?? []).Order(StringComparer.Ordinal).ToArray(),
        modules = desired.Modules.OrderBy(m => m.Designator, StringComparer.Ordinal).Select(m => new
        {
            m.Designator,
            m.Title,
            child_project = fullPath(m.ChildProject).ToLowerInvariant(),
            board_file = m.BoardFile is null ? null : fullPath(m.BoardFile).ToLowerInvariant(),
            m.X,
            m.Y,
            m.Width,
            m.Height
        }).ToArray(),
        connections = desired.Connections.Select(c => new { key = c.Key, c.Kind }).OrderBy(c => c.key, StringComparer.Ordinal).ToArray(),
        changes = result.Changes.Select(c => c.Object + ":" + c.Action + ":" + c.Key).ToArray(),
        conflicts = result.Conflicts.Select(c => c.Code + ":" + c.Key).OrderBy(c => c, StringComparer.Ordinal).ToArray()
    });

    /// <summary>After apply: every listed module and connection must read back (a re-diff has no change and no conflict),
    /// every created module whose child project has connectors must have entries, and nothing else may have appeared or gone.</summary>
    internal static string[] Mismatches(Desired desired, Result planned, IReadOnlyList<ExistingModule> beforeModules, IReadOnlyList<ExistingConnection> beforeConnections,
        IReadOnlyList<ExistingModule> afterModules, IReadOnlyList<ExistingConnection> afterConnections, Func<string, string> fullPath,
        IReadOnlyDictionary<string, string[]> childConnectors)
    {
        var problems = new List<string>();
        var again = Diff(desired, afterModules, afterConnections, fullPath, new Dictionary<string, string[]>());
        problems.AddRange(again.Changes.Select(c => $"{c.Object} {c.Key} did not read back"));
        problems.AddRange(again.Conflicts.Select(c => $"{c.Code} {c.Key}: {c.Message}"));
        foreach (var module in desired.Modules.Where(m => planned.Changes.Any(c => c.Object == "module" && c.Key == m.Designator)))
            if (childConnectors.TryGetValue(fullPath(module.ChildProject), out var connectors) && connectors.Length > 0
                && afterModules.FirstOrDefault(m => m.Designator == module.Designator) is { Entries.Length: 0 })
                problems.Add($"module {module.Designator} has no entries after the import from its child project ({connectors.Length} connector designators expected)");
        var wantModules = beforeModules.Count + planned.Changes.Count(c => c.Object == "module");
        var wantConnections = beforeConnections.Count + planned.Changes.Count(c => c.Object == "connection");
        if (afterModules.Count != wantModules)
            problems.Add($"module count {afterModules.Count}, expected {wantModules}");
        if (afterConnections.Count != wantConnections)
            problems.Add($"connection count {afterConnections.Count}, expected {wantConnections}");
        foreach (var before in beforeModules)
            if (afterModules.FirstOrDefault(m => m.Designator == before.Designator) is { } after
                && !before.Entries.Order(StringComparer.Ordinal).SequenceEqual(after.Entries.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                problems.Add($"existing module {before.Designator} changed its entries ({string.Join(",", before.Entries)} -> {string.Join(",", after.Entries)})");
        var gone = beforeModules.Select(m => m.Designator).Except(afterModules.Select(m => m.Designator), StringComparer.Ordinal).ToArray();
        if (gone.Length > 0)
            problems.Add("modules disappeared: " + string.Join(", ", gone));
        return [.. problems];
    }

    /// <summary>Warnings for new modules that overlap a module already on the sheet (rects: designator, x, y, width, height).</summary>
    internal static string[] OverlapWarnings(Desired desired, Result result, IEnumerable<(string Designator, double[] Rect)> existing) =>
        desired.Modules.Where(m => result.Changes.Any(c => c.Object == "module" && c.Key == m.Designator))
            .SelectMany(m => existing.Where(e => e.Rect.Length == 4 && Overlaps(m, new Module(e.Designator, null, "", null, e.Rect[0], e.Rect[1], e.Rect[2], e.Rect[3])))
                .Select(e => $"Module {m.Designator} overlaps module {e.Designator} that is already on the sheet."))
            .ToArray();

    /// <summary>The connection kinds whose native connection-type name (sdct + kind) is missing from <paramref name="enumNames"/>.</summary>
    internal static string[] MissingKindNames(IEnumerable<string> enumNames)
    {
        var names = enumNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Kinds.Where(kind => !names.Contains("sdct" + kind)).Select(kind => "sdct" + kind).ToArray();
    }

    /// <summary>Picks the import differences that appeared after the new modules were placed (<paramref name="after"/> ids not in
    /// <paramref name="before"/>). A new difference whose kind, descriptor and fields equal a difference that was already pending
    /// cannot be told apart from it and is reported as ambiguous.</summary>
    internal static (string[] Ids, string[] Ambiguous) ImportSelection(IEnumerable<JsonElement> before, IEnumerable<JsonElement> after)
    {
        static string Id(JsonElement d) => d.GetProperty("difference_id").GetString() ?? "";
        static string Key(JsonElement d) => (d.TryGetProperty("kind", out var k) ? k.ToString() : "") + "\n" + (d.TryGetProperty("tree_descriptor", out var t) ? t.ToString() : "")
            + "\n" + (d.TryGetProperty("semantic_fields", out var f) ? string.Join("\n", f.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.Name + "=" + p.Value)) : "");
        var pre = before.ToArray();
        var preIds = pre.Select(Id).ToHashSet(StringComparer.Ordinal);
        var preKeys = pre.Select(Key).ToHashSet(StringComparer.Ordinal);
        var fresh = after.Where(d => !preIds.Contains(Id(d))).ToArray();
        return (fresh.Where(d => !preKeys.Contains(Key(d))).Select(Id).ToArray(), fresh.Where(d => preKeys.Contains(Key(d))).Select(Id).ToArray());
    }

    private static Conflict? EndpointProblem(string module, string entry, Dictionary<string, string[]> entries, HashSet<string> created)
    {
        if (!entries.TryGetValue(module, out var known))
            return new Conflict("MULTIBOARD_SYSTEM_MODULE_UNKNOWN", "", $"Module {module} is neither in the MbsDoc nor in this request.");
        if (known.Contains(entry, StringComparer.Ordinal))
            return null;
        return created.Contains(module)
            ? new Conflict("MULTIBOARD_SYSTEM_ENTRY_NOT_A_CONNECTOR", "", $"{module}.{entry}: the child project has no connector {entry} (connectors are components with the parameter System=Connector; found: {List(known)}).")
            : new Conflict("MULTIBOARD_SYSTEM_ENTRY_NOT_FOUND", "", $"{module}.{entry}: the module has no entry {entry} (entries: {List(known)}).");
    }

    private static string List(string[] values) => values.Length == 0 ? "none" : string.Join(", ", values);

    private static bool Overlaps(Module a, Module b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private static string Name(JsonElement value, string field)
    {
        var text = JsonFields.String(value, field)?.Trim();
        if (string.IsNullOrEmpty(text) || text.Contains('.') || text.Any(char.IsWhiteSpace))
            throw new ApiException(400, "MULTIBOARD_SYSTEM_DESIGNATOR_INVALID", $"{field} must be a non-empty designator without dots or spaces.", new { field, value = text });
        return text;
    }

    private static double Number(JsonElement value, string field, string module) =>
        value.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.Number && double.IsFinite(item.GetDouble())
            ? item.GetDouble()
            : throw new ApiException(400, "FIELD_REQUIRED", $"Module {module}: {field} must be a number (MbsDoc sheet units).", new { module, field });

    private static (string Module, string Entry) Endpoint(JsonElement value, string field)
    {
        var text = JsonFields.String(value, field)?.Trim() ?? "";
        var dot = text.IndexOf('.');
        if (dot <= 0 || dot == text.Length - 1 || text.Any(char.IsWhiteSpace))
            throw new ApiException(400, "MULTIBOARD_SYSTEM_ENDPOINT_INVALID", $"Connection {field} must be 'module.entry' (for example M1.X2).", new { field, value = text });
        return (text[..dot], text[(dot + 1)..]);
    }
}
