using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class ProjectParameterActions
{
    internal static object Inspect(JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.parameters.inspect params", "project_path", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        return InspectionArtifacts.Complete(parameters, Snapshot(project));
    }

    internal static object Apply(DXP.IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.parameters.apply params", "project_path", "expected_sha256", "variables", "remove");
        var project = WorkspaceActions.ResolveProject(parameters);
        var native = (WS_Interfaces.IWSM_Project)(object)project;
        var path = project.DM_ProjectFullPath();
        AutomationModule.LeaseDocumentPaths([path]);
        // Accept both the bare hex digest and the "sha256:<hex>" form other etch receipts print; refuse anything else
        // with the expected form instead of a misleading NATIVE_STATE_STALE.
        var expected = Etch.ProviderData.FileSha256.Bare(Required(parameters, "expected_sha256"));
        if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigit))
            throw new ApiException(400, "HASH_INVALID", "expected_sha256 must be the project file's SHA-256 as 64 hex characters, bare or as sha256:<hex>.");
        var before = Hash(path);
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project changed after planning.", new
            {
                expected,
                actual = before
            });
        if (!parameters.TryGetProperty("variables", out var variables) || variables.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "VARIABLES_REQUIRED", "variables must be an object of string values.");
        var remove = parameters.TryGetProperty("remove", out _) ? JsonFields.Strings(parameters, "remove") : [];
        var backup = Backup(path);
        var applied = new List<object>();
        try
        {
            foreach (var name in remove.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                native.DM_RemoveParameterByName(name);
                applied.Add(new
                {
                    op = "remove",
                    name
                });
            }
            foreach (var pair in variables.EnumerateObject())
            {
                if (pair.Value.ValueKind != JsonValueKind.String)
                    throw new ApiException(400, "PROJECT_VARIABLE_VALUE_INVALID", $"Project variable {pair.Name} must be a string.");
                var value = pair.Value.GetString()!;
                var existing = native.DM_GetParameterByName(pair.Name);
                if (existing is null)
                    project.DM_AddParameter(pair.Name, value);
                else
                    existing.DM_SetValue(value);
                applied.Add(new
                {
                    op = existing is null ? "add" : "update",
                    name = pair.Name,
                    value
                });
            }
            var saveRoute = ProjectSave.Save(project);
            var readback = Snapshot(project);
            var actual = readback.variables.ToDictionary(value => value.name, value => value.value, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in variables.EnumerateObject())
                if (!actual.TryGetValue(pair.Name, out var value) || value != pair.Value.GetString())
                    throw new ApiException(422, "PROJECT_VARIABLE_READBACK_MISMATCH", pair.Name);
            foreach (var name in remove)
                if (actual.ContainsKey(name))
                    throw new ApiException(422, "PROJECT_VARIABLE_REMOVE_FAILED", name);
            return new
            {
                status = "succeeded",
                project = path,
                backup,
                before_sha256 = before,
                after_sha256 = Hash(path),
                save_route = saveRoute,
                applied,
                readback,
                authority = "AD26 typed IProject/IParameter mutation plus native project save and typed readback"
            };
        }
        catch (Exception error) { File.Copy(backup, path, true); throw error is ApiException ? error : new ApiException(422, "PROJECT_VARIABLE_APPLY_ROLLED_BACK", "Project variable mutation failed; backup restored.", new { error = error.Message, backup }); }
    }

    private sealed record Variable(string name, string value, string raw_text, string kind);
    private sealed record SnapshotResult(string project, string sha256, int count, Variable[] variables, string authority);
    private static SnapshotResult Snapshot(IProject project)
    {
        var values = new List<Variable>();
        for (var index = 0; index < project.DM_ParameterCount(); index++)
        {
            var value = project.DM_Parameters(index);
            if (value is null)
                continue;
            values.Add(new(value.DM_Name(), value.DM_Value(), value.DM_RawText(), value.DM_Kind().ToString()));
        }
        return new(project.DM_ProjectFullPath(), Hash(project.DM_ProjectFullPath()), values.Count, values.OrderBy(value => value.name, StringComparer.OrdinalIgnoreCase).ToArray(), "AD26 typed IProject/IParameter readback");
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
    private static void Save(IProject project)
    {
        var document = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
        document.SetModified(true);
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var result = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, result, false); Etch.ProviderData.RestartRollbackCore.Track(path, result); }
        return result;
    }
}
