using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class DeclaredMoveActions
{
    internal static object Capabilities(JsonElement parameters)
    {
        JsonFields.Only(parameters, "state.moves.capabilities params");
        return DeclaredMoveCore.Capabilities();
    }

    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "state.moves.plan params", "observed_catalog_path", "desired_catalog_path", "moves_path", "output_path");
        var result = DeclaredMoveCore.Build(Read(parameters, "observed_catalog_path"), Read(parameters, "desired_catalog_path"), Read(parameters, "moves_path"));
        Write(parameters, "output_path", result);
        return result;
    }

    internal static object Verify(JsonElement parameters)
    {
        JsonFields.Only(parameters, "state.moves.verify params", "plan_path", "observed_after_path", "output_path");
        var result = DeclaredMoveCore.Verify(Read(parameters, "plan_path", plan: true), Read(parameters, "observed_after_path"));
        Write(parameters, "output_path", result);
        return result;
    }

    internal static object Commit(JsonElement parameters)
    {
        JsonFields.Only(parameters, "state.moves.commit params", "state_path", "plan_path", "verification_path", "output_path");
        var result = DeclaredMoveCore.CommitContinuity(Read(parameters, "state_path"), Read(parameters, "plan_path", plan: true), Read(parameters, "verification_path"));
        Write(parameters, "output_path", result);
        return result;
    }

    private static JsonObject Read(JsonElement parameters, string field, bool plan = false)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, field));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        return plan ? ApprovalInputGuard.Plan(() => SavedPlanInputs.Plan(path)) : ProviderDocuments.Read(path);
    }

    private static void Write(JsonElement parameters, string field, JsonObject value)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, field));
        DesignMerkle.WriteBomFree(path, value, true);
    }

    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
            ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}
