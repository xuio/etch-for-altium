using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// dblib.create.apply: create a NEW local database library (.DbLib) through the public SDK and read it back through the
/// dblib.inspect code path. Route: IClient.OpenNewDocument(kind of *.DbLib) -> EDP.IDatabaseLibDocument
/// .SetConnectionString (ACE OLEDB 16.0 on an existing Access file, guarded by if_hash) -> mode export_from_intlib
/// only: InitialiseExportToDatabase / InitialiseExportFromIntLib / ExportNewRecordFromIntLib / FinaliseExportFromDatabase
/// -> IServerDocument.DoSafeChangeFileNameAndSave -> close -> dblib.inspect. New files only (DBLIB_CREATE_EXISTS);
/// the database is backed up first and restored byte-exact on any failure, the new .DbLib is removed again.
/// There is no public setter for the field->parameter mapping: Altium derives it from the database tables.
/// </summary>
internal static class DbLibCreateActions
{
    private const string Provider = "Provider=Microsoft.ACE.OLEDB.16.0;Data Source=";
    private const int MaxRecords = 200;

    internal static object Create(JsonElement parameters)
    {
        JsonFields.Only(parameters, "dblib.create.apply params", "out_dir", "name", "db_path", "if_hash", "mode", "table", "records");
        var mode = Text(parameters, "mode") ?? "connect_only";
        if (mode is not ("connect_only" or "export_from_intlib"))
            throw new ApiException(400, "DBLIB_CREATE_PARAMS", "mode must be connect_only or export_from_intlib");
        var name = Text(parameters, "name") ?? throw new ApiException(400, "DBLIB_CREATE_PARAMS", "name is required");
        if (!name.EndsWith(".DbLib", StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new ApiException(400, "DBLIB_CREATE_PARAMS", "name must be a bare file name ending in .DbLib");
        var config = ServerConfig.Load();
        var outDir = config.RequireAllowedPath(Text(parameters, "out_dir") ?? throw new ApiException(400, "DBLIB_CREATE_PARAMS", "out_dir is required"));
        var path = config.RequireAllowedPath(Path.Combine(outDir, name));
        var db = config.RequireAllowedPath(Text(parameters, "db_path") ?? throw new ApiException(400, "DBLIB_CREATE_PARAMS", "db_path is required"));
        if (!db.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase) && !db.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DBLIB_CREATE_PARAMS", "db_path must be an Access .mdb or .accdb file");
        var expected = (Text(parameters, "if_hash") ?? throw new ApiException(400, "DBLIB_CREATE_PARAMS", "if_hash (SHA-256 of db_path) is required")).ToLowerInvariant();
        string? table = null;
        var records = new List<string>();
        if (mode == "export_from_intlib")
        {
            table = Text(parameters, "table") ?? throw new ApiException(400, "DBLIB_CREATE_PARAMS", "table is required for export_from_intlib");
            records = Records(parameters);
        }
        else if (Has(parameters, "table") || Has(parameters, "records"))
            throw new ApiException(400, "DBLIB_CREATE_PARAMS", "table/records belong to mode export_from_intlib");
        if (File.Exists(path))
            throw new ApiException(409, "DBLIB_CREATE_EXISTS", path);
        if (!File.Exists(db))
            throw new ApiException(404, "DBLIB_CREATE_PARAMS", "db_path not found: " + db);
        var dbBefore = Hash(db);
        if (dbBefore != expected)
            throw new ApiException(409, "DBLIB_CREATE_HASH_MISMATCH", db, new { expected, actual = dbBefore });
        var client = GlobalVars.Client ?? throw new ApiException(503, "DBLIB_CREATE_FAILED", "no Altium client");

        var backup = db + ".etch-backup";
        File.Copy(db, backup, true);
        IServerDocument? created = null;
        string kind;
        var steps = new List<object>();
        try
        {
            try { kind = NativeNewDocument.Kind(client, path); }
            catch (ApiException) { kind = "DATABASELIB"; }
            AutomationModule.LeaseDocumentPaths([path]);
            Directory.CreateDirectory(outDir);
            created = IClientHelper.OpenNewDocument(client, kind, name, path, false)
                ?? throw new ApiException(422, "DBLIB_CREATE_FAILED", path, new { kind, step = "OpenNewDocument" });
            var doc = created as IDatabaseLibDocument
                ?? throw new ApiException(422, "DBLIB_CREATE_FAILED", path, new { kind, step = "cast IDatabaseLibDocument" });
            doc.SetConnectionString(Provider + db);
            steps.Add(new { call = "SetConnectionString", tables_after = Safe(doc.GetTableCount) });
            if (table is not null)
            {
                doc.InitialiseExportToDatabase(db);
                var init = doc.InitialiseExportFromIntLib(table);
                steps.Add(new { call = "InitialiseExportFromIntLib", returned = init });
                var results = records.Select(r => doc.ExportNewRecordFromIntLib(table, r)).ToList();
                doc.FinaliseExportFromDatabase();
                steps.Add(new { call = "ExportNewRecordFromIntLib", count = results.Count, returned = results });
            }
            created.SetModified(true);
            PcbPreSave.Clear(created);
            if (!created.DoSafeChangeFileNameAndSave(path, ""))
                throw new ApiException(422, "DBLIB_CREATE_SAVE_REJECTED", path, new { kind, native_filename = created.GetFileName() });
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                throw new ApiException(422, "DBLIB_CREATE_SAVE_REJECTED", path, new { kind, reason = "file missing or empty after save" });
            IClientHelper.CloseDocument(client, created);
            created = null;
        }
        catch (Exception error)
        {
            if (created is not null)
                try { created.SetModified(false); IClientHelper.CloseDocument(client, created); } catch (Exception) { /* best effort */ }
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { /* reported below */ }
            File.Copy(backup, db, true);
            File.Delete(backup);
            var restored = Hash(db) == dbBefore;
            if (error is ApiException api)
                throw new ApiException(api.HttpStatus, api.Code, api.Message, new { rolled_back = restored, dblib_removed = !File.Exists(path), steps });
            throw new ApiException(422, "DBLIB_CREATE_FAILED", path + ": " + error.Message, new { rolled_back = restored, dblib_removed = !File.Exists(path), steps });
        }
        File.Delete(backup);
        var dblibSha = Hash(path);
        using var inspectParams = JsonDocument.Parse(JsonSerializer.Serialize(new { path, count_components = true }));
        var readback = DbLibActions.Inspect(inspectParams.RootElement);
        return new
        {
            status = "created", mode, path, kind, sha256 = dblibSha,
            db_path = db, db_sha256_before = dbBefore, db_sha256_after = Hash(db),
            steps, readback,
            authority = "AD26 IClient.OpenNewDocument + EDP.IDatabaseLibDocument (SetConnectionString, export calls) + DoSafeChangeFileNameAndSave; readback after close via dblib.inspect"
        };
    }

    private static List<string> Records(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("records", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            throw new ApiException(400, "DBLIB_CREATE_PARAMS", "records (non-empty array of {field: value}) is required for export_from_intlib");
        if (list.GetArrayLength() > MaxRecords)
            throw new ApiException(400, "DBLIB_CREATE_PARAMS", $"at most {MaxRecords} records");
        var result = new List<string>();
        foreach (var record in list.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "DBLIB_CREATE_PARAMS", "each record is an object of field: string value");
            var pairs = new List<string>();
            foreach (var p in record.EnumerateObject())
            {
                var value = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : throw new ApiException(400, "DBLIB_CREATE_PARAMS", "record values are strings");
                if ((p.Name + value).IndexOfAny(['|', '\r', '\n']) >= 0 || p.Name.Contains('='))
                    throw new ApiException(400, "DBLIB_CREATE_PARAMS", "record fields/values must not contain '|' or line breaks (field names no '=')");
                pairs.Add(p.Name + "=" + value);
            }
            result.Add("|" + string.Join("|", pairs) + "|");
        }
        return result;
    }

    private static bool Has(JsonElement value, string name) => value.TryGetProperty(name, out _);

    private static object Safe(Func<int> read)
    {
        try { return read(); } catch (Exception error) { return "error: " + error.Message; }
    }

    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString() : null;

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
