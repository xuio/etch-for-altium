using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Evidence replay command templates (security decision C, review SEC-002). Replay never executes an argv
/// read from a candidate lock: a lock command names a template id plus parameters, and the argv is rebuilt
/// from the template. Templates come only from etch itself (<see cref="BuiltIn"/>) and from two config files
/// outside any candidate: the machine file <c>%ProgramData%\Etch\evidence-command-templates.json</c> and the
/// user file in etch's config folder (next to <c>config.json</c>: <c>$ETCH_CONFIG</c>'s folder, <c>~/.config/etch</c> or <c>%APPDATA%\etch</c>). A template file inside the
/// candidate or its repository is refused.
/// Parameters are typed: a path parameter is <c>{repo|output|candidate|bundle}/relative</c> (no rooted
/// path, no <c>..</c>, no backslash, no control characters) and is re-checked to stay below its root after
/// expansion; a token is a plain word that cannot carry a path or a placeholder. No shell is ever used.
/// </summary>
public static class EvidenceCommandTemplates
{
    public const string Schema = "org.etch.evidence-command-templates";
    public const string FileName = "evidence-command-templates.json";
    public const string Code = "EVIDENCE_COMMAND_NOT_ALLOWED";
    private static readonly Regex Id = new("^[a-z][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex Executable = new("^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex Placeholder = new("^\\{([a-z][a-z0-9_]{0,31})(\\.\\.\\.)?\\}$", RegexOptions.CultureInvariant);
    private static readonly Regex RootedPath = new("^\\{(repo|output|candidate|bundle)\\}/([A-Za-z0-9_.@+=,-][A-Za-z0-9_.@+=,/-]{0,511})$", RegexOptions.CultureInvariant);
    private static readonly Regex Token = new("^[A-Za-z0-9_.,:=@+-]{1,256}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Types = ["repo-path", "path", "token", "arg"];

    /// <summary>The commands etch itself writes into gate locks.</summary>
    public static JsonObject BuiltIn => new()
    {
        ["schema"] = Schema,
        ["version"] = "1.0.0",
        ["templates"] = new JsonArray(
            // python3 everywhere, plus the stock Windows launchers `python` and `py -3`; same parameter rules.
            PythonScript("python-script", "python3"), PythonModule("python-module", "python3"),
            PythonScript("python-script-windows", "python"), PythonModule("python-module-windows", "python"),
            PythonScript("python-script-py3", "py", "-3"), PythonModule("python-module-py3", "py", "-3"))
    };

    private static JsonObject PythonScript(string id, string executable, params string[] prefix) => new()
    {
        ["id"] = id,
        ["executable"] = executable,
        ["argv"] = new JsonArray([.. prefix.Select(value => (JsonNode?)value), "{script}", "{args...}"]),
        ["parameters"] = new JsonObject
        {
            ["script"] = new JsonObject { ["type"] = "repo-path", ["pattern"] = "\\.py$" },
            ["args"] = new JsonObject { ["type"] = "arg" }
        }
    };

    private static JsonObject PythonModule(string id, string executable, params string[] prefix) => new()
    {
        ["id"] = id,
        ["executable"] = executable,
        ["argv"] = new JsonArray([.. prefix.Select(value => (JsonNode?)value), "-m", "{module}", "{args...}"]),
        ["parameters"] = new JsonObject
        {
            ["module"] = new JsonObject { ["type"] = "token", ["pattern"] = "^etch_for_altium(\\.[a-z_][a-z0-9_]*)*$" },
            ["args"] = new JsonObject { ["type"] = "arg" }
        }
    };

    public sealed record Template(string Id, string Executable, string[] Argv, IReadOnlyDictionary<string, (string Type, Regex? Pattern)> Parameters, string Source);

    /// <summary>Built-in templates plus the machine and user config files; a config id may not shadow a built-in.</summary>
    public static IReadOnlyDictionary<string, Template> Load(params string[] untrustedRoots)
    {
        var result = new Dictionary<string, Template>(StringComparer.Ordinal);
        Add(result, BuiltIn, "built-in");
        foreach (var path in ConfigPaths())
        {
            if (!File.Exists(path))
                continue;
            var full = Path.GetFullPath(path);
            if (untrustedRoots.Any(root => IsSameOrBelow(full, root)))
                throw new InvalidDataException($"{Code}: evidence command templates may not come from the candidate or its repository: {full}");
            Add(result, ProviderDocuments.Read(full), full);
        }
        return result;
    }

    public static IEnumerable<string> ConfigPaths()
    {
        // Machine config, then etch's user config folder (the folder of config.json, as etch_platform.config_dir).
        yield return Path.Combine(EtchPaths.ProgramDataProductRoot, FileName);
        var configured = Environment.GetEnvironmentVariable("ETCH_CONFIG");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configured))!, FileName);
            yield break;
        }
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "etch", FileName);
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        if (!string.IsNullOrWhiteSpace(appData))
            yield return Path.Combine(appData, "etch", FileName);
    }

    /// <summary>Lock creation: map a requested argv onto the first matching template, or refuse.</summary>
    public static JsonObject Match(IReadOnlyDictionary<string, Template> templates, IReadOnlyList<string> argv)
    {
        foreach (var template in templates.Values)
        {
            if (argv.Count == 0 || argv[0] != template.Executable)
                continue;
            var parameters = TryBind(template, argv.Skip(1).ToArray());
            if (parameters is not null)
                return new JsonObject { ["template"] = template.Id, ["parameters"] = parameters };
        }
        throw new InvalidDataException($"{Code}: argv matches no allowed evidence command template: {Describe(argv)}");
    }

    /// <summary>Validate a template reference and rebuild its argv (placeholders stay unexpanded).</summary>
    public static string[] Build(IReadOnlyDictionary<string, Template> templates, string templateId, JsonObject parameters)
    {
        if (!templates.TryGetValue(templateId, out var template))
            throw new InvalidDataException($"{Code}: unknown evidence command template: {templateId}");
        var unknown = parameters.Select(pair => pair.Key).Where(key => !template.Parameters.ContainsKey(key)).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException($"{Code}: template {templateId} has no parameter(s) {string.Join(", ", unknown)}");
        var argv = new List<string> { template.Executable };
        foreach (var element in template.Argv)
        {
            var match = Placeholder.Match(element);
            if (!match.Success)
            {
                argv.Add(element);
                continue;
            }
            var name = match.Groups[1].Value;
            var (type, pattern) = template.Parameters[name];
            if (match.Groups[2].Success)
            {
                var values = parameters[name] switch
                {
                    null => [],
                    JsonArray array => array.Select(node => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw Refuse(templateId, name, "list items must be strings")).ToArray(),
                    _ => throw Refuse(templateId, name, "must be a list")
                };
                foreach (var value in values)
                    argv.Add(Validate(templateId, name, type, pattern, value));
            }
            else
            {
                var value = parameters[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : throw Refuse(templateId, name, "is required");
                argv.Add(Validate(templateId, name, type, pattern, value));
            }
        }
        return argv.ToArray();
    }

    /// <summary>After expansion every path parameter must still sit below its root (no traversal through expansion).</summary>
    public static void RequireExpandedBelow(string original, string expanded, IReadOnlyDictionary<string, string> roots)
    {
        var match = RootedPath.Match(original);
        if (!match.Success)
            return;
        var root = Path.GetFullPath(roots[match.Groups[1].Value]);
        if (!IsSameOrBelow(Path.GetFullPath(expanded), root) || Path.GetFullPath(expanded) == root)
            throw new InvalidDataException($"{Code}: expanded path escapes its root: {original}");
    }

    public static string Describe(IEnumerable<string> argv) => string.Join(' ', argv.Select(value => value.Any(char.IsWhiteSpace) || value.Length == 0 ? "\"" + value + "\"" : value));

    private static JsonObject? TryBind(Template template, string[] rest)
    {
        var parameters = new JsonObject();
        var index = 0;
        foreach (var element in template.Argv)
        {
            var match = Placeholder.Match(element);
            if (!match.Success)
            {
                if (index >= rest.Length || rest[index] != element)
                    return null;
                index++;
                continue;
            }
            var name = match.Groups[1].Value;
            var (type, pattern) = template.Parameters[name];
            if (match.Groups[2].Success)
            {
                var list = new JsonArray();
                for (; index < rest.Length; index++)
                {
                    if (!Accepts(type, pattern, rest[index]))
                        return null;
                    list.Add(rest[index]);
                }
                parameters[name] = list;
            }
            else
            {
                if (index >= rest.Length || !Accepts(type, pattern, rest[index]))
                    return null;
                parameters[name] = rest[index++];
            }
        }
        return index == rest.Length ? parameters : null;
    }

    private static bool Accepts(string type, Regex? pattern, string value)
    {
        try { _ = Validate("match", "match", type, pattern, value); return true; }
        catch (InvalidDataException) { return false; }
    }

    private static string Validate(string templateId, string name, string type, Regex? pattern, string value)
    {
        var path = RootedPath.Match(value);
        var ok = type switch
        {
            "repo-path" => path.Success && path.Groups[1].Value == "repo" && SafeRelative(path.Groups[2].Value),
            "path" => path.Success && SafeRelative(path.Groups[2].Value),
            "token" => Token.IsMatch(value),
            "arg" => (path.Success && SafeRelative(path.Groups[2].Value)) || Token.IsMatch(value),
            _ => false
        };
        if (!ok)
            throw Refuse(templateId, name, $"value is not an allowed {type}: {value}");
        if (pattern is not null && !pattern.IsMatch(value))
            throw Refuse(templateId, name, $"value does not match the template pattern: {value}");
        return value;
    }

    private static bool SafeRelative(string relative) =>
        relative.Split('/').All(part => part.Length > 0 && part != "." && part != "..");

    private static InvalidDataException Refuse(string templateId, string name, string message) =>
        new($"{Code}: template {templateId} parameter {name} {message}");

    private static void Add(Dictionary<string, Template> result, JsonObject document, string source)
    {
        if (ApprovalInputs.Text(document["schema"]) != Schema)
            throw new InvalidDataException($"{Code}: {source} is not an {Schema} document");
        foreach (var item in document["templates"] as JsonArray ?? throw new InvalidDataException($"{Code}: {source} has no templates array"))
        {
            var value = item as JsonObject ?? throw new InvalidDataException($"{Code}: {source} template must be an object");
            var id = ApprovalInputs.Text(value["id"]) ?? "";
            var executable = ApprovalInputs.Text(value["executable"]) ?? "";
            if (!Id.IsMatch(id) || !Executable.IsMatch(executable))
                throw new InvalidDataException($"{Code}: {source} template id/executable invalid: {id}");
            if (result.TryGetValue(id, out var existing))
                throw new InvalidDataException($"{Code}: {source} template {id} duplicates one from {existing.Source}");
            var argv = (value["argv"] as JsonArray ?? []).Select(node => ApprovalInputs.Text(node) ?? throw new InvalidDataException($"{Code}: {source} template {id} argv must be strings")).ToArray();
            var parameters = new Dictionary<string, (string, Regex?)>(StringComparer.Ordinal);
            foreach (var pair in value["parameters"] as JsonObject ?? [])
            {
                var spec = pair.Value as JsonObject ?? throw new InvalidDataException($"{Code}: {source} template {id} parameter {pair.Key} must be an object");
                var type = ApprovalInputs.Text(spec["type"]) ?? "";
                if (!Types.Contains(type))
                    throw new InvalidDataException($"{Code}: {source} template {id} parameter {pair.Key} has unknown type {type}");
                var pattern = ApprovalInputs.Text(spec["pattern"]);
                parameters[pair.Key] = (type, pattern is null ? null : new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
            }
            var variadic = 0;
            foreach (var element in argv)
            {
                if (element.Contains('{') && !Placeholder.IsMatch(element))
                    throw new InvalidDataException($"{Code}: {source} template {id} argv element mixes text and a placeholder: {element}");
                var match = Placeholder.Match(element);
                if (!match.Success)
                    continue;
                if (!parameters.ContainsKey(match.Groups[1].Value))
                    throw new InvalidDataException($"{Code}: {source} template {id} uses undeclared parameter {match.Groups[1].Value}");
                if (match.Groups[2].Success && ++variadic > 1)
                    throw new InvalidDataException($"{Code}: {source} template {id} may have at most one list parameter");
            }
            if (variadic == 1 && !Placeholder.Match(argv[^1]).Groups[2].Success)
                throw new InvalidDataException($"{Code}: {source} template {id} list parameter must be last");
            result[id] = new Template(id, executable, argv, parameters, source);
        }
    }

    private static bool IsSameOrBelow(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative == "." || (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }
}
