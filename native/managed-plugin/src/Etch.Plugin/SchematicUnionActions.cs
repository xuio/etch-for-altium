using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

// schematic.unions.inspect (gap S14). The public ISch object API exposes no union surface: no
// UnionIndex getter or setter and no union manager (those exist for IPCB_Primitive only). A
// schematic union is the serialized record field UnionIndex, which the public
// ISch_BasicContainer.ExportToParameters() returns. This action is read-only; create/break has no
// public write route and stays a recorded gap.
internal static class SchematicUnionActions
{
    internal const string Action = "schematic.unions.inspect";

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, $"{Action} params", "path", "artifact_path");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", $"{Action} requires string params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString() ?? "");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "UNSUPPORTED_SCHEMATIC_KIND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, Action, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
        var groups = new SortedDictionary<int, List<object>>();
        var total = 0;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                total++;
                var index = UnionIndex(value.ExportToParameters());
                if (index is not > 0)
                    continue;
                if (!groups.TryGetValue(index.Value, out var members))
                    groups[index.Value] = members = new List<object>();
                members.Add(new
                {
                    object_id = value.Internal_GetState_ObjectId(),
                    object_kind = AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()),
                    identifier = value.GetState_IdentifierString(),
                    description = value.GetState_DescriptionString(),
                    unique_id = value.GetState_UniqueId()
                });
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        var result = new
        {
            path,
            sha256 = Etch.ProviderData.FileSha256.Hex(path),
            document_modified_before_inspection = guard.InitiallyModified,
            primitive_count = total,
            union_count = groups.Count,
            unions = groups.Select(pair => new { union_index = pair.Key, member_count = pair.Value.Count, members = pair.Value }).ToArray(),
            write_route = "none: the public ISch object API has no union create/break surface",
            authority = "ISch_BasicContainer.ExportToParameters record field UnionIndex"
        };
        return InspectionArtifacts.Complete(parameters, guard.Seal(result));
    }

    // Record fields are |NAME=value pairs; names compare case-insensitively. Absent, empty or
    // non-numeric means the primitive is in no union.
    internal static int? UnionIndex(string? record)
    {
        if (string.IsNullOrEmpty(record))
            return null;
        foreach (var field in record.Split('|'))
        {
            var equals = field.IndexOf('=');
            if (equals <= 0 || !field[..equals].Trim().Equals("UnionIndex", StringComparison.OrdinalIgnoreCase))
                continue;
            return int.TryParse(field[(equals + 1)..].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        }
        return null;
    }
}
