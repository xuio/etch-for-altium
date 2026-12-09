namespace Etch.ProviderData;

/// <summary>
/// Where a template path points (project.scaffold documents and the sheet book's blank SchDoc), in Windows path semantics
/// on every host. A relative name resolves under etch's built-in READ-ONLY template root (C:\Etch\templates) and may not
/// leave it; a full path stays as given; drive- or root-relative and device forms are refused. A result inside the
/// template root is accepted for reading without being an allowed root (no write ever targets it); any other result must
/// pass <c>allowed</c>. Refusals throw <see cref="Refused"/>, which the plugin maps to SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS.
/// </summary>
public static class TemplatePathCore
{
    public sealed record Resolution(string Path, bool InTemplateRoot);

    public sealed class Refused(string reason, string? resolved) : Exception(reason)
    {
        public string? Resolved { get; } = resolved;
    }

    /// <summary>Null without a template; otherwise the full path and whether it lies in the read-only template root.</summary>
    public static Resolution? Resolve(string? value, string templateRoot, Func<string, bool> allowed)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var root = OutputFolderCore.FullPath(null, templateRoot)?.TrimEnd('\\')
            ?? throw new ArgumentException("The template root is not a full Windows path.", nameof(templateRoot));
        var path = value.Replace('/', '\\');
        string candidate;
        if (path.StartsWith('\\') && !path.StartsWith("\\\\", StringComparison.Ordinal) || path.Length >= 2 && path[1] == ':' && (path.Length == 2 || path[2] != '\\'))
            throw new Refused("a drive- or root-relative path depends on the process working folder; give a full path or a name under the template root", null);
        if (path.StartsWith("\\\\", StringComparison.Ordinal) || path.Length >= 2 && path[1] == ':')
            candidate = OutputFolderCore.FullPath(null, path)
                ?? throw new Refused("the template is not a plain full Windows path (device path, invalid character, trailing dot or space)", null);
        else
        {
            candidate = OutputFolderCore.FullPath(root, path)
                ?? throw new Refused("the template name is not a plain relative Windows path (invalid character, trailing dot or space)", null);
            if (!Under(candidate, root))
                throw new Refused("a relative template name may not leave the template root", candidate);
        }
        if (Under(candidate, root))
            return new Resolution(candidate, true);
        return allowed(candidate) ? new Resolution(candidate, false) : throw new Refused("the template lies outside the configured allowed roots", candidate);
    }

    private static bool Under(string path, string root) => path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
}
