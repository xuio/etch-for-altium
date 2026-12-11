using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Live hunt and read of native sheet-space pin terminals. Uses the native absolute pin anchor plus its declared orientation/length when AD exposes no terminal getter; never computes owner+relative geometry and never touches HiddenNetName.</summary>
internal static partial class PinTerminalActions
{
    private static readonly Regex NameFilter = new("Location|Hotspot|HotSpot|Terminal|Connect|Point|Coord|Absolute|PinX|PinY", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SkipFilter = new("^(Set|Create|Add|Delete|Remove|Destroy|Process|Apply|Register|Unregister)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static object Hunt(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.pin.terminal.hunt params", "project_path", "path");
        var paths = HuntPaths(parameters);
        var sheets = new List<object>();
        var found = 0;
        foreach (var path in paths)
        {
            var sheet = HuntSheet(client, path);
            sheets.Add(sheet);
            found += sheet.sheet_space_getter_count;
        }
        return new
        {
            status = "succeeded",
            schema = "org.etch.pin-terminal-hunt",
            version = "1.0.0",
            sheet_count = sheets.Count,
            sheet_space_getter_count = found,
            found = found > 0,
            hidden_net_name_used = false,
            sheets,
            authority = "component child-iterator ISch_Pin reflection; native terminal getters or absolute anchor/orientation/length fallback; no owner+relative arithmetic; HiddenNetName never invoked"
        };
    }

    internal readonly record struct Terminal(int X, int Y, string Getter, bool SheetSpace);

    internal static (SCH.ISch_Component Component, SCH.ISch_Pin Pin)? Find(SCH.ISch_Document schematic, string designator, string pinNumber)
    {
        foreach (var component in Components(schematic))
        {
            var name = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
            if (!name.Equals(designator, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var pin in Pins(component))
            {
                if (pin.GetState_Designator().Equals(pinNumber, StringComparison.OrdinalIgnoreCase) ||
                    pin.GetState_Name().Equals(pinNumber, StringComparison.OrdinalIgnoreCase))
                    return (component, pin);
            }
        }
        return null;
    }

    internal static Terminal? ReadOnSheet(SCH.ISch_Document schematic, string designator, string pinNumber)
    {
        var found = Find(schematic, designator, pinNumber);
        if (found is not { } pin)
            return null;
        return Read(pin.Pin, pin.Component, DocumentPins(schematic));
    }

    internal static Terminal? Read(SCH.ISch_Pin pin, SCH.ISch_Component owner) => Read(pin, owner, null);

    internal static Terminal? Read(SCH.ISch_Pin pin, SCH.ISch_Component owner, Dictionary<string, SCH.ISch_Pin>? documentPins)
    {
        var ownerLocation = OwnerLocation(owner);
        var relative = RelativeLocation(pin);
        var getters = ReOverlay.Current?.Census?.PinGetters(pin, owner) ?? [];
        if (documentPins is not null && documentPins.TryGetValue(pin.GetState_UniqueId(), out var documentPin))
        {
            var documentLocation = RelativeLocation(documentPin);
            if (documentLocation is { } located && LooksSheetSpace(located, ownerLocation, relative))
                return new Terminal(located.X, located.Y, "ISch_Document.pin.GetState_Location", true);
        }
        foreach (var row in getters.Where(value => value.SheetSpace).OrderBy(value => Preferred(value.Name)))
        {
            if (row.Point is not { } point)
                continue;
            return new Terminal(point.X, point.Y, row.Name, true);
        }
        if (relative is { } baseline && LooksSheetSpace(baseline, ownerLocation, null))
        {
            var terminal = ElectricalEndpoint(pin, baseline);
            return new Terminal(terminal.X, terminal.Y, "native absolute pin anchor + orientation + length", true);
        }
        return null;
    }

    private static DXP.Point ElectricalEndpoint(SCH.ISch_Pin pin, DXP.Point anchor)
    {
        var length = pin.GetState_PinLength();
        return (int)pin.Internal_GetState_Orientation() switch
        {
            0 => new DXP.Point { X = checked(anchor.X + length), Y = anchor.Y },
            1 => new DXP.Point { X = anchor.X, Y = checked(anchor.Y + length) },
            2 => new DXP.Point { X = checked(anchor.X - length), Y = anchor.Y },
            3 => new DXP.Point { X = anchor.X, Y = checked(anchor.Y - length) },
            var value => throw new ApiException(422, "PIN_ORIENTATION_UNSUPPORTED", value.ToString())
        };
    }

    private static List<string> HuntPaths(JsonElement parameters)
    {
        var single = JsonFields.String(parameters, "path");
        if (!string.IsNullOrWhiteSpace(single))
        {
            var path = ServerConfig.Load().RequireAllowedPath(single);
            if (!File.Exists(path))
                throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
            return [path];
        }
        var projectPath = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "project_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "project_path"));
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        // The project's own document list (as schematic.refresh): sheets in subfolders (e.g. test-board Schematic\) are found,
        // stray SchDocs next to the project that it does not include are not.
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        var sheets = new List<string>();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var sheetPath = IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath();
            if (string.IsNullOrWhiteSpace(sheetPath) || !sheetPath.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                continue;
            sheetPath = ServerConfig.Load().RequireAllowedPath(sheetPath);
            if (!File.Exists(sheetPath))
                throw new ApiException(404, "SCHDOC_NOT_FOUND", sheetPath);
            sheets.Add(sheetPath);
        }
        sheets = sheets.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList();
        AutomationModule.LeaseDocumentPaths(sheets.ToArray());
        if (sheets.Count == 0)
            throw new ApiException(404, "SHEET_NOT_FOUND", projectPath);
        return sheets;
    }

    private static HuntSheetResult HuntSheet(IClient client, string path)
    {
        // Recorded open (BATCH-FIX11 F2): Altium may set the flag during or after the open; the lifecycle then closes it unsaved.
        var document = OpenedModifiedDocuments.Open(client, "SCH", path)
            ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the hunt; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.pin.terminal.hunt", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
                ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var documentPins = DocumentPins(schematic);
            var components = new List<object>();
            var sheetSpace = 0;
            foreach (var component in Components(schematic))
            {
                var ownerLocation = OwnerLocation(component);
                var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
                var pins = new List<object>();
                foreach (var pin in Pins(component))
                {
                    var relative = RelativeLocation(pin);
                    var getters = ReOverlay.Current?.Census?.PinGetters(pin, component) ?? [];
                    if (documentPins.TryGetValue(pin.GetState_UniqueId(), out var documentPin))
                    {
                        var documentLocation = RelativeLocation(documentPin);
                        getters.Add(new GetterRow(
                            "ISch_Document.pin.GetState_Location",
                            "Point",
                            documentLocation is { } located ? located.X + "," + located.Y : "null",
                            documentLocation,
                            documentLocation is { } point && LooksSheetSpace(point, ownerLocation, relative)));
                    }
                    var chosen = Read(pin, component, documentPins);
                    if (chosen is not null)
                        sheetSpace++;
                    pins.Add(new
                    {
                        designator = pin.GetState_Designator(),
                        name = pin.GetState_Name(),
                        unique_id = pin.GetState_UniqueId(),
                        orientation = (int)pin.Internal_GetState_Orientation(),
                        length_internal = pin.GetState_PinLength(),
                        relative_location = PointJson(relative),
                        owner_location = PointJson(ownerLocation),
                        getters = getters.Select(value => new
                        {
                            name = value.Name,
                            kind = value.Kind,
                            sheet_space = value.SheetSpace,
                            value = value.Display,
                            point = PointJson(value.Point)
                        }).ToArray(),
                        chosen_getter = chosen?.Getter,
                        chosen_point = chosen is { } terminal ? PointJson(new DXP.Point { X = terminal.X, Y = terminal.Y }) : null
                    });
                }
                components.Add(new
                {
                    designator,
                    unique_id = component.GetState_UniqueId(),
                    lib_reference = component.GetState_LibReference(),
                    location = PointJson(ownerLocation),
                    pin_count = pins.Count,
                    pins
                });
            }
            var unchanged = guard.Verify();
            return new HuntSheetResult(path, components, sheetSpace, unchanged);
        }
    }

