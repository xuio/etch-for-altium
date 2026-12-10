using System.IO;
using System.Security.Cryptography;
using DXP;
using EDP;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// Save a project file through Altium (<c>DoSafeFileSave</c> on the project's server document) and
/// verify that the file changed; a silent no-op becomes an error instead of a false success.
/// Workspace-server capability calls are deliberately excluded from the file-save path. In AD26
/// <c>IWSM_Project.CanSaveToServer</c> can open the Enterprise sign-in form even for a local scratch
/// project; that says nothing about whether the file-backed server document can save locally.
/// </summary>
internal static class ProjectSave
{
    internal static string Save(IProject project)
    {
        var path = project.DM_ProjectFullPath();
        var before = Hash(path);
        var document = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", path);
        document.SetModified(true);
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        if (Hash(path) != before)
            return "server-document.DoSafeFileSave";
        if (!document.GetModified())
            return "server-document.DoSafeFileSave (content unchanged)";   // a failed save leaves the document modified
        throw new ApiException(422, "PROJECT_SAVE_FAILED", "Altium did not write the project file through its file-backed server document.", new
        {
            path,
            modified = document.GetModified()
        });
    }

    /// <summary>Diagnostic: project runtime type, write-access state, and which native save routes write the file.</summary>
    internal static object Probe(IClient client, System.Text.Json.JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.save_probe params", "project_path", "routes");
        var project = WorkspaceActions.ResolveProject(parameters);
        var path = project.DM_ProjectFullPath();
        AutomationModule.LeaseDocumentPaths([path]);
        var routes = parameters.TryGetProperty("routes", out _) ? JsonFields.Strings(parameters, "routes") : ["server-document.DoSafeFileSave", "export"];
        var document = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", path);
        object? Read(Func<object?> read)
        {
            try { return read()?.ToString(); }
            catch (Exception error) { return "error: " + error.Message; }
        }
        var state = new Dictionary<string, object?>
        {
            ["project_runtime_type"] = project.GetType().FullName,
            ["document_runtime_type"] = document.GetType().FullName,
            ["file_name"] = Read(() => document.GetFileName()),
            ["kind"] = Read(() => document.GetKind()),
            ["modified"] = Read(() => document.GetModified()),
            ["supports_own_save"] = Read(() => document.GetSupportsOwnSave()),
            ["owns_file"] = Read(() => document.OwnsFile())
        };
        var results = new List<object>();
        foreach (var route in routes)
        {
            var before = Hash(path);
            string outcome;
            try
            {
                switch (route)
                {
                    case "server-document.DoSafeFileSave":
                        outcome = Save(project);
                        break;
                    case "adapter.Save":
                        var wsm = (WS_Interfaces.IWSM_Project)(object)project;
                        wsm.DM_SetModified();
                        wsm.Save();
                        outcome = "returned";
                        break;
                    case "export":
                        var exportProject = (WS_Interfaces.IWSM_Project)(object)project;
                        var temporary = Path.Combine(Path.GetTempPath(), "etch-project-export" + Path.GetExtension(path));
                        if (File.Exists(temporary))
                            File.Delete(temporary);
                        exportProject.DM_Export_ToFile(temporary);
                        outcome = File.Exists(temporary) ? $"exported {new FileInfo(temporary).Length} bytes to {temporary}" : "no export file";
                        break;
                    default:
                        throw new ApiException(400, "UNKNOWN_ROUTE", route);
                }
                System.Windows.Forms.Application.DoEvents();
            }
            catch (Exception error) { outcome = "error: " + error.GetType().Name + ": " + error.Message; }
            results.Add(new { route, outcome, file_changed = Hash(path) != before, modified_after = Read(() => document.GetModified()) });
        }
        return new { path, state, results, authority = "typed file-backed DXP.IServerDocument project save; no Workspace-server capability calls" };
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
