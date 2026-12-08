using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>Per-instance host build ("host pin"). The host build registered with Altium is shared by every instance of
/// one Altium install. An instance may instead run its own build: an elevated installer writes the build to the
/// admin-only <c>%ProgramData%\Etch\host-builds\&lt;release_id&gt;\</c> and the pin
/// <c>%ProgramData%\Etch\host-pins\&lt;instance&gt;.json</c>. At Altium start the registered build reads the pin of its
/// instance and loads the pinned build into the <see cref="PinContextName"/> load context. Pure rules here, so they
/// are testable off Windows.</summary>
public static partial class HostPinCore
{
    public const string Schema = "org.etch.host-pin";
    public const string PinContextName = "etch-host-pin";
    public const string HostFileName = "Etch.Plugin.dll";
    public const string ProviderFileName = "Etch.ProviderData.dll";

    public static string PinRoot => Path.Combine(EtchPaths.ProgramDataProductRoot, "host-pins");
    public static string BuildRoot => Path.Combine(EtchPaths.ProgramDataProductRoot, "host-builds");
    public static string PinPath(string instanceId) => Path.Combine(PinRoot, instanceId + ".json");

    public sealed record Pin(string InstanceId, string ReleaseId, string HostSha256, string ProviderSha256);

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,96}$")] private static partial Regex ReleaseIdPattern();
    [GeneratedRegex("^[0-9a-f]{64}$")] private static partial Regex Sha256Pattern();

    public static bool ValidReleaseId(string? value) => value is not null && ReleaseIdPattern().IsMatch(value) && value.Trim('.').Length > 0;

    /// <summary>The pin of <paramref name="instanceId"/>; throws <see cref="InvalidDataException"/> (nothing is loaded)
    /// on any other schema, another instance's pin, a release id that is not a plain folder name, or hashes that are not
    /// lowercase SHA-256.</summary>
    public static Pin Parse(string instanceId, byte[] bytes)
    {
        JsonObject root;
        try { root = JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("host pin is not a JSON object"); }
        catch (System.Text.Json.JsonException ex) { throw new InvalidDataException("host pin is not valid JSON: " + ex.Message); }
        string? Text(string key) => root[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (Text("schema") != Schema) throw new InvalidDataException($"host pin schema is not {Schema}");
        if (Text("instance_id") != instanceId) throw new InvalidDataException($"host pin belongs to instance '{Text("instance_id")}', not '{instanceId}'");
        var release = Text("release_id");
        if (!ValidReleaseId(release)) throw new InvalidDataException("host pin release_id is not a plain release folder name");
        var host = Text("host_sha256");
        var provider = Text("provider_sha256");
        if (host is null || !Sha256Pattern().IsMatch(host) || provider is null || !Sha256Pattern().IsMatch(provider))
            throw new InvalidDataException("host pin hashes must be lowercase SHA-256 (host_sha256, provider_sha256)");
        return new Pin(instanceId, release!, host, provider);
    }

    /// <summary>The loaded host plugin assemblies that count as "the" host: the copy loaded into the host-pin context
    /// when there is one (the registered copy is then only the loader), otherwise every loaded Etch.Plugin copy (callers
    /// keep refusing ambiguity).</summary>
    public static T[] ActiveHosts<T>(IEnumerable<T> loaded, Func<T, string?> name, Func<T, string?> context)
    {
        var hosts = loaded.Where(item => string.Equals(name(item), DialogRegistryLocator.HostAssemblyName, StringComparison.Ordinal)).ToArray();
        var pinned = hosts.Where(item => string.Equals(context(item), PinContextName, StringComparison.Ordinal)).ToArray();
        return pinned.Length > 0 ? pinned : hosts;
    }
}
