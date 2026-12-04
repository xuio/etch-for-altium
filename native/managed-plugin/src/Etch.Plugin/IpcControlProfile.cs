using System.Security.Cryptography;
using System.Text.Json;
using System.IO;

namespace Etch.Plugin;

internal sealed record IpcControlProfile(
    string AddFilesButton,
    string StartButton,
    string CloseButton,
    string OpenGeneratedLibraries,
    string ReportEnabled,
    string OpenReport,
    string GenerateStepModel,
    string OutputDirectory,
    string ModelDirectory,
    string PerInputFileRadio,
    string PerFootprintRadio,
    int FileNameControlId,
    int FileOpenControlId)
{
    internal static string PathName => Path.Combine(ServerConfig.Root, "ipc-control-profile.json");

    internal static IpcControlProfile Defaults => new(
        "Button_AddFiles", "Button_StartStop", "Button_Close",
        "CheckBox_OpenGeneratedPcbLibs", "CheckBox_ReportEnabled", "CheckBox_OpenReport",
        "CheckBox_GenerateSTEPModel", "DirectoryEdit_OutputFolder", "DirectoryEdit_ModelFolder",
        "RadioButton_PcbLibPerInputFile", "RadioButton_PcbLibPerFootprint", 1148, 1);

    internal static IpcControlProfile Load()
    {
        Directory.CreateDirectory(ServerConfig.Root);
        if (!File.Exists(PathName))
            File.WriteAllText(PathName, JsonSerializer.Serialize(Defaults, JsonOptions.Indented));
        var profile = JsonSerializer.Deserialize<IpcControlProfile>(File.ReadAllText(PathName), JsonOptions.Default)
            ?? throw new ApiException(500, "IPC_CONTROL_PROFILE_EMPTY", "IPC control profile is empty.");
        foreach (var value in new[]{profile.AddFilesButton,profile.StartButton,profile.CloseButton,profile.OpenGeneratedLibraries,
            profile.ReportEnabled,profile.OpenReport,profile.GenerateStepModel,profile.OutputDirectory,profile.ModelDirectory,
            profile.PerInputFileRadio,profile.PerFootprintRadio})
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128)
                throw new ApiException(500, "IPC_CONTROL_PROFILE_INVALID", "IPC control identifiers must contain 1..128 characters.");
        if (profile.FileNameControlId < 1 || profile.FileOpenControlId < 1)
            throw new ApiException(500, "IPC_CONTROL_PROFILE_INVALID", "Native file-dialog control IDs must be positive.");
        return profile;
    }

    internal static object Inspect()
    {
        var profile = Load();
        var bytes = File.ReadAllBytes(PathName);
        return new
        {
            path = PathName,
            sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            loaded_utc = DateTimeOffset.UtcNow,
            reload_behavior = "loaded and validated at the start of every IPC batch session; no Altium restart required",
            profile
        };
    }
}
