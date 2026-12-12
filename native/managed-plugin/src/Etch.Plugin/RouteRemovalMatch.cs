using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>ROUTEW1G (review routew1 MEDIUM-3): which native copper pieces each removed route member takes. Kept
/// members first reserve their exact native; each removed member then takes ONE exact, unreserved native (duplicates:
/// one each); a member with no exact native (a merged canonical member) falls back to every unreserved native it
/// covers that no kept member covers. An empty entry means not found (ROUTE_MEMBER_NOT_FOUND). Altium-free, so
/// PluginCoreTests runs it.</summary>
internal static class RouteRemovalMatch
{
    internal static List<int>[] Match(IReadOnlyList<JsonElement> remove, IReadOnlyList<JsonElement> kept, IReadOnlyList<JsonObject> natives,
        Func<JsonElement, JsonObject, bool> covers, long grid)
    {
        var taken = new bool[natives.Count];
        bool Exact(JsonElement member, JsonObject native) => covers(member, native) && (Kind(member) != "track" || SameEnds(member, native, grid));
        int First(JsonElement member)
        {
            for (var index = 0; index < natives.Count; index++)
                if (!taken[index] && Exact(member, natives[index]))
                    return index;
            return -1;
        }
        foreach (var member in kept)
            if (First(member) is var index and >= 0)
                taken[index] = true;
        var keptCovers = natives.Select(native => kept.Any(member => covers(member, native))).ToArray();
        var result = remove.Select(_ => new List<int>()).ToArray();
        var pending = new List<int>();
        for (var row = 0; row < remove.Count; row++)
        {
            if (First(remove[row]) is var index and >= 0)
            {
                taken[index] = true;
                result[row].Add(index);
            }
            else
                pending.Add(row);
        }
        foreach (var row in pending)
            for (var index = 0; index < natives.Count; index++)
                if (!taken[index] && !keptCovers[index] && covers(remove[row], natives[index]))
                {
                    taken[index] = true;
                    result[row].Add(index);
                }
        return result;
    }

    private static string? Kind(JsonElement member) =>
        member.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;

    private static bool SameEnds(JsonElement member, JsonObject native, long grid)
    {
        (long X, long Y) P(string name) => (member.GetProperty(name)[0].GetInt64(), member.GetProperty(name)[1].GetInt64());
        (long X, long Y) Q(string name) => (native[name]![0]!.GetValue<long>(), native[name]![1]!.GetValue<long>());
        bool Near((long X, long Y) a, (long X, long Y) b) => Math.Abs(a.X - b.X) <= grid && Math.Abs(a.Y - b.Y) <= grid;
        var (a, b, c, d) = (P("start_nm"), P("end_nm"), Q("start_nm"), Q("end_nm"));
        return (Near(a, c) && Near(b, d)) || (Near(a, d) && Near(b, c));
    }
}
