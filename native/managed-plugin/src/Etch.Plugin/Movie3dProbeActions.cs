using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Diagnostic probe: can a PcbDoc get a 3D movie natively, by process call and without input events? Runs
/// <c>PCB:AddNewKeyFrame</c> (<c>MovieIndex=N</c>) on the document's current view, saves only when <c>save</c> is true and
/// the document became modified, and reports the modified flags and file hashes. A dialog is never answered.</summary>
internal static class Movie3dProbeActions
{
    internal static object Probe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.movie3d.probe params", "path", "movie_index", "save");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PCBDOC_REQUIRED", path);
        if (!File.Exists(path))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var index = parameters.TryGetProperty("movie_index", out var item) && item.ValueKind == JsonValueKind.Number ? item.GetInt32() : 0;
        var save = parameters.TryGetProperty("save", out var flag) && flag.ValueKind == JsonValueKind.True;
        var before = Hash(path);
        var document = OpenedModifiedDocuments.Open(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var modifiedBefore = document.GetModified();
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        var processParameters = "MovieIndex=" + index;
        string outcome;
        try
        {
            NativeProcessPolicy.Dispatch(client, "PCB:AddNewKeyFrame", ref processParameters, IClientHelper.GetCurrentView(client));
            System.Windows.Forms.Application.DoEvents();
            outcome = "returned";
        }
        catch (ApiException) { throw; }
        catch (Exception error) { outcome = "error: " + error.GetType().Name + ": " + error.Message; }
        var modifiedAfter = document.GetModified();
        var saved = false;
        if (save && modifiedAfter)
        {
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            saved = true;
        }
        return new
        {
            status = "succeeded",
            path,
            process = "PCB:AddNewKeyFrame",
            parameters = "MovieIndex=" + index,
            outcome,
            returned_parameters = processParameters,
            modified_before = modifiedBefore,
            modified_after = modifiedAfter,
            saved,
            sha256_before = before,
            sha256_after = Hash(path),
            bytes_after = new FileInfo(path).Length,
        };
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
