using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using DXP;

namespace Etch.Plugin;

/// <summary>Display modes (alternate graphics, Sch Lib Tools &gt; Mode) of SchLib symbols, read and written through the
/// typed object API only: <c>ISch_Component.DisplayModeCount</c> / <c>DisplayMode</c> and each child's
/// <c>OwnerPartDisplayMode</c>. Mode 0 ("Normal") is never removed. Removing a mode deletes the graphics it owns and
/// shifts every higher mode down by one, as Altium's Mode &gt; Remove does. Designator, parameters and model
/// links belong to every mode and are never touched. Writes are hash-bound, safe-saved, read back after close and
/// reopen and rolled back byte-exact on any failure.</summary>
internal static class SchLibDisplayModeActions
{
    private const int MaxModes = 255;

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.symbol.display_modes.inspect params", "path", "components");
        var path = RequireSchLib(parameters);
        var filter = parameters.TryGetProperty("components", out _) ? JsonFields.Strings(parameters, "components").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var before = Hash(path);
        var wasOpen = IClientHelper.GetDocumentByPath(client, path) is not null;
        _ = Open(client, path);
        var rows = new JsonArray();
        foreach (var component in Components(path))
            if (filter is null || filter.Contains(component.GetState_LibReference()))
                rows.Add(Describe(component));
        if (!wasOpen)
            Close(client, path);
        if (!Hash(path).Equals(before, StringComparison.Ordinal))
            throw new ApiException(500, "DISPLAY_MODES_INSPECT_MUTATED_FILE", path);
        if (filter is not null && rows.Count != filter.Count)
            throw new ApiException(404, "SYMBOL_NOT_FOUND", "Every requested component must exist in the SchLib.", new { missing = filter.Except(rows.Select(row => row!["name"]!.GetValue<string>()), StringComparer.OrdinalIgnoreCase).ToArray() });
        return new { status = "inspected", path, sha256 = before, components = rows, authority = "typed ISch_Component DisplayModeCount and per-child OwnerPartDisplayMode readback" };
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.symbol.display_modes.plan params", "path", "expected_sha256", "operations", "allow_delete");
        return Run(client, parameters, apply: false, fault: null);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.symbol.display_modes.apply params", "path", "expected_sha256", "operations", "allow_delete", "inject_fault");
        // Test-only fault hook for the live rollback proof; plan does not accept it.
        var fault = parameters.TryGetProperty("inject_fault", out var injected) ? injected.GetString() : null;
        if (fault is not null and not "after_save")
            throw new ApiException(400, "INVALID_PARAMS", "inject_fault accepts only \"after_save\" (test-only).");
        return Run(client, parameters, apply: true, fault);
    }

    private static object Run(IClient client, JsonElement parameters, bool apply, string? fault)
    {
        var path = RequireSchLib(parameters);
        var expected = Required(parameters, "expected_sha256").Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        if (!Hash(path).Equals(expected, StringComparison.Ordinal))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Library changed after inspection.", new { expected, actual = Hash(path) });
        var requests = ParseOperations(parameters);
        var allowDelete = parameters.TryGetProperty("allow_delete", out var allow) && allow.ValueKind == JsonValueKind.True;
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var document = Open(client, path);
        var byName = Components(path).ToDictionary(component => component.GetState_LibReference(), StringComparer.OrdinalIgnoreCase);
        var changes = new List<Change>();
        foreach (var request in requests)
        {
            if (!byName.TryGetValue(request.Name, out var component))
                throw new ApiException(404, "SYMBOL_NOT_FOUND", request.Name);
            var change = Resolve(component, request);
            if (change is not null)
                changes.Add(change);
        }
        var destructive = changes.Any(change => change.DeletedPrimitives > 0);
        var operations = changes.Select(change => change.ToJson()).ToArray();
        if (!apply || changes.Count == 0)
        {
            if (preexisting is null)
                Close(client, path);
            if (!Hash(path).Equals(expected, StringComparison.Ordinal))
                throw new ApiException(500, "DISPLAY_MODES_PLAN_MUTATED_FILE", path);
            return new
            {
                status = changes.Count == 0 ? "noop" : "planned",
                path,
                native_sha256 = expected,
                operation_count = operations.Length,
                operations,
                destructive,
                requires_allow_delete = destructive,
                authority = changes.Count == 0 ? "typed display-mode readback: already as requested, document not saved" : "hash-bound display-mode plan"
            };
        }
        if (destructive && !allowDelete)
        {
            if (preexisting is null)
                Close(client, path);
            throw new ApiException(409, "DELETE_NOT_CONFIRMED", "Removing a display mode that owns graphics requires allow_delete=true.", new { operations });
        }
        var backup = Backup(path);
        var phase = "set";
        try
        {
            foreach (var change in changes)
                Mutate(byName[change.Name], change);
            phase = "save";
            using (Etch.ProviderData.EtchSelfWriteGuard.BeginSelfSave())
            {
                document.SetModified(true);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                    throw new ApiException(422, "SCHLIB_SAVE_REJECTED", path);
            }
            Etch.ProviderData.EtchSelfWriteGuard.Note(path);
            if (fault == "after_save")
                throw new ApiException(422, "DISPLAY_MODES_FAULT_INJECTED", "Test-only failure after the native save.");
            phase = "close";
            Close(client, path);
            phase = "reopen";
            _ = Open(client, path);
            phase = "readback";
            var readback = Components(path).ToDictionary(component => component.GetState_LibReference(), StringComparer.OrdinalIgnoreCase);
            var mismatches = new List<string>();
            foreach (var change in changes)
            {
                if (!readback.TryGetValue(change.Name, out var component))
                {
                    mismatches.Add($"{change.Name}: missing");
                    continue;
                }
                var census = Census(component);
                if (component.GetState_DisplayModeCount() != change.To)
                    mismatches.Add($"{change.Name}: display_mode_count {component.GetState_DisplayModeCount()} != {change.To}");
                if (!SameCensus(census, change.ExpectedCensus))
                    mismatches.Add($"{change.Name}: per-mode graphics differ from the plan");
            }
            if (mismatches.Count > 0)
                throw new ApiException(422, "DISPLAY_MODES_READBACK_MISMATCH", "Reopened SchLib differs from the plan.", new { mismatches });
            if (preexisting is null)
                Close(client, path);
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = expected,
                output_sha256 = Hash(path),
                operations,
                authority = "typed ISch_Component DisplayModeCount + OwnerPartDisplayMode mutation, safe-save, close/reopen readback and byte-exact rollback"
            };
        }
        catch (Exception error)
        {
            try
            {
                // Clear the flag first: closing a modified document raises Altium's save prompt.
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                Close(client, path);
                File.Copy(backup, path, true);
                if (!Hash(path).Equals(expected, StringComparison.Ordinal))
                    throw new IOException("restored hash mismatch");
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Display-mode apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            throw new ApiException(422, "DISPLAY_MODES_APPLY_ROLLED_BACK", "Display-mode apply failed; the original SchLib was restored.", new { phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup });
        }
    }

    private sealed record Request(string Name, int? Count, int[] Remove);

    private sealed class Change
    {
        public required string Name { get; init; }
        public required int From { get; init; }
        public required int To { get; init; }
        public required int[] Removed { get; init; }
        public required int Added { get; init; }
        public required int DeletedPrimitives { get; init; }
        public required SortedDictionary<int, SortedDictionary<string, int>> ExpectedCensus { get; init; }
        public object ToJson() => new { component = Name, display_mode_count = new { from = From, to = To }, removed_modes = Removed, added_modes = Added, deleted_primitives = DeletedPrimitives, destructive = DeletedPrimitives > 0 };
    }

    private static Request[] ParseOperations(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("operations", out var ops) || ops.ValueKind != JsonValueKind.Array || ops.GetArrayLength() == 0)
            throw new ApiException(400, "OPERATIONS_REQUIRED", "operations must be a non-empty array.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requests = new List<Request>();
        foreach (var operation in ops.EnumerateArray())
        {
            JsonFields.Only(operation, "display-mode operation", "component", "display_mode_count", "remove_modes");
            var name = Required(operation, "component");
            if (!seen.Add(name))
                throw new ApiException(400, "SYMBOL_REPEATED", name);
            int? count = operation.TryGetProperty("display_mode_count", out var countValue)
                ? countValue.ValueKind == JsonValueKind.Number && countValue.TryGetInt32(out var parsed) ? parsed : throw new ApiException(400, "INVALID_PARAMS", $"{name}: display_mode_count must be an integer.")
                : null;
            var remove = operation.TryGetProperty("remove_modes", out var removeValue)
                ? removeValue.ValueKind == JsonValueKind.Array ? removeValue.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var mode) ? mode : throw new ApiException(400, "INVALID_PARAMS", $"{name}: remove_modes must hold integers.")).ToArray() : throw new ApiException(400, "INVALID_PARAMS", $"{name}: remove_modes must be an array.")
                : [];
            if (count is null && remove.Length == 0)
                throw new ApiException(400, "DISPLAY_MODE_OPERATION_EMPTY", $"{name}: give display_mode_count and/or remove_modes.");
            if (count is < 1 or > MaxModes)
                throw new ApiException(400, "DISPLAY_MODE_COUNT_OUT_OF_RANGE", $"{name}: display_mode_count must be 1..{MaxModes}.");
            if (remove.Distinct().Count() != remove.Length)
                throw new ApiException(400, "DISPLAY_MODE_REPEATED", name);
            if (remove.Contains(0))
                throw new ApiException(400, "DISPLAY_MODE_NORMAL_PROTECTED", $"{name}: mode 0 (Normal) cannot be removed.");
            requests.Add(new Request(name, count, remove));
        }
        return [.. requests];
    }

    /// <summary>Pure planning step: remove the listed modes (higher modes shift down), then append empty modes up to
    /// the requested count. A count below the kept modes is refused: removal must be explicit.</summary>
    private static Change? Resolve(SCH.ISch_Component component, Request request)
    {
        var name = component.GetState_LibReference();
        var from = component.GetState_DisplayModeCount();
        var outOfRange = request.Remove.Where(mode => mode < 1 || mode >= from).ToArray();
        if (outOfRange.Length > 0)
            throw new ApiException(400, "DISPLAY_MODE_OUT_OF_RANGE", $"{name}: remove_modes must lie in 1..{from - 1}.", new { out_of_range = outOfRange, display_mode_count = from });
        var kept = from - request.Remove.Length;
        var to = request.Count ?? kept;
        if (to < kept)
            throw new ApiException(400, "DISPLAY_MODE_COUNT_BELOW_KEPT", $"{name}: display_mode_count {to} is below the {kept} kept modes; list the modes to drop in remove_modes.", new { display_mode_count = from, kept });
        if (request.Remove.Length == 0 && to == from)
            return null;
        var census = Census(component);
        var deleted = request.Remove.Sum(mode => census.TryGetValue(mode, out var kinds) ? kinds.Values.Sum() : 0);
        var expected = new SortedDictionary<int, SortedDictionary<string, int>>();
        foreach (var (mode, kinds) in census)
            if (!request.Remove.Contains(mode))
                expected[Shift(mode, request.Remove)] = kinds;
        return new Change { Name = name, From = from, To = to, Removed = [.. request.Remove.Order()], Added = to - kept, DeletedPrimitives = deleted, ExpectedCensus = expected };
    }

    private static int Shift(int mode, int[] removed) => mode - removed.Count(value => value < mode);

    private static void Mutate(SCH.ISch_Component component, Change change)
    {
        if (change.Removed.Length > 0)
        {
            var drop = new List<SCH.ISch_GraphicalObject>();
            var move = new List<(SCH.ISch_GraphicalObject Item, int Mode)>();
            foreach (var item in ModeGraphics(component))
            {
                int mode = item.GetState_OwnerPartDisplayMode();
                if (change.Removed.Contains(mode))
                    drop.Add(item);
                else if (Shift(mode, change.Removed) != mode)
                    move.Add((item, Shift(mode, change.Removed)));
            }
            foreach (var item in drop)
                component.RemoveSchObject(item);
            foreach (var (item, mode) in move)
                item.SetState_OwnerPartDisplayMode((byte)mode);
        }
        // Show Normal while the count changes, so the current mode never points past the end.
        component.SetState_DisplayMode(0);
        component.SetState_DisplayModeCount_Check(change.To);
    }

    private static JsonObject Describe(SCH.ISch_Component component)
    {
        var count = component.GetState_DisplayModeCount();
        var census = Census(component);
        var modes = new JsonArray();
        for (var mode = 0; mode < count; mode++)
        {
            var kinds = census.TryGetValue(mode, out var value) ? value : new SortedDictionary<string, int>();
            modes.Add(new JsonObject
            {
                ["mode"] = mode,
                ["name"] = mode == 0 ? "Normal" : $"Alternate {mode}",
                ["primitive_count"] = kinds.Values.Sum(),
                ["kinds"] = new JsonObject(kinds.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)))
            });
        }
        var orphans = census.Where(pair => pair.Key >= count).Sum(pair => pair.Value.Values.Sum());
        return new JsonObject
        {
            ["name"] = component.GetState_LibReference(),
            ["display_mode_count"] = count,
            ["current_display_mode"] = (int)component.GetState_DisplayMode(),
            ["modes"] = modes,
            ["mode_independent_count"] = Children(component).Count(item => !OwnedByMode(item)),
            ["orphan_primitive_count"] = orphans
        };
    }

    /// <summary>Graphics per display mode, by object kind (kind counts survive save/reopen; handles do not).</summary>
    private static SortedDictionary<int, SortedDictionary<string, int>> Census(SCH.ISch_Component component)
    {
        var census = new SortedDictionary<int, SortedDictionary<string, int>>();
        foreach (var item in ModeGraphics(component))
        {
            int mode = item.GetState_OwnerPartDisplayMode();
            var kind = (AltiumEnum.NameOf((SCH.TObjectId)item.Internal_GetState_ObjectId()) ?? $"object_{item.Internal_GetState_ObjectId()}").TrimStart('e').ToLowerInvariant();
            if (!census.TryGetValue(mode, out var kinds))
                census[mode] = kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
            kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
        }
        return census;
    }

    private static bool SameCensus(SortedDictionary<int, SortedDictionary<string, int>> left, SortedDictionary<int, SortedDictionary<string, int>> right)
        => left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var other) && pair.Value.Count == other.Count && pair.Value.All(kind => other.TryGetValue(kind.Key, out var n) && n == kind.Value));

    private static IEnumerable<SCH.ISch_GraphicalObject> ModeGraphics(SCH.ISch_Component component)
        => Children(component).Where(OwnedByMode).OfType<SCH.ISch_GraphicalObject>();

    /// <summary>Designator, parameters and model links are shared by every mode (Altium shows them in each one).</summary>
    private static bool OwnedByMode(SCH.ISch_BasicContainer item)
        => item is SCH.ISch_GraphicalObject && AltiumEnum.NameOf((SCH.TObjectId)item.Internal_GetState_ObjectId()) is not ("eDesignator" or "eParameter" or "eImplementation" or "eImplementationMap" or "eImplementationsList" or "eMapDefiner" or "eParameterSet");

    private static List<SCH.ISch_BasicContainer> Children(SCH.ISch_Component component)
    {
        var values = new List<SCH.ISch_BasicContainer>();
        var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(component) ?? throw new ApiException(422, "SCH_COMPONENT_ITERATOR_UNAVAILABLE", component.GetState_LibReference() ?? "");
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
                values.Add(child);
        }
        finally { var owned = children; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return values;
    }

    private static SCH.ISch_Component[] Components(string path)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_LibHelper.SchLibIterator_Create(library) ?? throw new ApiException(422, "SCHLIB_ITERATOR_UNAVAILABLE", path);
        var values = new List<SCH.ISch_Component>();
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    values.Add((SCH.ISch_Component)item);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(library, ref owned); }
        return [.. values];
    }

    private static IServerDocument Open(IClient client, string path) => IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCHLIB", path) ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", path);
    private static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "SCHLIB_CLOSE_FAILED", path);
    }
    private static string RequireSchLib(JsonElement value)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(value, "path"));
        if (!File.Exists(path) || !path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHLIB_NOT_FOUND", path);
        return path;
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "INVALID_PARAMS", $"{name} is required.");
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
