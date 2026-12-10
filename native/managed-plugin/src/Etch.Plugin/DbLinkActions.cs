using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// dblink.inspect: read-only view of a database link file (.DbLink) through the public SDK.
/// Route: open the .DbLink as a client document (kind "DatabaseLink") and use it as
/// RT_Workspace.IDatabaseLinkDocument (Altium.Edp.Interfaces); the document is closed again when this call opened
/// it. Reads the redacted connection string and, per table link, every field link (key/normal, database field,
/// parameter, add/remove/update modes, lookup value). The interface has no setter and no component count, so the
/// linked-component count is reported as unavailable. Hash before and after (DBLINK_MUTATED_FILE on change).
/// SVNDbLib and Workspace/vault libraries are refused with the dblib codes.
/// </summary>
internal static class DbLinkActions
{
    internal static object Inspect(JsonElement parameters)
    {
        JsonFields.Only(parameters, "dblink.inspect params", "path");
        var raw = parameters.TryGetProperty("path", out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
            ? item.GetString()!
            : throw new ApiException(400, "DBLINK_FILE_REQUIRED", "path is required");
        if (raw.Contains("://", StringComparison.Ordinal) || raw.StartsWith("a365:", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DBLIB_VAULT_REFUSED", "Workspace/vault database libraries need a sign-in; only local .DbLink files are read");
        if (raw.EndsWith(".SVNDbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DBLIB_SVN_REFUSED", "SVN database libraries need a repository checkout and credentials");
        if (!raw.EndsWith(".DbLink", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DBLINK_FILE_REQUIRED", raw);
        var path = ServerConfig.Load().RequireAllowedPath(raw);
        if (!File.Exists(path))
            throw new ApiException(404, "DBLINK_FILE_REQUIRED", path);
        var before = DbLibActions.Hash(path);
        var client = GlobalVars.Client;
        var openedHere = false;
        object result;
        try
        {
            if (client is null)
                throw new ApiException(422, "DBLINK_NOT_AVAILABLE", path);
            var existing = IClientHelper.GetDocumentByPath(client, path);
            var server = existing ?? IClientHelper.OpenDocument(client, "DatabaseLink", path);
            openedHere = existing is null && server is not null;
            if (server is not RT_Workspace.IDatabaseLinkDocument doc)
                throw new ApiException(422, "DBLINK_NOT_AVAILABLE", path);
            result = Read(doc, path);
        }
        finally
        {
            if (openedHere && client is not null)
                DbLibActions.CloseDocument(client, path);
        }
        var after = DbLibActions.Hash(path);
        if (after != before)
            throw new ApiException(500, "DBLINK_MUTATED_FILE", path);
        return new { status = "inspected", path, sha256 = before, sha256_after = after, route = "client_document", link = result,
            authority = "AD26 RT_Workspace.IDatabaseLinkDocument read calls (no setter, no install); SHA-256 equal before/after" };
    }

    private static object Read(RT_Workspace.IDatabaseLinkDocument doc, string path)
    {
        int tableCount;
        string connection;
        try
        {
            connection = doc.GetConnectionString() ?? "";
            tableCount = doc.TableLinkCount();
        }
        catch (Exception error) when (error is not ApiException)
        {
            throw new ApiException(422, "DBLINK_CONNECTION_FAILED", path + ": " + error.Message);
        }
        var tables = new List<object>();
        for (var t = 0; t < tableCount; t++)
        {
            var table = doc.TableLinks(t);
            if (table is null)
                continue;
            var fields = new List<object>();
            for (var f = 0; f < Math.Max(0, table.FieldLinkCount()); f++)
            {
                var link = table.FieldLinks(f);
                if (link is null)
                    continue;
                fields.Add(new
                {
                    field = link.GetFieldName(),
                    parameter = link.GetParameterName(),
                    kind = link.GetFieldType().ToString(),
                    data_type = link.GetDataType().ToString(),
                    add_mode = link.GetAddMode().ToString(),
                    remove_mode = link.GetRemoveMode().ToString(),
                    update_mode = link.GetUpdateMode().ToString(),
                    visible_on_add = link.GetVisibleOnAdd(),
                    lookup_value = link.GetLookupValue(),
                    is_default = link.IsDefault(),
                    is_system_parameter = link.IsSystemParameter()
                });
            }
            tables.Add(new { index = t, table = table.GetTableName(), field_link_count = fields.Count, fields });
        }
        return new
        {
            connection_string = DbLibActions.Redact(connection),
            table_link_count = tableCount,
            tables,
            linked_component_count = (int?)null,
            linked_component_count_note = "IDatabaseLinkDocument has no count call; links resolve per placed part (LookUpValues)"
        };
    }
}
