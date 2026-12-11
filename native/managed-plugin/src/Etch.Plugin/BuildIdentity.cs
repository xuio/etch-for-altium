using System.Reflection;

namespace Etch.Plugin;

/// <summary>Which source a build came from (WORKER-BUILD-SHA): <c>commit</c> (full 40-hex SHA, null when the build was
/// not given one), <c>dirty</c> (uncommitted changes in the built tree; null when unknown), <c>kind</c>
/// (<c>host-install</c>, <c>dev-reload</c>, <c>ci</c>, <c>release</c> or <c>unknown</c>) and <c>built_at</c> (UTC).
/// Stamped at build time as AssemblyMetadata by BuildIdentity.targets; read here from metadata only, no version-control process at run time.</summary>
internal sealed record BuildIdentity(string? commit, bool? dirty, string kind, string? built_at, string? sdk, string? ref_packs)
{
    internal static readonly string[] Kinds = ["host-install", "dev-reload", "ci", "release"];

    internal static BuildIdentity Read(Assembly assembly)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var attribute in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            values[attribute.Key] = attribute.Value;
        string? Value(string key) => values.TryGetValue(key, out var value) ? value : null;
        var commit = Value("EtchBuildCommit")?.Trim().ToLowerInvariant();
        var dirty = Value("EtchBuildDirty")?.Trim().ToLowerInvariant();
        var kind = Value("EtchBuildKind")?.Trim().ToLowerInvariant();
        var builtAt = Value("EtchBuildTimeUtc")?.Trim();
        // DET-BUILD5: the SDK and targeting packs (e.g. "Microsoft.NETCore.App.Ref 8.0.30; Microsoft.WindowsDesktop.App.Ref 8.0.30").
        string? Known(string key) => Value(key)?.Trim() is { Length: > 0 } v && v != "unknown" ? v : null;
        return new(
            commit is { Length: 40 } && commit.All(Uri.IsHexDigit) ? commit : null,
            dirty switch { "true" => true, "false" => false, _ => null },
            kind is not null && Array.IndexOf(Kinds, kind) >= 0 ? kind : "unknown",
            string.IsNullOrEmpty(builtAt) || builtAt == "unknown" ? null : builtAt,
            Known("EtchBuildSdk"),
            Known("EtchBuildRefPacks"));
    }
}
