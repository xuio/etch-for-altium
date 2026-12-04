using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.Plugin;

// Table test for PrimitiveCensus (paged complete census of a schematic sheet). Prints the passed
// case names as JSON; any failure throws (non-zero exit).
var passed = new List<string>();
void Check(string name, bool result) { if (!result) throw new Exception("FAILED: " + name); passed.Add(name); }

// A fake schematic.inspect: `total` primitives, pages of at most `limit`, optional per-call tampering.
Func<int, int, JsonObject?> Sheet(int total, Func<int, JsonObject, JsonObject?>? tamper = null, List<(int, int)>? calls = null)
{
    var call = 0;
    return (offset, limit) =>
    {
        calls?.Add((offset, limit));
        var items = new JsonArray();
        for (var i = offset; i < Math.Min(total, offset + limit); i++)
            items.Add(new JsonObject { ["index"] = i, ["unique_id"] = "U" + i });
        var page = new JsonObject
        {
            ["primitive_count"] = total,
            ["sha256"] = "sha256:aa",
            ["primitive_page"] = new JsonObject { ["offset"] = offset, ["limit"] = limit, ["returned"] = items.Count },
            ["primitives"] = items
        };
        return tamper is null ? page : tamper(call++, page);
    };
}
bool InOrder(JsonArray rows) => rows.Select((row, i) => row!["index"]!.GetValue<int>() == i).All(ok => ok);

// A sheet of about 8k primitives (the large-board case): two pages, every row once, in native order.
var calls = new List<(int, int)>();
var big = PrimitiveCensus.Collect(Sheet(7931, calls: calls));
Check("large_sheet_complete", big.Complete && big.Total == 7931 && big.Captured == 7931 && big.Primitives!.Count == 7931);
Check("large_sheet_two_pages", big.Pages == 2 && calls.SequenceEqual(new[] { (0, 5000), (5000, 5000) }));
Check("large_sheet_in_order", InOrder(big.Primitives!));
Check("exact_page_one_call", PrimitiveCensus.Collect(Sheet(5000)) is { Complete: true, Pages: 1, Captured: 5000 });
Check("small_sheet_one_call", PrimitiveCensus.Collect(Sheet(12)) is { Complete: true, Pages: 1, Captured: 12 });
Check("empty_sheet_complete", PrimitiveCensus.Collect(Sheet(0)) is { Complete: true, Total: 0, Captured: 0 });
Check("small_pages", PrimitiveCensus.Collect(Sheet(23), pageLimit: 5) is { Complete: true, Pages: 5, Captured: 23 });

// Real failures stay refusals.
Check("total_changed_between_pages", PrimitiveCensus.Collect(Sheet(7931, (n, p) => { if (n == 1) p["primitive_count"] = 7932; return p; })).Reason == "total-changed");
Check("file_changed_between_pages", PrimitiveCensus.Collect(Sheet(7931, (n, p) => { if (n == 1) p["sha256"] = "sha256:bb"; return p; })).Reason == "file-changed");
Check("page_unavailable", PrimitiveCensus.Collect(Sheet(7931, (n, p) => n == 1 ? null : p)) is { Complete: false, Reason: "page-unavailable", Captured: 5000, Total: 7931 });
Check("short_page_is_not_complete", PrimitiveCensus.Collect(Sheet(7931, (n, p) => { if (n == 1) p["primitives"] = new JsonArray(); return p; })).Reason == "page-empty");
Check("missing_total", PrimitiveCensus.Collect(Sheet(10, (n, p) => { p.Remove("primitive_count"); return p; })).Reason == "total-unavailable");
Check("missing_rows", PrimitiveCensus.Collect(Sheet(10, (n, p) => { p.Remove("primitives"); return p; })).Reason == "primitives-missing");
Check("offset_mismatch", PrimitiveCensus.Collect(Sheet(7931, (n, p) => { if (n == 1) p["primitive_page"]!["offset"] = 0; return p; })).Reason == "page-offset-mismatch");
Check("overcount", PrimitiveCensus.Collect(Sheet(7931, (n, p) => { if (n == 1) ((JsonArray)p["primitives"]!).Add(new JsonObject { ["index"] = -1 }); return p; })).Reason == "overcount");
Check("page_overflow", PrimitiveCensus.Collect(Sheet(30, (n, p) => { ((JsonArray)p["primitives"]!).Add(new JsonObject()); return p; }), pageLimit: 3).Reason == "page-overflow");
Check("too_many_pages", PrimitiveCensus.Collect(Sheet(100), pageLimit: 1, maxPages: 10).Reason == "too-many-pages");
// The census owns copies: changing a fetched page afterwards does not change the result.
var pageRef = (JsonObject?)null;
var owned = PrimitiveCensus.Collect((o, l) => pageRef = Sheet(3)(o, l));
((JsonArray)pageRef!["primitives"]!)[0]!["index"] = 99;
Check("rows_are_copies", owned.Primitives![0]!["index"]!.GetValue<int>() == 0);

Console.WriteLine(JsonSerializer.Serialize(new { passed }));
