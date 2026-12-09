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

    public sealed record Resolved(Pin Pin, string Folder, string HostPath);

    /// <summary>The verified pin of <paramref name="instanceId"/> below <paramref name="pinRoot"/>, or null when the
    /// instance has no pin (the registered build runs). Throws (nothing may be loaded) when the pin, the pin or build
    /// root, the build folder or one of its two assemblies is a link or junction, a pinned file is missing, or the
    /// SHA-256 of Etch.Plugin.dll / Etch.ProviderData.dll differs from the pin.</summary>
    public static Resolved? Resolve(string instanceId, string pinRoot, string buildRoot)
    {
        var pinPath = Path.Combine(pinRoot, instanceId + ".json");
        if (!File.Exists(pinPath))
            return null;
        RefuseLink(pinRoot);
        RefuseLink(pinPath);
        var pin = Parse(instanceId, File.ReadAllBytes(pinPath));
        var folder = Path.Combine(buildRoot, pin.ReleaseId);
        var host = Path.Combine(folder, HostFileName);
        var provider = Path.Combine(folder, ProviderFileName);
        foreach (var path in new[] { buildRoot, folder, host, provider })
            RefuseLink(path);
        RequireSha256(host, pin.HostSha256);
        RequireSha256(provider, pin.ProviderSha256);
        return new Resolved(pin, folder, host);
    }

    private static void RefuseLink(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new InvalidDataException($"{path} named by the host pin is missing");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{path} is a link or junction; the host pin is not followed");
    }

    private static void RequireSha256(string path, string sha256)
    {
        using var stream = File.OpenRead(path);
        if (!string.Equals(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)), sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{Path.GetFileName(path)} does not match the host pin SHA-256");
    }

    /// <summary>Process-wide flag (AppDomain data, so the registered and the pinned copy of this class both see it) that
    /// the registered build sets once the pinned build's server module was created. A pinned copy that failed to start
    /// stays loaded but is never the host.</summary>
    public const string ActiveDataKey = "etch.host-pin.active";

    public static bool PinnedHostActive => AppDomain.CurrentDomain.GetData(ActiveDataKey) is true;

    /// <summary>True only for the copy in the <see cref="PinContextName"/> load context. The registered build may itself
    /// run outside the default context (HOSTPIN-NONDEFAULT, par2): that copy is still the registered build.</summary>
    public static bool IsPinnedCopy(string? loadContextName) => string.Equals(loadContextName, PinContextName, StringComparison.Ordinal);

    /// <summary>Whether this copy looks for a pin at Altium start: every copy except the pinned one (never chain).</summary>
    public static bool ShouldRedirect(string? loadContextName) => !IsPinnedCopy(loadContextName);

    /// <summary><c>host_build.source</c>: <c>instance-pin</c> for the pinned copy, <c>shared</c> otherwise.</summary>
    public static string HostSource(string? loadContextName) => IsPinnedCopy(loadContextName) ? "instance-pin" : "shared";

    /// <summary><c>host_build.pin</c> state of this instance's pin: loaded only when this is the pinned copy and it is
    /// the release the pin names. Never "not loaded" without an error: when no load error was recorded, the error says
    /// which build runs in which context instead.</summary>
    /// <summary>Where the hot-reload worker's collectible context resolves <paramref name="assemblyName"/>: "shadow" (the
    /// provider data-plane copy beside the worker), "default" (fall back to AssemblyLoadContext.Default; the host runs there)
    /// or "host" (through the host's own load context, which falls back to Default), so the worker binds Etch.Plugin, Altium
    /// and DXP to the same copies as a host that runs outside the default context (registered or pinned build).</summary>
    public static string WorkerResolve(string? assemblyName, bool hostIsDefault) =>
        string.Equals(assemblyName, Path.GetFileNameWithoutExtension(ProviderFileName), StringComparison.Ordinal) ? "shadow"
        : hostIsDefault ? "default" : "host";

    public static (bool Loaded, string? Error) PinState(string? ownPin, string? loadedRelease, string? loadContextName, string? error)
    {
        var loaded = IsPinnedCopy(loadContextName) && ownPin is not null && ownPin == loadedRelease;
        if (loaded || error is not null)
            return (loaded, error);
        return (false, $"the host pin names {ownPin ?? "an unreadable release"} but {loadedRelease ?? "an unknown build"} runs in load context '{loadContextName ?? "(unnamed)"}'; the pin was not loaded");
    }

    /// <summary>The loaded host plugin assemblies that count as "the" host. When the pinned build started
    /// (<paramref name="pinActive"/>), the copy in the host-pin context (the registered copy is then only the loader).
    /// Otherwise every Etch.Plugin copy outside the host-pin context, so a pinned copy whose start failed is never picked
    /// (callers keep refusing ambiguity).</summary>
    public static T[] ActiveHosts<T>(IEnumerable<T> loaded, Func<T, string?> name, Func<T, string?> context, bool pinActive)
    {
        var hosts = loaded.Where(item => string.Equals(name(item), DialogRegistryLocator.HostAssemblyName, StringComparison.Ordinal)).ToArray();
        var pinned = hosts.Where(item => string.Equals(context(item), PinContextName, StringComparison.Ordinal)).ToArray();
        if (pinActive && pinned.Length > 0)
            return pinned;
        return hosts.Except(pinned).ToArray();
    }
}
