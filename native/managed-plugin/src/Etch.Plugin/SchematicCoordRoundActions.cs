using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Round schematic coordinates to a grid (Altium's Round Coordinates is a process command only; this is the
/// typed equivalent). The plan reads part, port, net label, junction and power object locations and wire vertices
/// through the typed SCH API, snaps them in <see cref="SchCoordRoundCore"/> and reports the conflicts (collapsed
/// segments, wire overlaps, new wire touches) that an apply must refuse. Read-only: hash before/after.</summary>
internal static class SchematicCoordRoundActions
{
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.coords.round.plan params", "path", "grid");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "INVALID_PARAMS", "path is required."));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        var before = Hash(path);
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        var wasModified = preexisting?.GetModified() ?? false;
        var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            long grid = parameters.TryGetProperty("grid", out _) ? JsonFields.Int(parameters, "grid") : schematic.GetState_SnapGridSize();
            if (grid <= 0)
                throw new ApiException(400, "ROUND_GRID_INVALID", "grid must be a positive internal SCH coordinate.");
            var ids = new Dictionary<int, string>
            {
                [(int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent")] = "component",
                [(int)AltiumEnum.Value<SCH.TObjectId>("ePort")] = "port",
                [(int)AltiumEnum.Value<SCH.TObjectId>("eNetLabel")] = "netlabel",
                [(int)AltiumEnum.Value<SCH.TObjectId>("eJunction")] = "junction",
                [(int)AltiumEnum.Value<SCH.TObjectId>("ePowerObject")] = "powerobject",
            };
            var wireId = (int)AltiumEnum.Value<SCH.TObjectId>("eWire");
            var points = new JsonArray();
            var wires = new JsonArray();
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            try
            {
                for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var objectId = item.Internal_GetState_ObjectId();
                    var handle = item.GetState_UniqueId() ?? "";
                    if (ids.TryGetValue(objectId, out var kind))
                    {
                        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)item);
                        points.Add(new JsonObject { ["kind"] = kind, ["id"] = handle, ["x"] = (long)at.X, ["y"] = (long)at.Y });
                    }
                    else if (objectId == wireId)
                    {
                        var wire = (SCH.ISch_Polygon)item;
                        var vertices = new JsonArray();
                        for (var index = 1; index <= wire.GetState_VerticesCount(); index++)
                        {
                            var vertex = SCH.ISch_PolygonHelper.GetState_Vertex(wire, index);
                            vertices.Add(new JsonArray((long)vertex.X, (long)vertex.Y));
                        }
                        wires.Add(new JsonObject { ["id"] = handle, ["vertices"] = vertices });
                    }
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
            var plan = SchCoordRoundCore.Plan(new JsonObject { ["grid"] = grid, ["points"] = points, ["wires"] = wires });
            plan["status"] = "planned";
            plan["path"] = path;
            plan["sha256"] = before;
            plan["grid_source"] = parameters.TryGetProperty("grid", out _) ? "param" : "document snap grid";
            plan["authority"] = "typed SCH location and wire vertex readback; component pins move with the part and are not snapped separately";
            return plan;
        }
        finally
        {
            if (preexisting is null)
                IClientHelper.CloseDocument(client, document);
            else
                preexisting.SetModified(wasModified);
            if (!Hash(path).Equals(before, StringComparison.Ordinal))
                throw new ApiException(500, "ROUND_PLAN_MUTATED_FILE", path);
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
