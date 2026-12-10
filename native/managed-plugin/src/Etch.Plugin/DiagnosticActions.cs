using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>Resolve native Messages callbacks to exact editor objects without replaying UI callbacks.</summary>
internal static class DiagnosticActions
{
    internal static object Resolve(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "diagnostic.resolve params", "message_index", "severity", "artifact_path");
        var snapshot = AltiumMessageCapture.Capture();
        var severity = JsonFields.String(parameters, "severity")?.ToLowerInvariant();
        IEnumerable<NativeMessage> selected = snapshot.Messages;
        if (parameters.TryGetProperty("message_index", out var indexField))
        {
            if (!indexField.TryGetInt32(out var index))
                throw new ApiException(400, "MESSAGE_INDEX_INVALID", "message_index must be an integer.");
            selected = selected.Where(value => value.Index == index);
        }
        if (severity is not null)
        {
            if (severity is not ("error" or "warning" or "info" or "unknown"))
                throw new ApiException(400, "MESSAGE_SEVERITY_INVALID", severity);
            selected = selected.Where(value => value.Severity == severity);
        }
        var rows = ResolveMany(client, selected.ToArray());
        return InspectionArtifacts.Complete(parameters, new
        {
            status = "succeeded",
            message_total = snapshot.TotalCount,
            resolved_count = rows.Count(value => value.resolution_status == "resolved"),
            ambiguous_count = rows.Count(value => value.resolution_status == "ambiguous"),
            unresolved_count = rows.Count(value => value.resolution_status == "unresolved"),
            diagnostics = rows,
            authority = "AD26 typed Messages callbacks resolved against live ISch/IPCB native object models; callback processes are not UI-replayed"
        });
    }

    internal static Resolution[] ResolveMany(IClient client, IReadOnlyList<NativeMessage> messages)
    {
        var schematicIndexes = new Dictionary<string, SchematicIndex>(StringComparer.OrdinalIgnoreCase);
        var rows = new Resolution[messages.Count];
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            var fields = message.ParsedCallbackParameters;
            var path = fields.GetValueOrDefault("FullDocumentPath");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                rows[index] = Result(message, path, [], "unresolved", "callback has no existing FullDocumentPath");
                continue;
            }
            path = ServerConfig.Load().RequireAllowedPath(path!);
        // Resolving a message opens its source document, which is not a *_path parameter: lease it or
        // reconciliation fails the job with UNEXPECTED_DOCUMENT_OPENED (live 26.12).
        AutomationModule.LeaseDocumentPaths([path]);
            var ids = CallbackUniqueIds(fields);
            if (path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) && ids.Count > 0)
            {
                if (!schematicIndexes.TryGetValue(path, out var nativeIndex))
                {
                    nativeIndex = BuildSchematicIndex(client, path);
                    schematicIndexes.Add(path, nativeIndex);
                }
                var candidates = nativeIndex.Lookup(ids);
                var status = candidates.Length switch
                {
                    0 => "unresolved",
                    1 => "resolved",
                    _ => "ambiguous"
                };
                rows[index] = Result(message, path, candidates, status, candidates.Length == 0 ? "no live native object matched callback identity" : null);
                continue;
            }
            rows[index] = ResolveOne(client, message);
        }
        return rows;
    }

    internal static Resolution ResolveOne(IClient client, NativeMessage message)
    {
        var fields = message.ParsedCallbackParameters;
        var path = fields.GetValueOrDefault("FullDocumentPath");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Result(message, path, [], "unresolved", "callback has no existing FullDocumentPath");
        path = ServerConfig.Load().RequireAllowedPath(path!);
        // Resolving a message opens its source document, which is not a *_path parameter: lease it or
        // reconciliation fails the job with UNEXPECTED_DOCUMENT_OPENED (live 26.12).
        AutomationModule.LeaseDocumentPaths([path]);
        var candidates = path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) ? Schematic(client, path, fields) : path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? Pcb(client, path, fields) : [];
        var status = candidates.Length switch
        {
            0 => "unresolved",
            1 => "resolved",
            _ => "ambiguous"
        };
        return Result(message, path, candidates, status, candidates.Length == 0 ? "no live native object matched callback identity" : null);
    }
    private static Candidate[] Schematic(IClient client, string path, IReadOnlyDictionary<string, string> fields)
    {
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        var document = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var ids = CallbackUniqueIds(fields);
        var primary = fields.GetValueOrDefault("PrimaryId");
        var secondary = fields.GetValueOrDefault("SecondaryId");
        var callbackKind = fields.GetValueOrDefault("ObjectKind") ?? "";
        var locX = ParseCoord(fields, "LocX");
        var locY = ParseCoord(fields, "LocY");
        var uniqueHits = new List<Candidate>();
        var fallback = new List<Candidate>();
        Walk(document, ids, primary, secondary, callbackKind, locX, locY, uniqueHits, fallback);
        var chosen = uniqueHits.Count > 0 ? uniqueHits : fallback;
        return chosen.DistinctBy(value => value.unique_id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static SchematicIndex BuildSchematicIndex(IClient client, string path)
    {
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        var document = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var result = new SchematicIndex();
        IndexWalk(document, result, null);
        return result;
    }

    private static void IndexWalk(SCH.ISch_BasicContainer container, SchematicIndex result, string? parentDesignator)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container);
        if (iterator is null)
            return;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                try
                {
                    var objectId = value.Internal_GetState_ObjectId();
                    var unique = value.GetState_UniqueId();
                    var childParent = parentDesignator;
                    Candidate candidate;
                    if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    {
                        var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator((SCH.ISch_Component)value)?.GetState_Text();
                        childParent = designator;
                        candidate = new(unique, ((SCH.TObjectId)objectId).ToString(), designator, null);
                    }
                    else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                    {
                        var pin = (SCH.ISch_Pin)value;
                        candidate = new(unique, ((SCH.TObjectId)objectId).ToString(), parentDesignator, pin.GetState_Designator());
                    }
                    else
                        candidate = Describe(value, objectId, null, null);
                    result.Add(candidate);
                    if (IsContainer(objectId))
                        IndexWalk(value, result, childParent);
                }
                catch (Exception)
                {
                    // Some native objects reject optional interfaces. The old
                    // resolver skipped the same object and continued walking.
                }
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned);
        }
    }

    private static void Walk(SCH.ISch_BasicContainer container, HashSet<string> ids, string? primary, string? secondary, string callbackKind, int? locX, int? locY, List<Candidate> uniqueHits, List<Candidate> fallback)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container);
        if (iterator is null)
            return;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                try
                {
                    Consider(value, ids, primary, secondary, callbackKind, locX, locY, uniqueHits, fallback);
                    if (IsContainer(value.Internal_GetState_ObjectId()))
                        Walk(value, ids, primary, secondary, callbackKind, locX, locY, uniqueHits, fallback);
                }
                catch (Exception)
                {
                    // COM QueryInterface throws "Interface not supported" instead of failing `is`.
                }
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned);
        }
    }

    private static void Consider(SCH.ISch_BasicContainer value, HashSet<string> ids, string? primary, string? secondary, string callbackKind, int? locX, int? locY, List<Candidate> uniqueHits, List<Candidate> fallback)
    {
        var objectId = value.Internal_GetState_ObjectId();
        var unique = value.GetState_UniqueId();
        if (!string.IsNullOrWhiteSpace(unique) && ids.Contains(unique))
        {
            uniqueHits.Add(Describe(value, objectId, primary, secondary));
            return;
        }
        if (ids.Count > 0)
            return;
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
        {
            var component = (SCH.ISch_Component)value;
            var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
            var pinCallback = callbackKind.Equals("Pin", StringComparison.OrdinalIgnoreCase);
            if (!pinCallback && designator.Equals(primary, StringComparison.OrdinalIgnoreCase))
                fallback.Add(new(unique, "component", designator, null));
            if (pinCallback && !string.IsNullOrWhiteSpace(secondary))
            {
                var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
                if (children is null)
                    return;
                try
                {
                    for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
                    {
                        if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                            continue;
                        var pin = (SCH.ISch_Pin)child;
                        if (pin.GetState_Designator() == secondary)
                            fallback.Add(new(pin.GetState_UniqueId(), "pin", designator, secondary));
                    }
                }
                finally { var owned = children; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
            }
            return;
        }
        if (NameMatches(value, objectId, callbackKind, primary) || LocationMatches(value, locX, locY))
            fallback.Add(Describe(value, objectId, primary, secondary));
    }

    private static bool NameMatches(SCH.ISch_BasicContainer value, int objectId, string callbackKind, string? primary)
    {
        if (string.IsNullOrWhiteSpace(primary))
            return false;
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePort") && KindIs(callbackKind, "Port"))
            return ((SCH.ISch_Port)value).GetState_Name().Equals(primary, StringComparison.OrdinalIgnoreCase);
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry") && KindIs(callbackKind, "Sheet Entry"))
            return NameOrSuffix(((SCH.ISch_SheetEntry)value).GetState_Name(), primary);
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessEntry") && KindIs(callbackKind, "Harness"))
            return ((SCH.ISch_HarnessEntry)value).GetState_Name().Equals(primary, StringComparison.OrdinalIgnoreCase);
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eNetLabel") && KindIs(callbackKind, "Net"))
            return value.GetState_Text().Equals(primary, StringComparison.OrdinalIgnoreCase);
        if ((objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetSymbol") || objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eReuseSheetSymbol")) && KindIs(callbackKind, "Sheet Symbol"))
            return SheetSymbolName((SCH.ISch_SheetSymbol)value).Equals(primary, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private static bool LocationMatches(SCH.ISch_BasicContainer value, int? locX, int? locY)
    {
        if (locX is null || locY is null || (locX == 0 && locY == 0))
            return false;
        try
        {
            var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)value);
            return location.X == locX && location.Y == locY;
        }
        catch (Exception) { return false; }
    }

    private static Candidate Describe(SCH.ISch_BasicContainer value, int objectId, string? primary, string? secondary)
    {
        var kind = ((SCH.TObjectId)objectId).ToString();
        string? designator = null;
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
            designator = SCH.ISch_ComponentHelper.GetState_SchDesignator((SCH.ISch_Component)value)?.GetState_Text();
        else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePort"))
            designator = ((SCH.ISch_Port)value).GetState_Name();
        else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"))
            designator = ((SCH.ISch_SheetEntry)value).GetState_Name();
        else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessEntry"))
            designator = ((SCH.ISch_HarnessEntry)value).GetState_Name();
        else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eNetLabel"))
            designator = value.GetState_Text();
        return new(value.GetState_UniqueId(), kind, designator ?? primary, secondary);
    }

    private static HashSet<string> CallbackUniqueIds(IReadOnlyDictionary<string, string> fields)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in fields)
        {
            if (string.IsNullOrWhiteSpace(pair.Value))
                continue;
            if (pair.Key.Contains("Unique", StringComparison.OrdinalIgnoreCase))
                ids.Add(pair.Value);
            if (pair.Key.Equals("SchHandle", StringComparison.OrdinalIgnoreCase))
            {
                var tail = HandleUniqueId(pair.Value);
                if (tail is not null)
                    ids.Add(tail);
            }
        }
        return ids;
    }

    internal static string? HandleUniqueId(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle))
            return null;
        var parts = handle.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : parts[^1];
    }

    private static int? ParseCoord(IReadOnlyDictionary<string, string> fields, string name)
    {
        if (!fields.TryGetValue(name, out var text) || string.IsNullOrWhiteSpace(text))
            return null;
        return int.TryParse(text, out var value) ? value : null;
    }

    private static bool KindIs(string callbackKind, string expected) => string.IsNullOrWhiteSpace(callbackKind) || callbackKind.Contains(expected, StringComparison.OrdinalIgnoreCase);
    private static bool NameOrSuffix(string name, string primary) => name.Equals(primary, StringComparison.OrdinalIgnoreCase) || primary.EndsWith("-" + name, StringComparison.OrdinalIgnoreCase);
    private static bool IsContainer(int objectId) => AltiumEnum.NameOf((SCH.TObjectId)objectId) is "eSchComponent" or "eSheetSymbol" or "eReuseSheetSymbol" or "eHarnessConnector" or "eParameterSet";

    private static string SheetSymbolName(SCH.ISch_SheetSymbol symbol)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(symbol);
        if (iterator is null)
            return "";
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetName"))
                    return child.GetState_Text();
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(symbol, ref owned); }
        return "";
    }
    private static Candidate[] Pcb(IClient client, string path, IReadOnlyDictionary<string, string> fields)
    {
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var ids = fields.Where(pair => pair.Key.Contains("Unique", StringComparison.OrdinalIgnoreCase) || pair.Key.Contains("Object", StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Value).ToHashSet(StringComparer.Ordinal);
        var primary = fields.GetValueOrDefault("PrimaryId");
        var result = new List<Candidate>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board)!;
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var id = value.GetState_UniqueId();
                var designator = AltiumCast.Pcb<PCB.IPCB_Component>(value, "eComponentObject") is { } component ? PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() : null;
                if (ids.Contains(id) || !string.IsNullOrWhiteSpace(primary) && string.Equals(designator, primary, StringComparison.OrdinalIgnoreCase))
                    result.Add(new(id, ((PCB.TObjectId)value.Internal_GetState_ObjectID()).ToString(), designator, null));
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result.ToArray();
    }
    private static Resolution Result(NativeMessage message, string? path, Candidate[] candidates, string status, string? reason) => new(Id(message), message.Index, message.Severity, message.MessageClass, message.Text, message.Source, path, message.CallbackProcess, message.ParsedCallbackParameters, status, reason, candidates);
    private static string Id(NativeMessage value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Signature))).ToLowerInvariant()[..24];
    internal sealed record Candidate(string unique_id, string object_kind, string? designator, string? pin);
    private sealed class SchematicIndex
    {
        private readonly Dictionary<string, List<Candidate>> byUniqueId = new(StringComparer.OrdinalIgnoreCase);
        internal void Add(Candidate candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate.unique_id))
                return;
            if (!byUniqueId.TryGetValue(candidate.unique_id, out var rows))
            {
                rows = [];
                byUniqueId.Add(candidate.unique_id, rows);
            }
            rows.Add(candidate);
        }
        internal Candidate[] Lookup(IEnumerable<string> ids) => ids
            .Where(byUniqueId.ContainsKey)
            .SelectMany(id => byUniqueId[id])
            .DistinctBy(value => value.unique_id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
    internal sealed record Resolution(string diagnostic_id, int message_index, string severity, string message_class, string text, string source, string? document_path, string callback_process, IReadOnlyDictionary<string, string> callback_parameters, string resolution_status, string? reason, Candidate[] candidates);
}
