using System.Reflection;
using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Read-only matrix for the installed PCB pad/component ownership ABI.
/// It deliberately varies every acquisition, filter, transaction and board
/// handle route without coordinates, descriptors, fuzzy matching or writes.
/// </summary>
internal static partial class PadOwnershipProbeActions
{
    private static readonly string[] ComponentRoutes = ["refdes-helper", "component-filtered-iterator", "board-filter-all"];
    private static readonly string[] PadRoutes = ["component-group", "board-iterator"];
    private static readonly string[] FilterRoutes = ["all", "pad+multilayer", "pad+toplayer"];
    private static readonly bool[] ProcessRoutes = [false, true];
    private static readonly string[] BoardRoutes = ["opened-path", "current"];

    internal static object Probe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.pad_ownership.probe params", "pcb_path", "component_designator", "artifact_path");
        JsonFields.Require(parameters, "pcb_path", "component_designator");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var designator = Required(parameters, "component_designator");
        var before = Hash(path);
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var opened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var current = PCB.IPCB_ServerInterfaceHelper.GetCurrentPCBBoard(server);
        var cells = new JsonArray();
        var typedRouteRecovered = false;
        var cell = 0;
        foreach (var boardRoute in BoardRoutes)
            foreach (var process in ProcessRoutes)
                foreach (var componentRoute in ComponentRoutes)
                    foreach (var padRoute in PadRoutes)
                        foreach (var filterRoute in FilterRoutes)
                        {
                            var board = boardRoute == "opened-path" ? opened : current;
                            var row = new JsonObject { { "cell", cell++ }, { "board_handle", boardRoute }, { "preprocess_postprocess", process }, { "component_acquisition", componentRoute }, { "pad_acquisition", padRoute }, { "filter", filterRoute } };
                            if (board is null)
                            {
                                row["status"] = "board-unavailable";
                                cells.Add(row);
                                continue;
                            }
                            row["board_file_name"] = board.GetState_FileName() ?? "";
                            var preprocessed = false;
                            try
                            {
                                if (process)
                                {
                                    server.PreProcess();
                                    preprocessed = true;
                                }
                                var component = AcquireComponent(board, designator, componentRoute, out var componentCount, out var componentFilter);
                                row["component_candidate_count"] = componentCount;
                                row["component_filter_detail"] = componentFilter;
                                if (component is null)
                                {
                                    row["status"] = "component-unresolved";
                                    cells.Add(row);
                                    continue;
                                }
                                row["component_unique_id"] = component.GetState_UniqueId() ?? "";
                                row["component_source_unique_id"] = component.GetState_SourceUniqueId() ?? "";
                                row["component_union_index"] = component.GetState_UnionIndex();
                                var pads = AcquirePads(board, component, padRoute, filterRoute, out var filterDetail);
                                row["filter_detail"] = filterDetail;
                                row["pad_count"] = pads.Length;
                                var padRows = new JsonArray();
                                foreach (var pad in pads)
                                {
                                    var internalOwner = pad.Internal_GetState_Component();
                                    var owner = internalOwner as PCB.IPCB_Component;
                                    var byName = component.Internal_Getstate_PadByName(pad.GetState_Name() ?? "") as PCB.IPCB_Pad;
                                    var padId = pad.GetState_UniqueId() ?? "";
                                    var byNameId = byName?.GetState_UniqueId() ?? "";
                                    var sameByName = byName is not null && (ReferenceEquals(pad, byName) || (padId.Length > 0 && padId.Equals(byNameId, StringComparison.OrdinalIgnoreCase)));
                                    var sameOwner = owner is not null && (ReferenceEquals(owner, component) || ((owner.GetState_UniqueId() ?? "").Length > 0 && (owner.GetState_UniqueId() ?? "").Equals(component.GetState_UniqueId() ?? "", StringComparison.OrdinalIgnoreCase)));
                                    if (sameOwner || sameByName)
                                        typedRouteRecovered = true;
                                    padRows.Add(new JsonObject { { "pad_unique_id", padId }, { "pad_name", pad.GetState_Name() ?? "" }, { "layer", PCB.IPCB_PrimitiveHelper.GetState_Layer(pad).ToString() }, { "net", pad.GetState_Net()?.GetState_Name() ?? "" }, { "in_component", pad.GetState_InComponent() }, { "owner_part_id", pad.GetState_OwnerPart_ID() }, { "pad_union_index", pad.GetState_UnionIndex() }, { "internal_component_nonnull", owner is not null }, { "internal_component_matches_target", sameOwner }, { "internal_component_unique_id", owner?.GetState_UniqueId() ?? "" }, { "pad_by_name_nonnull", byName is not null }, { "pad_by_name_matches_identity", sameByName }, { "pad_by_name_unique_id", byNameId }, { "union_index_matches_target", pad.GetState_UnionIndex() == component.GetState_UnionIndex() } });
                                }
                                row["pads"] = padRows;
                                row["status"] = "observed";
                            }
                            catch (Exception error) { row["status"] = "probe-error"; row["error_type"] = error.GetType().FullName; row["error_message"] = error.Message; }
                            finally { if (preprocessed) try { server.PostProcess(); } catch (Exception error) { row["postprocess_error"] = error.Message; } }
                            cells.Add(row);
                        }
        var after = Hash(path);
        if (after != before)
            throw new ApiException(500, "PAD_OWNERSHIP_PROBE_MUTATED_PCBDOC", path, new
            {
                before,
                after
            });
        var fingerprint = UpgradeGateState.Fingerprint();
        var result = new JsonObject { { "schema", "org.etch.pad-ownership-probe" }, { "version", "1.0.0" }, { "status", typedRouteRecovered ? "typed-route-recovered" : "typed-route-dark" }, { "provider_fingerprint", fingerprint["content_hash"]?.DeepClone() }, { "pcb_sha256", "sha256:" + before }, { "component_designator", designator }, { "matrix", new JsonObject { { "cell_count", cells.Count }, { "component_acquisition", new JsonArray(ComponentRoutes.Select(value => (JsonNode?)value).ToArray()) }, { "pad_acquisition", new JsonArray(PadRoutes.Select(value => (JsonNode?)value).ToArray()) }, { "filters", new JsonArray(FilterRoutes.Select(value => (JsonNode?)value).ToArray()) }, { "preprocess_postprocess", new JsonArray(false, true) }, { "board_handles", new JsonArray(BoardRoutes.Select(value => (JsonNode?)value).ToArray()) } } }, { "cells", cells }, { "typed_owner_route_recovered", typedRouteRecovered }, { "excluded", new JsonArray("coordinates", "descriptor tokenization", "fuzzy matching", "file-based lookup side channels") }, { "source_unchanged", true }, { "authority", "installed in-process typed PCB SDK matrix; read-only and provider-fingerprint-bound" } };
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return InspectionArtifacts.Complete(parameters, result);
    }

    private static PCB.IPCB_Component? AcquireComponent(PCB.IPCB_Board board, string designator, string route, out int candidateCount, out JsonObject detail)
    {
        if (route == "refdes-helper")
        {
            var value = PCB.IPCB_BoardHelper.GetPcbComponentByRefDes(board, designator);
            candidateCount = value is null ? 0 : 1;
            detail = new JsonObject { { "object_filter", "helper-exact-refdes" } };
            return value;
        }
        var filtered = route == "component-filtered-iterator";
        var values = BoardObjects(board, filtered ? "component" : "all", out detail).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>().Where(value => (PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text() ?? "").Equals(designator, StringComparison.OrdinalIgnoreCase)).ToArray();
        candidateCount = values.Length;
        return values.Length == 1 ? values[0] : null;
    }

    private static PCB.IPCB_Pad[] AcquirePads(PCB.IPCB_Board board, PCB.IPCB_Component component, string route, string filter, out JsonObject detail)
    {
        var values = route == "component-group" ? GroupObjects(component, filter, out detail) : BoardObjects(board, filter, out detail);
        return values.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")).Cast<PCB.IPCB_Pad>().OrderBy(value => value.GetState_UniqueId() ?? "", StringComparer.Ordinal).ToArray();
    }

    private static PCB.IPCB_Primitive[] BoardObjects(PCB.IPCB_Board board, string filter, out JsonObject detail)
    {
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new InvalidOperationException("board iterator unavailable");
        try
        {
            detail = ApplyFilter(iterator, filter);
            var values = new List<PCB.IPCB_Primitive>();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                values.Add(value);
            return values.ToArray();
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
    }

    private static PCB.IPCB_Primitive[] GroupObjects(PCB.IPCB_Component component, string filter, out JsonObject detail)
    {
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new InvalidOperationException("component group iterator unavailable");
        try
        {
            detail = ApplyFilter(iterator, filter);
            var values = new List<PCB.IPCB_Primitive>();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                values.Add(value);
            return values.ToArray();
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
    }

    private static JsonObject ApplyFilter(object iterator, string filter)
    {
        if (filter == "all")
        {
            Invoke(iterator, "SetState_FilterAll", null);
            return new JsonObject { { "object_set", "all" }, { "layer_set", "all" }, { "applied", true } };
        }
        var objectName = filter == "component" ? nameof(PCB.TObjectId.eComponentObject) : nameof(PCB.TObjectId.ePadObject);
        var layerName = filter == "pad+toplayer" ? nameof(PCB.TV6_Layer.eV6_TopLayer) : nameof(PCB.TV6_Layer.eV6_MultiLayer);
        Invoke(iterator, "SetState_FilterAll", null);
        var objectResult = Invoke(iterator, "AddFilter_ObjectSet", AltiumEnum.Value<PCB.TObjectId>("ePadObject"), objectName);
        if (filter == "component")
            objectResult = Invoke(iterator, "AddFilter_ObjectSet", AltiumEnum.Value<PCB.TObjectId>("eComponentObject"), objectName);
        var layerResult = filter == "component" ? new JsonObject { { "requested", false } } : Invoke(iterator, "AddFilter_LayerSet", filter == "pad+toplayer" ? AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") : AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"), layerName);
        return new JsonObject { { "object_set", objectName }, { "layer_set", filter == "component" ? "all" : layerName }, { "object_filter", objectResult }, { "layer_filter", layerResult }, { "applied", objectResult["invoked"]?.GetValue<bool>() == true && (filter == "component" || layerResult["invoked"]?.GetValue<bool>() == true) } };
    }

    private static object ConvertValue(Type type, object value) => type.IsEnum ? Enum.ToObject(type, Convert.ToInt64(value)) : Convert.ChangeType(value, type);
    private static Exception Root(Exception value) => value is TargetInvocationException { InnerException: not null } target ? Root(target.InnerException!) : value;
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } text ? text : throw new ApiException(400, "FIELD_REQUIRED", name);

    /// <summary>Iterator filter call through the overlay; a public build reports the filter as not applied.</summary>
    private static JsonObject Invoke(object iterator, string name, object? requested, string? requestedName = null) =>
        (PublicRoutes.Use(PublicRoutes.IteratorFilters) ? PublicInvoke(iterator, name, requested, requestedName) : null)
        ?? ReOverlay.Current?.Census?.IteratorInvoke(iterator, name, requested, requestedName)
        ?? new JsonObject { { "method", name }, { "requested", requestedName }, { "applied", false }, { "reason", "re_overlay absent (public build)" } };

    /// <summary>The same three iterator filters through the typed SDK members (selected by
    /// <see cref="PublicRoutes.IteratorFilters"/>); null for any other name, which then takes the default route.</summary>
    internal static JsonObject? PublicInvoke(object iterator, string name, object? requested, string? requestedName = null)
    {
        if (iterator is not PCB.IPCB_AbstractIterator typed)
            return null;
        string method;
        try
        {
            switch (name)
            {
                case "SetState_FilterAll" when requested is null:
                    typed.SetState_FilterAll();
                    method = "PCB.IPCB_AbstractIterator.SetState_FilterAll";
                    break;
                case "AddFilter_ObjectSet" when requested is PCB.TObjectId id:
                    PCB.IPCB_AbstractIteratorHelper.AddFilter_ObjectSet(typed, new PCB.TObjectSet(new[] { id }));
                    method = "PCB.IPCB_AbstractIteratorHelper.AddFilter_ObjectSet(TObjectSet)";
                    break;
                case "AddFilter_LayerSet" when requested is PCB.TV6_Layer layer:
                    PCB.IPCB_AbstractIteratorHelper.AddFilter_LayerSet(typed, new PCB.TV6_LayerSet(new[] { layer }));
                    method = "PCB.IPCB_AbstractIteratorHelper.AddFilter_LayerSet(TV6_LayerSet)";
                    break;
                default:
                    return null;
            }
        }
        catch (Exception error) { return new JsonObject { { "invoked", false }, { "requested", requestedName }, { "error", Root(error).Message }, { "route", "typed" } }; }
        return new JsonObject { { "invoked", true }, { "method", method }, { "requested", requestedName }, { "route", "typed" } };
    }
}