    private readonly record struct HuntSheetResult(string path, List<object> components, int sheet_space_getter_count, JsonNode read_only_unchanged);

    internal readonly record struct GetterRow(string Name, string Kind, string Display, DXP.Point? Point, bool SheetSpace);

    private static bool Include(MethodInfo method)
    {
        if (method.IsSpecialName && !method.Name.StartsWith("get_", StringComparison.Ordinal))
            return false;
        if (SkipFilter.IsMatch(method.Name))
            return false;
        if (!NameFilter.IsMatch(method.Name))
            return false;
        if (method.ReturnType == typeof(void))
            return false;
        var parameters = method.GetParameters();
        if (parameters.Any(value => value.ParameterType.IsByRef))
            return false;
        if (method.IsStatic)
            return parameters.Length is 1 or 2;
        return parameters.Length <= 1;
    }

    private readonly record struct Invoked(string Kind, string Display, object? Payload);

    private static Invoked? TryInvoke(MethodInfo method, object? instance, SCH.ISch_Pin pin, SCH.ISch_Component owner)
    {
        try
        {
            object? value;
            if (method.IsStatic)
            {
                var parameters = method.GetParameters();
                var args = parameters.Select(parameter => Bind(parameter.ParameterType, pin, owner)).ToArray();
                if (args.Any(arg => arg is null) && parameters.Any(parameter => !parameter.ParameterType.IsValueType))
                {
                    if (args.Any(arg => arg is null))
                        return null;
                }
                value = method.Invoke(null, args);
            }
            else
            {
                if (instance is null)
                    return null;
                var parameters = method.GetParameters();
                if (parameters.Length == 0)
                    value = method.Invoke(instance, null);
                else
                {
                    var arg = Bind(parameters[0].ParameterType, pin, owner);
                    if (arg is null)
                        return null;
                    value = method.Invoke(instance, [arg]);
                }
            }
            return new Invoked(method.ReturnType.Name, Display(value), value);
        }
        catch (Exception error)
        {
            var inner = error.InnerException ?? error;
            return new Invoked("error", inner.GetType().Name + ": " + inner.Message, null);
        }
    }

