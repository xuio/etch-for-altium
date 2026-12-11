using System.IO;
using System.Text;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// Altium-free reader of the BOM table bom.validate reconciles: a CSV file (header row + rows) or etch's own
/// bom.export JSON (schema org.etch.bom), whose parts become rows. JSON columns are the part fields in snake_case
/// (designator, footprint, library_reference, source_library, description, fitted, ...), so the default semantic
/// column names match and column_map may name any of them.
/// </summary>
internal static class BomTableReader
{
    internal const string EtchBomSchema = "org.etch.bom";

    /// <summary>
    /// bom.validate reads CSV or etch's bom.export JSON only. A native Altium BOM document (.BomDoc), a spreadsheet
    /// or any other extension is refused before any parse with 422 BOM_FORMAT_UNSUPPORTED. The extension is taken
    /// after the last '/' or '\' so Windows paths behave the same on every host.
    /// </summary>
    internal static void RequireSupportedPath(string path)
    {
        var name = path[(path.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
        var dot = name.LastIndexOf('.');
        var extension = dot < 0 ? "" : name[dot..];
        if (extension.Length == 0 || extension.Equals(".csv", StringComparison.OrdinalIgnoreCase) || extension.Equals(".json", StringComparison.OrdinalIgnoreCase) || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
            return;
        throw new ApiException(422, "BOM_FORMAT_UNSUPPORTED", $"bom_path has extension '{extension}'; bom.validate reads CSV or etch JSON only: write the table with bom.export (format json, grouped=false, or csv) and pass that file");
    }

    internal static List<string[]> Read(string path) => Parse(File.ReadAllText(path), Path.GetExtension(path));

    internal static List<string[]> Parse(string text, string extension)
    {
        var trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith('{'))
            return ReadEtchJson(trimmed);
        return ReadCsv(text);
    }

    internal static List<string[]> ReadEtchJson(string text)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(text); }
        catch (JsonException error)
        {
            throw new ApiException(422, "BOM_JSON_INVALID", error.Message);
        }
        using (document)
        {
            var root = document.RootElement;
            var schema = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("schema", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (schema != EtchBomSchema || !root.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                throw new ApiException(422, "BOM_JSON_UNSUPPORTED", "A JSON BOM must be etch's bom.export JSON (schema org.etch.bom with a parts array); other BOMs go in as CSV.", new
                {
                    schema,
                    accepted_schema = EtchBomSchema
                });
            // bom.export grouped=true writes the rows into groups and leaves parts empty; that is not a per-part table.
            if (parts.GetArrayLength() == 0 && root.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array && groups.GetArrayLength() > 0)
                throw new ApiException(422, "BOM_JSON_UNSUPPORTED", "This bom.export JSON is grouped (empty parts, rows in groups); bom.validate needs one row per part. Export with grouped=false.", new
                {
                    schema,
                    groups = groups.GetArrayLength(),
                    export_with = new { grouped = false }
                });
            var headers = new List<string>();
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var cells = new List<Dictionary<int, string>>();
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                    throw new ApiException(422, "BOM_JSON_INVALID", "Every entry of parts must be an object.");
                var row = new Dictionary<int, string>();
                foreach (var field in part.EnumerateObject())
                {
                    string? cell = field.Value.ValueKind switch
                    {
                        JsonValueKind.String => field.Value.GetString(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Number => field.Value.GetRawText(),
                        _ => null
                    };
                    if (cell is null)
                        continue;
                    var header = SnakeCase(field.Name);
                    if (!index.TryGetValue(header, out var column))
                    {
                        column = headers.Count;
                        index[header] = column;
                        headers.Add(header);
                    }
                    row[column] = cell.Trim();
                }
                cells.Add(row);
            }
            var rows = new List<string[]> { headers.ToArray() };
            foreach (var row in cells)
                rows.Add([.. Enumerable.Range(0, headers.Count).Select(column => row.GetValueOrDefault(column, ""))]);
            return rows;
        }
    }

    /// <summary>libraryReference / LibraryReference / library_reference -> library_reference.</summary>
    internal static string SnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_' && !char.IsUpper(name[i - 1]))
                    builder.Append('_');
                builder.Append(char.ToLowerInvariant(c));
            }
            else
                builder.Append(c);
        }
        return builder.ToString();
    }

    internal static List<string[]> ReadCsv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (c == '"')
                    quoted = false;
                else
                    field.Append(c);
            }
            else if (c == '"')
                quoted = true;
            else if (c == ',')
            {
                row.Add(field.ToString().Trim());
                field.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                row.Add(field.ToString().Trim());
                field.Clear();
                rows.Add([.. row]);
                row.Clear();
            }
            else
                field.Append(c);
        }
        if (quoted)
            throw new ApiException(422, "BOM_CSV_INVALID", "Unterminated quoted field.");
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString().Trim());
            rows.Add([.. row]);
        }
        return rows;
    }
}
