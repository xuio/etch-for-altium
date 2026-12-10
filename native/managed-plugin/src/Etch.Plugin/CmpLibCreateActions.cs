using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// library.cmplib.create.apply: validates a request for a new, Workspace-free local .CmpLib and refuses before any native
/// save with 422 LIBRARY_CMPLIB_SAVE_UNAVAILABLE (main 06:40, CMPLIB-SAVE5 ruling). No save route without the Workspace
/// connection is known: SaveToFile on a detached component set returned false (CMPLIB-SAVE2), DoSafeChangeFileNameAndSave
/// on a manager-made document raised an access violation in UnifiedComponent.DLL (CMPLIB-SAVE4), and a client-registered
/// CmpLib document opened the Workspace "Connection" window (CMPLIB-SAVE5), which the owner rule forbids triggering.
/// The refusal carries the validated plan (CmpLibCreateCore.SavePlan) in its details, so the request stays usable for a
/// manual save in Altium. The publish protocol and its stage diagnostics stay in CmpLibCreateCore for a future route.
/// </summary>
internal static class CmpLibCreateActions
{
    internal static object Create(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.cmplib.create.apply params", "out_dir", "name", "if_absent", "components");
        var raw = RequiredString(parameters, "out_dir");
        if (raw.Contains("://", StringComparison.Ordinal) || raw.StartsWith("a365:", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIBRARY_CMPLIB_VAULT_REFUSED", "Workspace/vault component libraries need a sign-in; only local .CmpLib files are written");
        var name = CmpLibCreateCore.ValidateName(RequiredString(parameters, "name"));
        CmpLibCreateCore.RequireIfAbsent(parameters);
        var requested = CmpLibCreateCore.ParseComponents(parameters);
        var outDir = ServerConfig.Load().RequireAllowedPath(raw);
        throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_UNAVAILABLE", CmpLibCreateCore.SaveUnavailableReason,
            CmpLibCreateCore.SavePlan(outDir, name, requested));
    }

    private static string RequiredString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
            ? item.GetString()!
            : throw new ApiException(400, "LIBRARY_CMPLIB_FILE_REQUIRED", name + " is required");
}