    private static object? Bind(Type type, SCH.ISch_Pin pin, SCH.ISch_Component owner)
    {
        if (type.IsInstanceOfType(pin))
            return pin;
        if (type.IsInstanceOfType(owner))
            return owner;
        if (type.IsAssignableFrom(typeof(SCH.ISch_Pin)))
            return pin;
        if (type.IsAssignableFrom(typeof(SCH.ISch_Component)))
            return owner;
        if (type.IsAssignableFrom(typeof(SCH.ISch_GraphicalObject)))
            return (SCH.ISch_GraphicalObject)pin;
        return null;
    }

    private static DXP.Point? AsPoint(Invoked invoked)
    {
        if (invoked.Payload is DXP.Point point)
            return point;
        if (invoked.Payload is null)
            return null;
        var type = invoked.Payload.GetType();
        var x = ReadInt(type.GetProperty("X")?.GetValue(invoked.Payload) ?? type.GetField("X")?.GetValue(invoked.Payload)); // public-member-reflection
        var y = ReadInt(type.GetProperty("Y")?.GetValue(invoked.Payload) ?? type.GetField("Y")?.GetValue(invoked.Payload)); // public-member-reflection
        if (x is int left && y is int top)
            return new DXP.Point { X = left, Y = top };
        return null;
    }

    private static int? ReadInt(object? value) => value switch
    {
        null => null,
        int number => number,
        long number when number is >= int.MinValue and <= int.MaxValue => (int)number,
        _ => null
    };

    private static bool LooksSheetSpace(DXP.Point point, DXP.Point owner, DXP.Point? relative)
    {
        if (relative is { } baseline && point.X == baseline.X && point.Y == baseline.Y)
            return false;
        var ownerMag = Math.Max(Math.Abs(owner.X), Math.Abs(owner.Y));
        var pointMag = Math.Max(Math.Abs(point.X), Math.Abs(point.Y));
        return ownerMag > 0 && pointMag >= ownerMag / 3;
    }

    private static int Preferred(string name)
    {
        if (name.Contains("Hotspot", StringComparison.OrdinalIgnoreCase) || name.Contains("HotSpot", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (name.Contains("Terminal", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (name.Contains("Absolute", StringComparison.OrdinalIgnoreCase))
            return 2;
        if (name.Contains("Connect", StringComparison.OrdinalIgnoreCase))
            return 3;
        return 10;
    }

    private static DXP.Point OwnerLocation(SCH.ISch_Component owner) =>
        SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)owner);

    private static DXP.Point? RelativeLocation(SCH.ISch_Pin pin)
    {
        try
        {
            return SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)pin);
        }
        catch (Exception) { return null; }
    }

    private static object? PointJson(DXP.Point? point) => point is not { } value ? null : new
    {
        x_internal = value.X,
        y_internal = value.Y,
        x_nm = NativeUnits.CoordToNanometers(value.X),
        y_nm = NativeUnits.CoordToNanometers(value.Y)
    };

    private static string Display(object? value)
    {
        if (value is null)
            return "null";
        if (value is DXP.Point point)
            return point.X + "," + point.Y;
        if (value is string text)
            return text.Length > 120 ? text[..120] : text;
        if (value.GetType().IsPrimitive)
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? value.GetType().Name;
        return value.GetType().Name;
    }

    private static Dictionary<string, SCH.ISch_Pin> DocumentPins(SCH.ISch_Document schematic)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", schematic.GetState_UniqueId());
        var values = new Dictionary<string, SCH.ISch_Pin>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (item.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                    continue;
                var pin = (SCH.ISch_Pin)item;
                var unique = pin.GetState_UniqueId();
                if (!string.IsNullOrWhiteSpace(unique))
                    values[unique] = pin;
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
        }
        return values;
    }

    private static SCH.ISch_Component[] Components(SCH.ISch_Document schematic)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", schematic.GetState_UniqueId());
        var values = new List<SCH.ISch_Component>();
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    values.Add((SCH.ISch_Component)item);
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
        }
        return [.. values];
    }

    private static SCH.ISch_Pin[] Pins(SCH.ISch_Component component)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        if (iterator is null)
            return [];
        var values = new List<SCH.ISch_Pin>();
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                    values.Add((SCH.ISch_Pin)child);
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned);
        }
        return [.. values];
    }
}
