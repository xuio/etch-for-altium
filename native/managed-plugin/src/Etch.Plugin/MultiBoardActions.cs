using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;
using SD = Rt_SystemDesign.Interfaces;

namespace Etch.Plugin;

internal static partial class MultiBoardActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.inspect params", "path", "artifact_path", "include_native_contract");
        var path = PathValue(parameters, "path", mustExist: true);
        MultiBoardPreflight.ForDocument("multiboard.inspect", path);
        // The inspected document (an MbsDoc or the PrjMbd itself) is this job's own open, not an unexpected one.
        AutomationModule.LeaseDocumentPaths([path]);
        var openBefore = new HashSet<string>(WorkActions.OpenDocumentPaths(client), StringComparer.OrdinalIgnoreCase);
        JsonObject? dependencies = null;
        try
        {
            var context = Open(client, path);
            var data = context.Module.GetDocumentDataByPath(path) ?? context.ServerDocument?.GetData() ?? throw new ApiException(422, "MULTIBOARD_DATA_UNAVAILABLE", path, new
            {
                module_type = context.Module.GetType().FullName,
                client_document_type = context.ClientDocument.GetType().FullName
            });
            var modules = Rows(data, "GetModuleCount", "GetModule", Module);
            var virtualModules = Rows(data, "GetVirtualModuleCount", "GetVirtualModule", Module);
            var connections = Rows(data, "GetConnectionCount", "GetConnection", Connection);
            var conflicts = Rows(data, "GetConflictCount", "GetConflict", Summary);
            var harnesses = Rows(data, "GetHarnessDefinitionCount", "GetHarnessDefinition", Summary);
            var drawingObjects = context.ServerDocument is null ? [] : (Call(context.ServerDocument, "GetAllDrawingObjects") as System.Collections.IEnumerable)?.Cast<object>().ToArray() ?? [];
            var drawingObjectTypes = drawingObjects.GroupBy(value => value.GetType().FullName ?? value.GetType().Name).Select(group => new { native_type = group.Key, count = group.Count() }).OrderBy(value => value.native_type).ToArray();
            var drawingSample = drawingObjects.FirstOrDefault(value => (value.GetType().FullName ?? value.GetType().Name).Contains("Module", StringComparison.OrdinalIgnoreCase)) ?? drawingObjects.FirstOrDefault();
            var drawingDocument = context.ServerDocument is null ? null : Call(context.ServerDocument, "GetCurrentDocument");
            var contract = JsonFields.Bool(parameters, "include_native_contract", false) ? Contract(data, modules.Length != 0, connections.Length != 0, drawingSample, drawingDocument, context.ClientDocument, context.ServerDocument) : null;
            var result = new
            {
                schema = "org.etch.multiboard-native",
                version = "1.0.0",
                connection_detail = ReOverlay.Current?.MultiBoard is null ? "omitted: physical connections and endpoints need the private overlay (public build)" : "full",
                path,
                sha256 = Hash(path),
                document = Summary(data),
                modules,
                virtual_modules = virtualModules,
                connections,
                conflicts,
                harness_definitions = harnesses,
                drawing_object_count = drawingObjects.Length,
                drawing_object_types = drawingObjectTypes,
                native_contract = contract,
                authority = "AD26 SystemDesigner server ISystemDesignServerModule/ISystemDesignServerDocument/ISdDocument typed native data model"
            };
            var node = JsonSerializer.SerializeToNode(result, JsonOptions.Default)!.AsObject();
            dependencies = CloseOpenedDependencies(client, path, openBefore);
            node["dependencies"] = dependencies;
            return InspectionArtifacts.Complete(parameters, node);
        }
        finally
        {
            // A failed read still closes what it opened; this cleanup never masks the read's own error.
            if (dependencies is null)
                try { CloseOpenedDependencies(client, path, openBefore); }
                catch (Exception) { }
        }
    }

    /// <summary>Opening an MbsDoc makes Altium open documents it depends on. Those the inspection opened (not open before,
    /// not the declared MbsDoc) are closed when unmodified; a modified one is leased to the job lifecycle (its
    /// opened-modified rule applies) instead of failing the read with UNEXPECTED_DOCUMENT_OPENED.</summary>
    private static JsonObject CloseOpenedDependencies(IClient client, string path, HashSet<string> openBefore)
    {
        var closed = new JsonArray();
        var leased = new List<string>();
        foreach (var opened in WorkActions.OpenDocumentPaths(client).Where(value => !openBefore.Contains(value) && !value.Equals(path, StringComparison.OrdinalIgnoreCase)))
        {
            if (IClientHelper.GetDocumentByPath(client, opened) is { } document && !document.GetModified())
            {
                try
                {
                    Close(client, opened);
                    closed.Add(opened);
                    continue;
                }
                catch (Exception) { }
            }
            leased.Add(opened);
        }
        string? leaseError = null;
        if (leased.Count > 0)
            try { AutomationModule.LeaseDocumentPaths([.. leased]); }
            catch (Exception error) { leaseError = error.Message; }
        return new JsonObject { ["closed"] = closed, ["leased"] = new JsonArray(leased.Select(value => (JsonNode?)value).ToArray()), ["lease_error"] = leaseError };
    }

    /// <summary>Save an open MbsDoc (e.g. after a native ECO) through its document-owned native file-save and close it.</summary>
    internal static void SaveInPlace(IClient client, string path)
    {
        var context = Open(client, path);
        if (context.ServerDocument is null)
            throw new ApiException(422, "MULTIBOARD_SERVER_DOCUMENT_UNAVAILABLE", path);
        System.Windows.Forms.Application.DoEvents();
        var model = UnwrapAdapter(CallRequired(context.ServerDocument, "GetCurrentDocument"));
        SetProperty(model, "IsModified", true);
        context.ClientDocument.SetModified(true);
        PcbPreSave.Clear(context.ClientDocument);
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(context.ClientDocument.DoSafeFileSave("")) || context.ClientDocument.GetModified())
            throw new ApiException(422, "MULTIBOARD_NATIVE_SAVE_REJECTED", "SystemDesigner document-owned FileSave rejected the MbsDoc.");
        Close(client, path);
    }

    internal static void CloseDocument(IClient client, string path) => Close(client, path);

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.apply params", "path", "template_path", "expected_sha256", "replace", "expected_module_count", "expected_connection_count");
        var path = PathValue(parameters, "path", mustExist: false);
        MultiBoardPreflight.ForDocument("multiboard.apply", path);
        // Without template_path Altium creates an empty MbsDoc itself (OpenNewDocument of the SdDoc kind).
        var template = parameters.TryGetProperty("template_path", out _) ? PathValue(parameters, "template_path", mustExist: true) : null;
        if ((template is not null && !template.EndsWith(".MbsDoc", StringComparison.OrdinalIgnoreCase)) || !path.EndsWith(".MbsDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "MBSDOC_REQUIRED", "multiboard.apply requires MbsDoc paths.");
        var existed = File.Exists(path);
        var expected = JsonFields.String(parameters, "expected_sha256");
        if (existed && string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", "Replacing an MbsDoc requires expected_sha256.");
        if (existed && !FileSha256.Matches(expected, Hash(path)))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual = Hash(path)
            });
        if (existed && !JsonFields.Bool(parameters, "replace", false))
            throw new ApiException(409, "MBSDOC_EXISTS", "Set replace=true with the exact hash to replace it.");
        var backup = existed ? path + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak" : null;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        if (backup is not null)
            { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        try
        {
            Close(client, path);
            object? creation = null;
            if (template is null)
            {
                if (File.Exists(path))
                    File.Delete(path);
                creation = NativeNewDocument.Create(client, path, "SystemDesigner");
            }
            else
            {
                File.Copy(template, path, true);
                var document = Open(client, path).ClientDocument;
                document.SetModified(true);
                PcbPreSave.Clear(document);
                { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            Close(client, path);
            var readback = JsonSerializer.SerializeToElement(Inspect(client, JsonSerializer.SerializeToElement(new
            {
                path
            }, JsonOptions.Default)), JsonOptions.Default);
            var moduleCount = readback.GetProperty("modules").GetArrayLength() + readback.GetProperty("virtual_modules").GetArrayLength();
            var connectionCount = readback.GetProperty("connections").GetArrayLength();
            CheckCount(parameters, "expected_module_count", moduleCount);
            CheckCount(parameters, "expected_connection_count", connectionCount);
            return new
            {
                status = "applied",
                path,
                template_path = template,
                creation,
                backup,
                output_sha256 = Hash(path),
                module_count = moduleCount,
                connection_count = connectionCount,
                readback,
                authority = template is null
                    ? "IClient.OpenNewDocument (SdDoc kind, no template) and native save-as, close/reopen and typed logical-model readback"
                    : "native MbsDoc template materialization followed by AD26 SystemDesigner save, close/reopen and typed logical-model readback"
            };
        }
        catch (Exception error)
        {
            try
            {
                Close(client, path);
                if (backup is not null)
                    File.Copy(backup, path, true);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception rollback) { throw new ApiException(500, "MULTIBOARD_ROLLBACK_FAILED", "MbsDoc apply and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); }
            throw error is ApiException ? error : new ApiException(422, "MULTIBOARD_APPLY_ROLLED_BACK", "MbsDoc apply failed; prior state restored.", new
            {
                error = error.Message,
                backup
            });
        }
    }

    private static (SD.ISystemDesignServerModule Module, SD.ISystemDesignServerDocument? ServerDocument, IServerDocument ClientDocument) Open(IClient client, string path)
    {
        client.StartServer("SystemDesigner");
        var serverModule = IClientHelper.GetServerModuleByName(client, "SystemDesigner") ?? throw new ApiException(503, "SYSTEM_DESIGNER_UNAVAILABLE", "AD26 SystemDesigner server did not start.");
        var module = serverModule as SD.ISystemDesignServerModule ?? throw new ApiException(503, "SYSTEM_DESIGNER_INTERFACE_UNAVAILABLE", serverModule.GetType().FullName ?? serverModule.GetType().Name);
        // Installed AD26 registration declares EditorWindowKind Name='SdDoc'.
        // 'SystemDesigner' is the server/editor class, not the document kind;
        // passing it to OpenDocument makes Altium misclassify MbsDoc as a project.
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SdDoc", path);
        if (document is null)
            throw new ApiException(422, "MBSDOC_OPEN_FAILED", path);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        System.Windows.Forms.Application.DoEvents();
        SD.ISystemDesignServerDocument? native = null;
        for (var attempt = 0; attempt < 20 && native is null; attempt++)
        {
            native = module.GetDocumentByPath(path);
            if (native is null)
            {
                Thread.Sleep(50);
                System.Windows.Forms.Application.DoEvents();
            }
        }
        return (module, native, document);
    }
    private static object Module(object value) => new { designator = Text(value, "GetDesignator"), title = Text(value, "GetTitle"), source = Text(value, "GetSource"), source_guid = Text(value, "GetSourceGUID"), board_file = Text(value, "GetBoardFileName"), is_system = Boolean(value, "GetIsSystem"), entry_count = Count(value, "GetEntryCount"), entries = ModuleEntries(value), component_count = Count(value, "GetComponentCount"), summary = Summary(value) };
    private static object Connection(object value)
    {
        Call(value, "InitializeTemporaryComponents");
        var endpoints = ConnectionEndpoints(value);
        var physicalConnections = ConnectionPhysicals(value);
        return new
        {
            designator = Text(value, "GetDesignator"),
            source = Text(value, "GetSource"),
            connection_type = Text(value, "GetConnectionType"),
            entry_count = endpoints.Length,
            adapter_entry_count = FirstCount(value, "GetEntryCount", "GetConnectionEntryCount", "GetNumberOfConnections"),
            endpoints,
            entry_ends = ConnectionEnds(value),
            physical_connections = physicalConnections,
            component_count = FirstCount(value, "GetComponentCount"),
            internal_connection_count = FirstCount(value, "GetInternalConnectionCount"),
            physical_connection_count = FirstCount(value, "GetPhysicalConnectionCount"),
            summary = Summary(value)
        };
    }
    /// <summary>A module's entries through the typed model (ISdModule.GetEntry): id, designator, system flag.</summary>
    private static object[] ModuleEntries(object value) => Enumerable.Range(0, Count(value, "GetEntryCount"))
        .Select(index => Call(value, "GetEntry", index)).Where(entry => entry is not null)
        .Select(entry => (object)new { id = Text(entry!, "GetId"), designator = Text(entry!, "GetDesignator"), is_system = Boolean(entry!, "GetIsSystem") }).ToArray();

    /// <summary>A connection's ends through the typed model (ISdConnection.GetEntry): the connection entry and the module entry it is mated to.</summary>
    private static object[] ConnectionEnds(object value) => Enumerable.Range(0, Count(value, "GetEntryCount"))
        .Select(index => Call(value, "GetEntry", index)).Where(entry => entry is not null)
        .Select(entry =>
        {
            var mated = Call(entry!, "GetMatedEntry");
            return (object)new { id = Text(entry!, "GetId"), designator = Text(entry!, "GetDesignator"), mated_id = mated is null ? null : Text(mated, "GetId"), mated_designator = mated is null ? null : Text(mated, "GetDesignator") };
        }).ToArray();
    private static object[] ConnectionPhysicals(object value)
    {
        if (ReOverlay.Current?.MultiBoard is null)
            return [];   // public build: no internal model access; Inspect reports connection_detail = "omitted"
        var core = UnwrapAdapter(value);
        if (Property(core, "EntriesConnections") is not System.Collections.IEnumerable connections)
            return [];
        var rows = new List<object>();
        foreach (var link in connections.Cast<object>())
        {
            var left = Property(link, "Entry1");
            var right = Property(link, "Entry2");
            if (Property(link, "PhysicalConnections") is not System.Collections.IEnumerable physicals)
                continue;
            foreach (var physical in physicals.Cast<object>())
            {
                var pair = Property(physical, "PinPair");
                rows.Add(new
                {
                    designator = Property(physical, "Designator")?.ToString(),
                    entry_1 = EntryIdentity(left),
                    entry_2 = EntryIdentity(right),
                    defined_name = pair is null ? null : Property(pair, "DefinedName")?.ToString(),
                    pin_1 = pair is null ? null : PinIdentity(Property(pair, "Pin1")),
                    pin_2 = pair is null ? null : PinIdentity(Property(pair, "Pin2")),
                    native_type = physical.GetType().FullName
                });
            }
        }
        return rows.ToArray();
    }
    private static object? EntryIdentity(object? value) => value is null ? null : new
    {
        id = Property(value, "Id"),
        designator = Property(value, "Designator")?.ToString(),
        entry_number = Property(value, "EntryNumber")?.ToString(),
        native_type = value.GetType().FullName
    };
    private static object? PinIdentity(object? value) => value is null ? null : new
    {
        id = Property(value, "Id"),
        designator = Property(value, "Designator")?.ToString(),
        name = Property(value, "Name")?.ToString(),
        number = (Property(value, "PinNumber") ?? Property(value, "Number") ?? Property(value, "EntryNumber"))?.ToString(),
        native_type = value.GetType().FullName,
        summary = Summary(value)
    };
    [AltiumSurface("*", "Entry1"), AltiumSurface("*", "Entry2")]
    private static object[] ConnectionEndpoints(object value)
    {
        if (ReOverlay.Current?.MultiBoard is null)
            return [];   // public build: no internal model access; Inspect reports connection_detail = "omitted"
        var core = UnwrapAdapter(value);
        if (Property(core, "EntriesConnections") is not System.Collections.IEnumerable connections)
            return [];
        var endpoints = new Dictionary<int, object>();
        foreach (var connection in connections.Cast<object>())
            foreach (var name in new[] { "Entry1", "Entry2" })
                if (Property(connection, name) is object entry && Property(entry, "Id") is int id)
                    endpoints[id] = new
                    {
                        id,
                        designator = Property(entry, "Designator")?.ToString(),
                        entry_number = Property(entry, "EntryNumber")?.ToString(),
                        native_type = entry.GetType().FullName
                    };
        return endpoints.OrderBy(item => item.Key).Select(item => item.Value).ToArray();
    }
    [AltiumSurface("*", "GetUniqueId"), AltiumSurface("*", "GetDocumentId"), AltiumSurface("*", "GetDocumentPath"), AltiumSurface("*", "GetDesignator"), AltiumSurface("*", "GetTitle"), AltiumSurface("*", "GetSource"), AltiumSurface("*", "GetSourceGUID"), AltiumSurface("*", "GetBoardFileName"), AltiumSurface("*", "GetIsSystem"), AltiumSurface("*", "GetEntryType"), AltiumSurface("*", "GetConnectionType"), AltiumSurface("*", "GetNumberOfPins"), AltiumSurface("*", "GetEntryNumber"), AltiumSurface("*", "GetTerminationType")]
    private static object Summary(object value)
    {
        var names = new[] { "GetUniqueId", "GetDocumentId", "GetDocumentPath", "GetDesignator", "GetTitle", "GetSource", "GetSourceGUID", "GetBoardFileName", "GetIsSystem", "GetEntryType", "GetConnectionType", "GetNumberOfPins", "GetEntryNumber", "GetTerminationType" };
        var result = new Dictionary<string, object?>();
        foreach (var name in names)
        {
            var method = value.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (method is null)
                continue;
            try
            {
                var item = method.Invoke(value, null);
                if (item is null || item is string || item.GetType().IsPrimitive || item.GetType().IsEnum)
                    result[Snake(name[3..])] = item?.ToString();
            }
            catch { }
        }
        result["native_type"] = value.GetType().FullName;
        return result;
    }
    private static object[] Rows(object value, string countName, string itemName, Func<object, object> convert)
    {
        var count = Count(value, countName);
        var result = new List<object>();
        for (var index = 0; index < count; index++)
        {
            var item = Call(value, itemName, index);
            if (item is not null)
                result.Add(convert(item));
        }
        return [.. result];
    }
    private static int Count(object value, string name)
    {
        var item = Call(value, name);
        return item is null ? 0 : Convert.ToInt32(item);
    }
    [AltiumSurface("*", "GetEntryCount"), AltiumSurface("*", "GetConnectionEntryCount"), AltiumSurface("*", "GetNumberOfConnections"), AltiumSurface("*", "GetComponentCount"), AltiumSurface("*", "GetInternalConnectionCount"), AltiumSurface("*", "GetPhysicalConnectionCount")]
    private static int FirstCount(object value, params string[] names)
    {
        foreach (var name in names)
            if (value.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null) is not null)
                return Count(value, name);
        return 0;
    }
    private static string? Text(object value, string name) => Call(value, name)?.ToString(); private static bool? Boolean(object value, string name) => Call(value, name) is bool item ? item : null;
    private static object? Call(object value, string name, params object[] args) => ResolveMethod(value, name, args)?.Invoke(value, args);
    private static object CallRequired(object value, string name, params object[] args)
    {
        var method = ResolveMethod(value, name, args) ?? throw new ApiException(422, "MULTIBOARD_METHOD_UNAVAILABLE", name, new
        {
            type = value.GetType().FullName,
            argument_types = args.Select(item => item?.GetType().FullName).ToArray()
        });
        try
        {
            return method.Invoke(value, args) ?? VoidResult.Instance;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null) { throw new ApiException(422, "MULTIBOARD_NATIVE_CALL_FAILED", $"{name}: {error.InnerException.Message}", new { type = value.GetType().FullName, method = name, inner_type = error.InnerException.GetType().FullName, inner = error.InnerException.Message }); }
    }
    private static MethodInfo? ResolveMethod(object value, string name, object[] args) => value.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public).Where(item => item.Name == name && item.GetParameters().Length == args.Length).FirstOrDefault(item => item.GetParameters().Select((parameter, index) => args[index] is null ? !parameter.ParameterType.IsValueType || Nullable.GetUnderlyingType(parameter.ParameterType) is not null : parameter.ParameterType.IsInstanceOfType(args[index])).All(match => match));
    private static object? Find(object value, string countName, string itemName, Func<object, bool> predicate)
    {
        var count = Count(value, countName);
        for (var index = 0; index < count; index++)
        {
            var item = Call(value, itemName, index);
            if (item is not null && predicate(item))
                return item;
        }
        return null;
    }
    private static void Translate(object drawing, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            throw new ApiException(400, "INVALID_OFFSET", "offsets must be finite.");
        if (Property(drawing, "Rect") is System.Windows.Rect rect)
            SetProperty(drawing, "Rect", new System.Windows.Rect(rect.X + x, rect.Y + y, rect.Width, rect.Height));
        else if (Property(drawing, "PathPoints") is Array points)
            foreach (var point in points)
                if (point is not null && Property(point, "Position") is System.Windows.Point position)
                    SetProperty(point, "Position", new System.Windows.Point(position.X + x, position.Y + y));
    }
    private static bool Contains(HashSet<object> set, object? value) => value is not null && set.Contains(value);
    private static IEnumerable<object> Items(object? container) => container switch
    {
        null => [],
        System.Collections.IEnumerable items and not string => items.Cast<object>(),
        _ => (Property(container, "Items") as System.Collections.IEnumerable)?.Cast<object>() ?? []
    };
    private static JsonElement[] Objects(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var array))
            return [];
        if (array.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be an object array.");
        var result = new List<JsonElement>();
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name}[{index}] must be an object.");
            result.Add(item);
            index++;
        }
        return [.. result];
    }
    private static string[] Strings(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var array))
            return [];
        if (array.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be a string array.");
        return array.EnumerateArray().Select((item, index) => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name}[{index}] must be a non-empty string.")).ToArray();
    }
    private static string RequiredText(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be a non-empty string.");
        return value.GetString()!;
    }
    private static string RequiredField(JsonElement value, string name) => value.TryGetProperty(name, out var item) ? RequiredText(item, name) : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static void Verify(object data, JsonElement[] modulePlans, JsonElement[] connectionPlans, string code)
    {
        foreach (var plan in modulePlans)
        {
            var match = RequiredField(plan, "match_designator");
            var expectedDesignator = plan.TryGetProperty("designator", out var designator) ? RequiredText(designator, "designator") : match;
            var adapter = Find(data, "GetModuleCount", "GetModule", value => string.Equals(Text(value, "GetDesignator"), expectedDesignator, StringComparison.Ordinal)) ?? throw new ApiException(422, code, $"module {expectedDesignator} does not match native state.", new
            {
                actual = Rows(data, "GetModuleCount", "GetModule", value => Text(value, "GetDesignator") ?? string.Empty)
            });
            CheckText(plan, "title", Text(adapter, "GetTitle"), code);
            CheckText(plan, "source_project", Text(adapter, "GetSource"), code);
            CheckText(plan, "board_file", Text(adapter, "GetBoardFileName"), code);
            if (JsonFields.Bool(plan, "clear_entries", false) && Convert.ToInt32(Call(adapter, "GetEntryCount") ?? 0) != 0)
                throw new ApiException(422, code, $"module {expectedDesignator} still has entries.");
        }
        foreach (var plan in connectionPlans)
        {
            var match = RequiredField(plan, "match_designator");
            var expected = plan.TryGetProperty("designator", out var designator) ? RequiredText(designator, "designator") : match;
            if (Find(data, "GetConnectionCount", "GetConnection", value => string.Equals(Text(value, "GetDesignator"), expected, StringComparison.Ordinal)) is null)
                throw new ApiException(422, code, $"connection {expected} does not match native state.");
        }
    }
    private static void CheckText(JsonElement plan, string name, string? actual, string code)
    {
        if (plan.TryGetProperty(name, out var expected) && !string.Equals(RequiredText(expected, name), actual, StringComparison.Ordinal))
            throw new ApiException(422, code, $"{name} was not persisted.", new
            {
                expected = expected.GetString(),
                actual
            });
    }
    private sealed class VoidResult
    {
        internal static readonly VoidResult Instance = new(); private VoidResult()
        {
        }
    }
    private static string Snake(string value) => string.Concat(value.Select((c, index) => char.IsUpper(c) && index > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
    private static void CheckCount(JsonElement p, string name, int actual)
    {
        if (p.TryGetProperty(name, out var value) && value.TryGetInt32(out var expected) && expected != actual)
            throw new ApiException(422, "MULTIBOARD_READBACK_MISMATCH", name, new
            {
                expected,
                actual
            });
    }
    private static string PathValue(JsonElement p, string name, bool mustExist)
    {
        var value = JsonFields.String(p, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
        var path = ServerConfig.Load().RequireAllowedPath(value);
        if (mustExist && !File.Exists(path))
            throw new ApiException(404, "MBSDOC_NOT_FOUND", path);
        return path;
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            if (doc is null)
                return;
            ForegroundLease.CloseDocument(client, doc);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }

    /// <summary>Model property read: public members only, unless the overlay is present (then including non-public).</summary>
    private static object? Property(object value, string name) => ReOverlay.Current?.MultiBoard is { } re
        ? re.ReadProperty(value, name)
        : value.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)?.GetValue(value);

    private static void SetProperty(object value, string name, object setting) =>
        ReOverlay.Require(o => o.MultiBoard, "multiboard.model_write").WriteProperty(value, name, setting);

    private static object UnwrapAdapter(object value) => ReOverlay.Require(o => o.MultiBoard, "multiboard.adapter_unwrap").UnwrapAdapter(value);

    private static object Contract(object data, bool hasModule, bool hasConnection, object? drawingSample, object? drawingDocument, object clientDocument, object? serverDocument) =>
        ReOverlay.Require(o => o.MultiBoard, "multiboard.native_contract").NativeContract(data, hasModule, hasConnection, drawingSample, drawingDocument, clientDocument, serverDocument);
}

internal interface IMultiBoardRe
{
    object? ReadProperty(object value, string name);
    void WriteProperty(object value, string name, object setting);
    object UnwrapAdapter(object value);
    object NativeContract(object data, bool hasModule, bool hasConnection, object? drawingSample, object? drawingDocument, object clientDocument, object? serverDocument);
    /// <summary>Module and connection creation on the system sheet (multiboard.system.apply); null when the overlay has none.</summary>
    IMultiBoardSystemRe? SystemRoute => null;
}
