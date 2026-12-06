using System.Collections.Specialized;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// Host side of the optional profiler (docs/PROFILING.md): the one <see cref="ProfilerCore"/> of this Altium process,
/// the bridge the reloadable worker binds to, the /v1/profile routes and the panel note. Profiling is never a design
/// write: the routes are authenticated (POST/DELETE route-signed like every other changing route), never refused by
/// the etch pause and never touch documents.
/// </summary>
internal static class Profiler
{
    internal static readonly ProfilerCore Core = new();
    private static int s_installed;

    /// <summary>Publishes the bridge once per process (before the worker loads; Prof binds lazily either way).</summary>
    internal static void Install()
    {
        if (Interlocked.Exchange(ref s_installed, 1) == 0)
            Prof.Install(Core.Bridge());
    }

    /// <summary>Dispatcher hook: the job span (null while off).</summary>
    internal static ProfilerCore.JobScope? BeginJob(string jobId, string action, double queueWaitMs) =>
        Core.Enabled ? Core.BeginJob(jobId, action, queueWaitMs) : null;

    /// <summary>The panel's Status note while a session records ("" while off).</summary>
    internal static string PanelNote() => Core.Enabled ? $" · Profiling on: {Core.EventCount:N0} events" : "";

    internal static bool IsRoute(string path) => path == "/v1/profile" || path.StartsWith("/v1/profile/", StringComparison.Ordinal);

    /// <summary>Handles one /v1/profile route. Returns the JSON reply, or raw trace bytes for /v1/profile/trace.</summary>
    internal static (int Status, object? Json, byte[]? Trace) Handle(string method, string path, NameValueCollection query, byte[]? body)
    {
        Install();
        switch (method, path)
        {
            case ("GET", "/v1/profile"):
                return (200, Core.Report(Top(query), Jobs(query)), null);
            case ("GET", "/v1/profile/trace"):
                return (200, null, Core.ChromeTrace(Jobs(query)));
            case ("POST", "/v1/profile/start"):
                var (actions, maxEvents, details) = StartOptions(body);
                Core.Start(actions, maxEvents, details);
                return (200, Core.Report(10), null);
            case ("POST", "/v1/profile/stop"):
                Core.Stop();
                return (200, Core.Report(Top(query)), null);
            case ("DELETE", "/v1/profile"):
                Core.Clear();
                return (200, new JsonObject { ["schema"] = ProfilerCore.Schema, ["cleared"] = true, ["enabled"] = false }, null);
            default:
                throw new ApiException(404, "ROUTE_NOT_FOUND", $"{method} {path} is not a profile route.");
        }
    }

    private static int Top(NameValueCollection query)
    {
        var raw = query["top"];
        if (string.IsNullOrEmpty(raw))
            return 30;
        return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 500
            ? value : throw new ApiException(400, "INVALID_PROFILE_QUERY", "top must be 1..500.");
    }

    private static string[]? Jobs(NameValueCollection query)
    {
        var raw = query["job"];
        if (string.IsNullOrEmpty(raw))
            return null;
        var ids = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Length > 100 || ids.Any(id => id.Length > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ApiException(400, "INVALID_PROFILE_QUERY", "job is a comma-separated list of up to 100 job ids.");
        return ids;
    }

    /// <summary>Body of POST /v1/profile/start: {"scope": "all" | ["action", ...], "max_events": n, "include_details": bool}.</summary>
    internal static (string[]? Actions, int? MaxEvents, bool IncludeDetails) StartOptions(byte[]? body)
    {
        if (body is null || body.Length == 0)
            return (null, null, false);
        JsonElement root;
        try { root = JsonDocument.Parse(body).RootElement.Clone(); }
        catch (JsonException) { throw new ApiException(400, "INVALID_PROFILE_OPTIONS", "The body must be a JSON object."); }
        if (root.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PROFILE_OPTIONS", "The body must be a JSON object.");
        string[]? actions = null;
        int? maxEvents = null;
        var details = false;
        foreach (var property in root.EnumerateObject())
        {
            switch (property.Name)
            {
                case "scope" when property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() == "all":
                    break;
                case "scope" when property.Value.ValueKind == JsonValueKind.Array:
                    actions = property.Value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 and <= 128 } name
                        ? name : throw new ApiException(400, "INVALID_PROFILE_OPTIONS", "scope lists action names.")).ToArray();
                    if (actions.Length is 0 or > ProfilerCore.MaxActions)
                        throw new ApiException(400, "INVALID_PROFILE_OPTIONS", $"scope lists 1..{ProfilerCore.MaxActions} actions.");
                    break;
                case "max_events" when property.Value.TryGetInt32(out var value) && value is >= ProfilerCore.MinMaxEvents and <= ProfilerCore.MaxMaxEvents:
                    maxEvents = value;
                    break;
                case "include_details" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    details = property.Value.GetBoolean();
                    break;
                default:
                    throw new ApiException(400, "INVALID_PROFILE_OPTIONS",
                        $"Unknown or invalid option {property.Name}: scope \"all\" or [actions], max_events {ProfilerCore.MinMaxEvents}..{ProfilerCore.MaxMaxEvents}, include_details true/false.");
            }
        }
        return (actions, maxEvents, details);
    }
}
