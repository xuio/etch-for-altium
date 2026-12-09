using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Compiled-DM and SVG pin-terminal sources, plus proposal generators used only inside materialize-then-verify.</summary>
internal static partial class PinTerminalActions
{
    internal const int PinTerminalGridInternal = 1_000_000;

    internal static object HuntCompiled(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.pin.terminal.dm.hunt params", "project_path");
        var projectPath = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "project_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "project_path"));
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", projectPath, new
            {
                violation_count = project.DM_ViolationCount()
            });
        var pins = CompiledPins(project);
        var sheetSpace = pins.Count(value => value.SheetSpace);
        var pin1 = pins.FirstOrDefault(value => value.Designator.Equals("R1", StringComparison.OrdinalIgnoreCase) && value.Pin.Equals("1", StringComparison.OrdinalIgnoreCase));
        return new
        {
            status = "succeeded",
            schema = "org.etch.pin-terminal-dm-hunt",
            version = "1.0.0",
            project_path = projectPath,
            pin_count = pins.Count,
            sheet_space_getter_count = sheetSpace,
            found = sheetSpace > 0,
            hidden_net_name_used = false,
            pin1_r0201 = pin1 is null ? null : new
            {
                designator = pin1.Designator,
                pin = pin1.Pin,
                getter = pin1.Getter,
                x_internal = pin1.X,
                y_internal = pin1.Y,
                location_string = pin1.LocationString,
                sheet_space = pin1.SheetSpace,
                on_pin_terminal_grid = OnGrid(pin1.X, pin1.Y),
                equals_owner = pin1.EqualsOwner,
                equals_relative = pin1.EqualsRelative
            },
            pins = pins.Select(value => new
            {
                designator = value.Designator,
                pin = value.Pin,
                sheet = value.Sheet,
                getter = value.Getter,
                x_internal = value.X,
                y_internal = value.Y,
                x_nm = NativeUnits.CoordToNanometers(value.X),
                y_nm = NativeUnits.CoordToNanometers(value.Y),
                location_string = value.LocationString,
                object_kind = value.ObjectKind,
                sheet_space = value.SheetSpace,
                on_pin_terminal_grid = OnGrid(value.X, value.Y),
                equals_owner = value.EqualsOwner,
                equals_relative = value.EqualsRelative
            }).ToArray(),
            authority = "IProject.DM_Compile then IPart/INetItem.DM_LocationX/Y; raw compiler coordinates only; no owner+relative arithmetic; HiddenNetName never invoked"
        };
    }

    internal static object HuntSvg(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.pin.terminal.svg.hunt params", "project_path", "artifact_directory");
        var projectPath = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "project_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "project_path"));
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        var artifact = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "artifact_directory") ?? throw new ApiException(400, "FIELD_REQUIRED", "artifact_directory"));
        Directory.CreateDirectory(artifact);
        var sheets = new List<object>();
        var identified = 0;
        var drawnTotal = 0;
        var drawnUnidentified = 0;
        var unambiguous = true;
        foreach (var path in HuntPaths(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default)))
        {
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path)
                ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the hunt; the flag is never reset.
            var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.pin.terminal.svg.hunt", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
            {
                var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
                var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path)
                    ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
                var svgPath = Path.Combine(artifact, Path.GetFileNameWithoutExtension(path) + "-pin-svg-hunt.svg");
                var exported = RenderActions.TryExportSheetSvg(schematic, svgPath);
                var svg = exported && File.Exists(svgPath) ? File.ReadAllText(svgPath) : "";
                var pins = new List<object>();
                var sheetDrawn = 0;
                foreach (var component in Components(schematic))
                {
                    var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
                    var (currentPart, currentMode) = (component.GetState_CurrentPartID(), (int)component.GetState_DisplayMode());
                    foreach (var pin in Pins(component))
                    {
                        var unique = pin.GetState_UniqueId();
                        // SVGHUNT-GAP: hidden pins and pins of other parts / display modes are not painted, so they
                        // have no SVG group id; they count in pin_count but can never be identified.
                        var drawn = SchRegionMath.PinDrawn(pin.GetState_IsHidden(), pin.GetState_OwnerPartId(), currentPart, (int)pin.GetState_OwnerPartDisplayMode(), currentMode);
                        var hits = string.IsNullOrWhiteSpace(unique) || string.IsNullOrWhiteSpace(svg)
                            ? Array.Empty<Match>()
                            : Regex.Matches(svg, "id\\s*=\\s*\"" + Regex.Escape(unique) + "\"", RegexOptions.IgnoreCase).Cast<Match>().ToArray();
                        if (hits.Length == 1)
                            identified++;
                        if (hits.Length > 1)
                            unambiguous = false;
                        if (drawn)
                        {
                            sheetDrawn++;
                            if (hits.Length != 1)
                                drawnUnidentified++;
                        }
                        pins.Add(new
                        {
                            designator,
                            pin = pin.GetState_Designator(),
                            unique_id = unique,
                            drawn,
                            group_id_hits = hits.Length,
                            identifiable = hits.Length == 1,
                            painter_endpoints = hits.Length == 1 ? PainterEndpoints(svg, unique) : Array.Empty<object>()
                        });
                    }
                }
                var unchanged = guard.Verify();
                sheets.Add(new
                {
                    path,
                    read_only_unchanged = unchanged,
                    exported,
                    svg_path = exported ? svgPath : null,
                    pin_count = pins.Count,
                    drawn_pin_count = sheetDrawn,
                    pins
                });
                drawnTotal += sheetDrawn;
            }
        }
        return new
        {
            status = "succeeded",
            schema = "org.etch.pin-terminal-svg-hunt",
            version = "1.0.0",
            sheet_count = sheets.Count,
            // identified_pin_count: pins whose UniqueID is exactly one SVG group id. pin_count (per sheet) counts every
            // pin of every component, including hidden pins and pins of other parts / display modes, which the painter
            // does not draw; drawn_pin_count counts only painted pins. A painted pin that is not identified is a real miss.
            identified_pin_count = identified,
            drawn_pin_count = drawnTotal,
            drawn_unidentified_pin_count = drawnUnidentified,
            found = identified > 0 && unambiguous,
            unambiguous,
            tcoord_available = false,
            hidden_net_name_used = false,
            sheets,
            conclusion = identified == 0
                ? "Empty. Altium SVG group ids did not match placed pin UniqueIDs, so a pin cannot be identified unambiguously from the painter output."
                : unambiguous
                    ? "Pin UniqueIDs appear as SVG group ids. Painter endpoints are Altium-authored but stay in painter units; etch does not invert the sheet-page transform into TCoord."
                    : "Pin UniqueIDs appear more than once in the SVG; identification is ambiguous.",
            authority = RenderActions.SchSvgBackend + "; identification by UniqueID group id only; no TCoord derivation"
        };
    }

    internal static Terminal? ReadCompiled(string projectPath, string designator, string pinNumber)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        if (project.DM_NeedsCompile())
        {
            project.DM_ClearViolations();
            if (!WorkspaceActions.CompileLeased(project))
                return null;
        }
        var match = CompiledPins(project).FirstOrDefault(value =>
            value.Designator.Equals(designator, StringComparison.OrdinalIgnoreCase) &&
            value.Pin.Equals(pinNumber, StringComparison.OrdinalIgnoreCase) &&
            value.SheetSpace);
        return match is null ? null : new Terminal(match.X, match.Y, match.Getter, true);
    }

    internal static IReadOnlyList<(int X, int Y, string Name)> Proposals(SCH.ISch_Pin pin, SCH.ISch_Component owner)
    {
        // Location is owner-relative at placement and sheet-absolute after MoveToXY.
        // Read it now; never add owner to a post-move point (etch-d2-m6-ground-truth/after.json).
        var location = RelativeLocation(pin);
        var ownerLocation = OwnerLocation(owner);
        if (location is not { } body || !IsSheetAbsolute(body, ownerLocation))
            return [];
        var orientation = (int)pin.Internal_GetState_Orientation();
        var length = pin.GetState_PinLength();
        var along = Rotate(length, 0, orientation);
        return
        [
            (body.X + along.X, body.Y + along.Y, "proposal:free-end"),
            (body.X, body.Y, "proposal:location"),
            (body.X - along.X, body.Y - along.Y, "proposal:free-end-opposite")
        ];
    }

    internal static bool IsSheetAbsolute(DXP.Point location, DXP.Point owner)
    {
        var ownerMag = Math.Max(Math.Abs(owner.X), Math.Abs(owner.Y));
        var pointMag = Math.Max(Math.Abs(location.X), Math.Abs(location.Y));
        if (ownerMag <= 0)
            return pointMag >= PinTerminalGridInternal;
        return pointMag >= ownerMag / 3;
    }

    internal static bool OnGrid(int x, int y) =>
        PinTerminalGridInternal != 0 && x % PinTerminalGridInternal == 0 && y % PinTerminalGridInternal == 0;

    internal static object DiagnosePin(SCH.ISch_Pin pin, SCH.ISch_Component owner, Terminal? native)
    {
        var ownerLocation = OwnerLocation(owner);
        var location = RelativeLocation(pin);
        var proposals = Proposals(pin, owner);
        var freeEnd = proposals.FirstOrDefault(value => value.Name == "proposal:free-end");
        return new
        {
            designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(owner)?.GetState_Text(),
            pin = pin.GetState_Designator(),
            orientation = (int)pin.Internal_GetState_Orientation(),
            length_internal = pin.GetState_PinLength(),
            owner_location = PointJson(ownerLocation),
            location = PointJson(location),
            location_is_sheet_absolute = location is { } body && IsSheetAbsolute(body, ownerLocation),
            free_end = freeEnd.Name is null ? null : PointJson(new DXP.Point { X = freeEnd.X, Y = freeEnd.Y }),
            owner_on_grid = OnGrid(ownerLocation.X, ownerLocation.Y),
            native_on_grid = native is { } terminal && OnGrid(terminal.X, terminal.Y),
            proposals = proposals.Select(value => new
            {
                name = value.Name,
                x_internal = value.X,
                y_internal = value.Y,
                on_pin_terminal_grid = OnGrid(value.X, value.Y)
            }).ToArray()
        };
    }

    private sealed record CompiledPin(
        string Designator, string Pin, string Sheet, string Getter, int X, int Y,
        string? LocationString, string? ObjectKind, bool SheetSpace, bool EqualsOwner, bool EqualsRelative);

    private static List<CompiledPin> CompiledPins(IProject project)
    {
        var document = IProjectHelper.DM_DocumentFlattened(project)
            ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var owners = new Dictionary<string, (int X, int Y, int RelX, int RelY)>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<CompiledPin>();
        for (var index = 0; index < document.DM_PartCount(); index++)
        {
            if (document.Internal_DM_Parts(index) is not IPart part)
                continue;
            var designator = LastPart(part.DM_FullLogicalDesignator() ?? part.DM_FullPhysicalDesignator() ?? "");
            var ownerX = InvokeInt(part, "DM_LocationX") ?? 0;
            var ownerY = InvokeInt(part, "DM_LocationY") ?? 0;
            for (var pinIndex = 0; pinIndex < part.DM_PinCount(); pinIndex++)
            {
                if (PartPin(part, pinIndex) is not INetItem pin)
                    continue;
                var number = pin.DM_PinNumber() ?? pin.DM_PinName() ?? "";
                var x = pin.DM_LocationX();
                var y = pin.DM_LocationY();
                var sheetSpace = LooksCompiledSheetSpace(x, y, ownerX, ownerY);
                rows.Add(new CompiledPin(
                    designator,
                    number,
                    Path.GetFileNameWithoutExtension(pin.DM_SheetName() ?? pin.DM_OwnerDocumentName() ?? ""),
                    "INetItem.DM_LocationX/Y",
                    x,
                    y,
                    Safe(pin.DM_LocationString),
                    Safe(pin.DM_ObjectKindString),
                    sheetSpace,
                    x == ownerX && y == ownerY,
                    false));
                owners[$"{designator}:{number}"] = (ownerX, ownerY, 0, 0);
            }
        }
        return rows;
    }

    [AltiumSurface("*", "Internal_DM_Pins"), AltiumSurface("*", "DM_Pins")]
    private static INetItem? PartPin(IPart part, int index)
    {
        foreach (var name in new[] { "Internal_DM_Pins", "DM_Pins" })
        {
            var method = part.GetType().GetMethod(name, BindingFlags.Public | BindingFlags.Instance, [typeof(int)]);
            if (method is null)
                continue;
            try
            {
                return method.Invoke(part, [index]) as INetItem;
            }
            catch (Exception) { }
        }
        return null;
    }

    private static bool LooksCompiledSheetSpace(int x, int y, int ownerX, int ownerY)
    {
        if (x == 0 && y == 0)
            return false;
        var ownerMag = Math.Max(Math.Abs(ownerX), Math.Abs(ownerY));
        var pointMag = Math.Max(Math.Abs(x), Math.Abs(y));
        if (ownerMag > 0 && pointMag < ownerMag / 3)
            return false;
        return pointMag >= PinTerminalGridInternal;
    }

    private static (int X, int Y) Rotate(int x, int y, int orientation) => orientation switch
    {
        1 => (-y, x),
        2 => (-x, -y),
        3 => (y, -x),
        _ => (x, y)
    };

    private static object[] PainterEndpoints(string svg, string unique)
    {
        var match = Regex.Match(svg, "<g[^>]*id\\s*=\\s*\"" + Regex.Escape(unique) + "\"[^>]*>([\\s\\S]*?)</g>", RegexOptions.IgnoreCase);
        if (!match.Success)
            return [];
        return Regex.Matches(match.Groups[1].Value, "x1\\s*=\\s*\"([^\"]+)\"[^>]*y1\\s*=\\s*\"([^\"]+)\"[^>]*x2\\s*=\\s*\"([^\"]+)\"[^>]*y2\\s*=\\s*\"([^\"]+)\"")
            .Select(value => (object)new
            {
                x1 = value.Groups[1].Value,
                y1 = value.Groups[2].Value,
                x2 = value.Groups[3].Value,
                y2 = value.Groups[4].Value
            })
            .ToArray();
    }

    private static int? InvokeInt(object target, string name)
    {
        try
        {
            var method = target.GetType().GetMethod(name, BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
            return method?.Invoke(target, null) is int value ? value : null;
        }
        catch (Exception) { return null; }
    }

    private static string? Safe(Func<string> read)
    {
        try
        {
            return read();
        }
        catch (Exception) { return null; }
    }

    private static string LastPart(string value)
    {
        var text = value.Replace('\\', '/');
        var slash = text.LastIndexOf('/');
        if (slash >= 0)
            text = text[(slash + 1)..];
        var dot = text.LastIndexOf('.');
        return dot >= 0 ? text[(dot + 1)..] : text;
    }
}
