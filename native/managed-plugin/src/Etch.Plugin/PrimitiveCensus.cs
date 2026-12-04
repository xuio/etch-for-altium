using System.Text.Json.Nodes;

namespace Etch.Plugin;

// Altium-free paging of a complete schematic primitive census. schematic.inspect returns at most
// one bounded page (5000 rows) per call; large sheets hold more, so callers that need every row
// (compile-transient cleanup, write readback) collect page after page and refuse anything that is
// not one consistent, complete pass over the same file.
internal static class PrimitiveCensus
{
    internal const int PageLimit = 5000;

    internal sealed record Outcome(JsonArray? Primitives, int Total, int Captured, int Pages, string? Reason)
    {
        internal bool Complete => Reason is null && Primitives is not null;
    }

    // fetch(offset, limit) returns one schematic.inspect result (primitive_count, sha256,
    // primitive_page.offset, primitives) or null when the page could not be read.
    internal static Outcome Collect(Func<int, int, JsonObject?> fetch, int pageLimit = PageLimit, int maxPages = 1000)
    {
        var rows = new JsonArray();
        var total = -1;
        string? sha = null;
        var pages = 0;
        Outcome Fail(string reason) => new(null, total, rows.Count, pages, reason);
        while (true)
        {
            if (pages >= maxPages)
                return Fail("too-many-pages");
            var page = fetch(rows.Count, pageLimit);
            pages++;
            if (page is null)
                return Fail("page-unavailable");
            var pageTotal = Int(page["primitive_count"]) ?? -1;
            if (pageTotal < 0)
                return Fail("total-unavailable");
            if (total >= 0 && pageTotal != total)
                return Fail("total-changed");
            total = pageTotal;
            var pageSha = page["sha256"]?.GetValue<string>();
            if (sha is not null && !string.Equals(pageSha, sha, StringComparison.OrdinalIgnoreCase))
                return Fail("file-changed");
            sha = pageSha;
            if (Int(page["primitive_page"]?["offset"]) is { } offset && offset != rows.Count)
                return Fail("page-offset-mismatch");
            if (page["primitives"] is not JsonArray items)
                return Fail("primitives-missing");
            if (items.Count > pageLimit)
                return Fail("page-overflow");
            if (items.Count == 0 && rows.Count < total)
                return Fail("page-empty");
            foreach (var item in items)
                rows.Add(item?.DeepClone());
            if (rows.Count > total)
                return Fail("overcount");
            if (rows.Count == total)
                return new(rows, total, rows.Count, pages, null);
        }
    }

    private static int? Int(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
