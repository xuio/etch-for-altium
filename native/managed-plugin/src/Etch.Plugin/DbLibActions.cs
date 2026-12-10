using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// dblib.inspect: read-only view of a database library (.DbLib) through the public SDK.
/// Route 1: EDP.Utils.LoadIntegratedLibraryManager() + IIntegratedLibraryManagerHelper.GetAvailableDBLibDocAtPath.
/// Route 2 (fallback): open the .DbLib as a client document and use it as EDP.IDatabaseLibDocument; the
/// document is closed again when this call opened it. No global library install, no write; the file is hashed
/// before and after (DBLIB_MUTATED_FILE on change). SVNDbLib and Workspace/vault libraries are refused.
/// </summary>
internal static class DbLibActions
{
    private static readonly Regex Secret = new("(?i)\\b(password|pwd|user id|uid)\\s*=\\s*[^;]*", RegexOptions.Compiled);

    internal static object Inspect(JsonElement parameters)
    {
        JsonFields.Only(parameters, "dblib.inspect params", "path", "count_components");
        var raw = RequiredString(parameters, "path");
        if (raw.Contains("://", StringComparison.Ordinal) || raw.StartsWith("a365:", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DBLIB_VAULT_REFUSED", "Workspace/vault database libraries need a sign-in; only local .DbLib files are read");
        if (raw.EndsWith(".SVNDbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DBLIB_SVN_REFUSED", "SVN database libraries need a repository checkout and credentials");
        if (!raw.EndsWith(".DbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DBLIB_FILE_REQUIRED", raw);
        var path = ServerConfig.Load().RequireAllowedPath(raw);
        if (!File.Exists(path))
            throw new ApiException(404, "DBLIB_FILE_REQUIRED", path);
        var countComponents = !parameters.TryGetProperty("count_components", out var cc) || cc.ValueKind != JsonValueKind.False;
        var before = Hash(path);
        var client = GlobalVars.Client;
        var openedHere = false;
        string route;
        IDatabaseLibDocument? doc = null;
        object result;
        try
        {
            var manager = EDP.Utils.LoadIntegratedLibraryManager();
            if (manager is not null)
                doc = SCH.IIntegratedLibraryManagerHelper.GetAvailableDBLibDocAtPath(manager, path);
            route = "integrated_library_manager";
            if (doc is null && client is not null)
            {
                var existing = IClientHelper.GetDocumentByPath(client, path);
                var server = existing ?? IClientHelper.OpenDocument(client, "DatabaseLib", path);
                openedHere = existing is null && server is not null;
                doc = server as IDatabaseLibDocument;
                route = "client_document";
            }
            if (doc is null)
                throw new ApiException(422, "DBLIB_NOT_AVAILABLE", path);
            result = Read(doc, path, route, countComponents);
        }
        finally
        {
            if (openedHere && client is not null)
                CloseDocument(client, path);
        }
        var after = Hash(path);
        if (after != before)
            throw new ApiException(500, "DBLIB_MUTATED_FILE", path);
        return new { status = "inspected", path, sha256 = before, sha256_after = after, route, library = result,
            authority = "AD26 EDP.IDatabaseLibDocument read calls (no setter, no install); SHA-256 equal before/after" };
    }

    private static object Read(IDatabaseLibDocument doc, string path, string route, bool countComponents)
    {
        int tableCount;
        string connection;
        try
        {
            connection = doc.GetConnectionString() ?? "";
            tableCount = doc.GetTableCount();
        }
        catch (Exception error) when (error is not ApiException)
        {
            throw new ApiException(422, "DBLIB_CONNECTION_FAILED", path + ": " + error.Message);
        }
        var tables = new List<object>();
        for (var t = 0; t < tableCount; t++)
        {
            var fieldCount = doc.GetFieldCount(t);
            var fields = Enumerable.Range(0, Math.Max(0, fieldCount)).Select(f => new
            {
                field = doc.GetFieldNameAt(t, f),
                parameter = doc.GetParameterNameAt(t, f)
            }).ToList();
            var keys = Enumerable.Range(0, Math.Max(0, doc.GetKeyFieldCount(t))).Select(k => new
            {
                field = doc.GetKeyField(false, t, k),
                parameter = doc.GetKeyField(true, t, k)
            }).ToList();
            var orcad = false;
            var libRef = doc.GetLibraryRefFieldName(t, ref orcad);
            var models = new List<object>();
            foreach (var kind in new[] { "PCBLIB", "SIM", "PCB3DLIB", "SI" })
            {
                string modelPath = "", modelRef = "";
                var orcadModel = false;
                for (var m = 0; m < 16; m++)
                {
                    doc.GetModelFieldNamesAt(m, t, kind, ref modelPath, ref modelRef, ref orcadModel);
                    if (string.IsNullOrEmpty(modelPath) && string.IsNullOrEmpty(modelRef))
                        break;
                    models.Add(new { kind, index = m, path_field = modelPath, ref_field = modelRef });
                }
            }
            int? count = null;
            string? countError = null;
            if (countComponents)
            {
                var error = "";
                var command = doc.GetCommandString(t, "", "");
                count = doc.GetItemCount(command, ref error);
                if (!string.IsNullOrEmpty(error))
                {
                    countError = error;
                    count = null;
                }
            }
            tables.Add(new
            {
                index = t,
                name = doc.GetTableNameAt(t),
                enabled = doc.TableEnabled(t),
                key_fields = keys,
                library_ref_field = libRef,
                library_ref_orcad = orcad,
                library_path_field = doc.GetLibraryPathFieldName(t),
                model_fields = models,
                fields,
                component_count = count,
                component_count_error = countError
            });
        }
        return new
        {
            file = doc.GetFileName(),
            connection_string = Redact(connection),
            library_search_path = doc.GetLibrarySearchPath(),
            table_count = tableCount,
            tables
        };
    }

    internal static string Redact(string connection) => Secret.Replace(connection, m => m.Value[..(m.Value.IndexOf('=') + 1)] + "***");

    internal static void CloseDocument(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var d = IClientHelper.GetDocumentByPath(client, path);
            if (d is null)
                return;
            IClientHelper.CloseDocument(client, d);
            Thread.Sleep(50);
        }
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string RequiredString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
            ? item.GetString()!
            : throw new ApiException(400, "DBLIB_FILE_REQUIRED", name + " is required");
}
