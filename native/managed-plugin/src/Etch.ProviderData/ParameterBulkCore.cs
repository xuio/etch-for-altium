using System.Text.Json;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Bulk component-parameter edits (the Parameter Manager equivalent behind bom.plan/bom.apply), without the SDK:
/// parses bulk rules (match by library reference, designator and sheet file name globs; set / remove / rename),
/// expands them over the native component readback into one edit per component, and diffs each edit against the
/// component's current parameters into changed rows only. Names compare case-insensitively, as Altium does.
/// Order inside one edit: rename, then set, then remove. The plugin feeds the readback and applies the edits.
/// </summary>
public static class ParameterBulkCore
{
    public sealed class BulkError(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    public sealed record Match(string? LibraryReference, string? Designator, string? Sheet);
    public sealed record Rule(Match Match, SortedDictionary<string, string> Set, string[] Remove, SortedDictionary<string, string> Rename);
    public sealed record Component(string SourcePath, string UniqueId, string Designator, string LibraryReference, SortedDictionary<string, string> Parameters);
    public sealed record Edit(string SourcePath, string UniqueId, string Designator, SortedDictionary<string, string> Set, string[] Remove, SortedDictionary<string, string> Rename);
    public sealed record Row(string Sheet, string Designator, string Op, string Parameter, string? Old, string? New);

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static Rule[] ParseRules(JsonElement rules)
    {
        if (rules.ValueKind != JsonValueKind.Array || rules.GetArrayLength() == 0)
            throw new BulkError("BULK_RULES_INVALID", "bulk must be a non-empty array of rules");
        var result = new List<Rule>();
        foreach (var rule in rules.EnumerateArray())
        {
            if (rule.ValueKind != JsonValueKind.Object)
                throw new BulkError("BULK_RULES_INVALID", "each bulk rule must be an object");
            Only(rule, "bulk rule", "match", "set", "remove", "rename");
            var match = new Match(null, null, null);
            if (rule.TryGetProperty("match", out var m))
            {
                if (m.ValueKind != JsonValueKind.Object)
                    throw new BulkError("BULK_RULES_INVALID", "match must be an object");
                Only(m, "bulk match", "library_reference", "designator", "sheet");
                match = new Match(Text(m, "library_reference"), Text(m, "designator"), Text(m, "sheet"));
            }
            var set = Map(rule, "set");
            var rename = Map(rule, "rename");
            var remove = rule.TryGetProperty("remove", out var r) ? Strings(r, "remove") : [];
            if (set.Count + remove.Length + rename.Count == 0)
                throw new BulkError("BULK_RULE_EMPTY", "a bulk rule needs set, remove or rename");
            Validate(set, remove, rename, "bulk rule");
            result.Add(new Rule(match, set, remove, rename));
        }
        return [.. result];
    }

    /// <summary>Rejects contradictory edits: the same name set and removed, renamed onto a removed name, or two renames to one target.</summary>
    public static void Validate(SortedDictionary<string, string> set, string[] remove, SortedDictionary<string, string> rename, string context)
    {
        if (set.Keys.Intersect(remove, Names).FirstOrDefault() is { } both)
            throw new BulkError("BOM_PARAMETER_SET_REMOVE_CONFLICT", $"{context}: '{both}' is set and removed");
        if (rename.Values.Intersect(remove, Names).FirstOrDefault() is { } gone)
            throw new BulkError("PARAMETER_RENAME_REMOVE_CONFLICT", $"{context}: '{gone}' is a rename target and removed");
        if (rename.Values.GroupBy(v => v, Names).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new BulkError("PARAMETER_RENAME_TARGET_DUPLICATE", $"{context}: two renames target '{twice.Key}'");
        foreach (var pair in rename)
            if (string.IsNullOrWhiteSpace(pair.Value) || Names.Equals(pair.Key, pair.Value))
                throw new BulkError("PARAMETER_RENAME_INVALID", $"{context}: rename '{pair.Key}' -> '{pair.Value}'");
    }

    /// <summary>Glob (* and ?, case-insensitive); '|' separates alternatives; a null or empty pattern matches all.</summary>
    public static bool Glob(string? pattern, string value)
    {
        if (string.IsNullOrEmpty(pattern))
            return true;
        foreach (var alternative in pattern.Split('|'))
        {
            var regex = "^" + Regex.Escape(alternative.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            if (Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    public static bool Matches(Match match, Component component) =>
        Glob(match.LibraryReference, component.LibraryReference) && Glob(match.Designator, component.Designator)
        && Glob(match.Sheet, Path.GetFileName(component.SourcePath.Replace('\\', '/')));

    /// <summary>One merged edit per matched component; later rules override earlier ones for the same name.</summary>
    public static Edit[] Expand(IEnumerable<Rule> rules, IEnumerable<Component> components)
    {
        var result = new List<Edit>();
        var ruleList = rules.ToArray();
        foreach (var component in components)
        {
            var set = new SortedDictionary<string, string>(Names);
            var rename = new SortedDictionary<string, string>(Names);
            var remove = new SortedSet<string>(Names);
            var matched = false;
            foreach (var rule in ruleList.Where(r => Matches(r.Match, component)))
            {
                matched = true;
                foreach (var pair in rule.Rename) rename[pair.Key] = pair.Value;
                foreach (var pair in rule.Set) { set.Remove(pair.Key); set[pair.Key] = pair.Value; remove.Remove(pair.Key); }
                foreach (var name in rule.Remove) { remove.Add(name); set.Remove(name); }
            }
            if (!matched)
                continue;
            Validate(set, [.. remove], rename, component.Designator);
            result.Add(new Edit(component.SourcePath, component.UniqueId, component.Designator, set, [.. remove], rename));
        }
        return [.. result];
    }

    /// <summary>
    /// Changed rows of one edit against the component's current parameters, plus the effective edit (no-ops dropped).
    /// Rename of an absent name is a no-op (already renamed); onto an existing other name is a conflict.
    /// </summary>
    public static (Edit Effective, Row[] Rows) Diff(Edit edit, IReadOnlyDictionary<string, string> current)
    {
        var sheet = Path.GetFileName(edit.SourcePath.Replace('\\', '/'));
        var state = new SortedDictionary<string, string>(Names);
        // One rule for empty values: a present parameter always reads as a string (native null text -> ""),
        // so old=null in a row means "absent" (op add) and never "present but empty".
        foreach (var pair in current) state[pair.Key] = pair.Value ?? "";
        var rows = new List<Row>();
        var rename = new SortedDictionary<string, string>(Names);
        foreach (var pair in edit.Rename)
        {
            if (!state.TryGetValue(pair.Key, out var value))
                continue;
            if (state.ContainsKey(pair.Value))
                throw new BulkError("PARAMETER_RENAME_TARGET_EXISTS", $"{edit.Designator}: '{pair.Value}' already exists; cannot rename '{pair.Key}'");
            state.Remove(pair.Key);
            state[pair.Value] = value;
            rename[pair.Key] = pair.Value;
            rows.Add(new Row(sheet, edit.Designator, "rename", pair.Key, pair.Key, pair.Value));
        }
        var set = new SortedDictionary<string, string>(Names);
        foreach (var pair in edit.Set)
        {
            var had = state.TryGetValue(pair.Key, out var old);
            if (had && old == pair.Value)
                continue;
            set[pair.Key] = pair.Value;
            // An edit keeps the native name (edited in place), so the row shows that spelling.
            rows.Add(new Row(sheet, edit.Designator, had ? "edit" : "add", had ? state.Keys.First(k => Names.Equals(k, pair.Key)) : pair.Key, had ? old : null, pair.Value));
        }
        var remove = new List<string>();
        foreach (var name in edit.Remove)
            if (state.TryGetValue(name, out var old))
            {
                remove.Add(name);
                rows.Add(new Row(sheet, edit.Designator, "remove", name, old, null));
            }
        return (edit with { Set = set, Remove = [.. remove], Rename = rename }, [.. rows]);
    }

    public static bool HasChanges(Edit edit) => edit.Set.Count + edit.Remove.Length + edit.Rename.Count > 0;

    private static void Only(JsonElement value, string context, params string[] allowed)
    {
        var unknown = value.EnumerateObject().Select(p => p.Name).Where(n => !allowed.Contains(n, StringComparer.Ordinal)).ToArray();
        if (unknown.Length > 0)
            throw new BulkError("UNKNOWN_FIELDS", $"{context}: unknown field(s) {string.Join(", ", unknown)}; allowed {string.Join(", ", allowed)}");
    }

    private static string? Text(JsonElement value, string name) =>
        !value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null ? null
        : item.ValueKind == JsonValueKind.String ? item.GetString() : throw new BulkError("INVALID_FIELD_TYPE", name);

    private static SortedDictionary<string, string> Map(JsonElement value, string name)
    {
        var map = new SortedDictionary<string, string>(Names);
        if (!value.TryGetProperty(name, out var item))
            return map;
        if (item.ValueKind != JsonValueKind.Object)
            throw new BulkError("INVALID_FIELD_TYPE", name);
        foreach (var pair in item.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pair.Name))
                throw new BulkError("INVALID_PARAMETER_VALUE", pair.Name);
            map[pair.Name] = pair.Value.GetString()!;
        }
        return map;
    }

    private static string[] Strings(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
            ? value.EnumerateArray().Select(v => v.GetString()!).Distinct(Names).ToArray()
            : throw new BulkError("INVALID_FIELD_TYPE", name);
}
