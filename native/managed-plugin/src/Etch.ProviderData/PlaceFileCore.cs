using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Pure core of pcb.placement.from_file.plan (Altium's Place From File). Parses a pick-and-place file (Altium's
/// Pick Place CSV as etch's pick-place output writes it, Altium's legacy aligned text table, or a plain
/// designator,x,y[,rotation][,side] CSV) and turns it into a per-component delta plan against the board's poses. Units must
/// be explicit and agree (column suffix, 'Units used:' line, value suffix, units parameter). Anchor: Ref X/Y or plain x/y
/// address the component origin; Center-X/Y or Mid X/Y address the component centre as Altium computes it: the midpoint of
/// the bounding box of the component's pad centres (pad_centers_nm; silk, courtyard, bodies and pad sizes do not count;
/// a component without pads falls back to center_nm), and
/// a rotation then turns the origin about that centre. A row is unchanged when it matches within half its last printed
/// digit. Unknown, duplicate and locked-and-moved designators are refused (listed; applicable only with skip_refused).</summary>
public static class PlaceFileCore
{
    public const string PlanSchema = "org.etch.pcb-placement-from-file-plan";
    const int MaxRows = 100_000;
    const long NmPerMm = 1_000_000;
    const long NmPerMil = 25_400;

    public sealed class PlaceFileException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    public sealed record Row(int Line, string Designator, long X, long Y, long PositionTolerance, long? Rotation, long RotationTolerance, string? Side);

    public sealed record Parsed(string Format, string Units, string Anchor, IReadOnlyList<Row> Rows);

    public static JsonObject Plan(JsonObject input)
    {
        var native = Sha(input, "native_sha256");
        var fileSha = Sha(input, "file_sha256");
        var text = input["text"]?.GetValue<string>() ?? throw new PlaceFileException("PLACEFILE_INPUT_INVALID", "text missing");
        var parsed = Parse(text, input["units"]?.GetValue<string>(), input["anchor"]?.GetValue<string>() ?? "auto");
        var skip = input["skip_refused"]?.GetValue<bool>() ?? false;
        var board = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var component in (input["components"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = component["designator"]?.GetValue<string>() ?? "";
            if (!board.TryGetValue(name, out var list))
                board[name] = list = [];
            list.Add(component);
        }
        var counts = parsed.Rows.GroupBy(row => row.Designator, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var moves = new JsonArray();
        var refused = new JsonArray();
        var unchanged = 0;
        foreach (var row in parsed.Rows)
        {
            string? reason = null;
            JsonObject? move = null;
            if (counts[row.Designator] > 1)
                reason = "duplicate_in_file";
            else if (!board.TryGetValue(row.Designator, out var found))
                reason = "unknown_designator";
            else if (found.Count > 1)
                reason = "duplicate_on_board";
            else
                (move, reason) = Delta(row, found[0], parsed.Anchor);
            if (reason is not null)
                refused.Add(new JsonObject { ["designator"] = row.Designator, ["line"] = row.Line, ["reason"] = reason });
            else if (move is null)
                unchanged++;
            else
                moves.Add(move);
        }
        var named = new HashSet<string>(parsed.Rows.Select(row => row.Designator), StringComparer.Ordinal);
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = 1,
            ["native_sha256"] = native,
            ["file_sha256"] = fileSha,
            ["format"] = parsed.Format,
            ["units"] = parsed.Units,
            ["anchor"] = parsed.Anchor,
            ["rows"] = parsed.Rows.Count,
            ["moves"] = moves,
            ["unchanged"] = unchanged,
            ["refused"] = refused,
            ["not_in_file"] = board.Keys.Count(name => !named.Contains(name)),
            ["skip_refused"] = skip,
            ["applicable"] = refused.Count == 0 || skip
        };
        plan["plan_hash"] = PlanHash(plan);
        return plan;
    }

    public static string PlanHash(JsonObject plan)
    {
        var body = new JsonObject();
        foreach (var field in new[] { "schema", "version", "native_sha256", "file_sha256", "anchor", "units", "moves", "applicable" })
            body[field] = plan[field]?.DeepClone();
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString()))).ToLowerInvariant();
    }

    /// <summary>Returns (null, null) for an unchanged row, (move, null) for a change, (null, reason) for a refusal.</summary>
    static (JsonObject?, string?) Delta(Row row, JsonObject component, string anchor)
    {
        var at = Pair(component, "at_nm") ?? throw new PlaceFileException("PLACEFILE_INPUT_INVALID", row.Designator + ": at_nm missing");
        var rotation = component["rotation_udeg"]?.GetValue<long>() ?? 0;
        var side = component["side"]?.GetValue<string>() ?? "top";
        var locked = component["locked"]?.GetValue<bool>() ?? false;
        var center = anchor == "center" ? Center(component) : at;
        if (center is null)
            return (null, "center_unknown");
        var targetRotation = row.Rotation ?? rotation;
        var targetSide = row.Side ?? side;
        var positionSame = Math.Abs(row.X - center.Value.X) <= row.PositionTolerance && Math.Abs(row.Y - center.Value.Y) <= row.PositionTolerance;
        var rotationSame = row.Rotation is null || CircularDistance(targetRotation, rotation) <= row.RotationTolerance;
        if (positionSame && rotationSame && targetSide == side)
            return (null, null);
        if (locked)
            return (null, "locked");
        var toRotation = rotationSame ? rotation : targetRotation;
        (long X, long Y) to;
        if (anchor == "origin")
            to = positionSame ? at : (row.X, row.Y);
        else
        {
            var offset = (X: center.Value.X - at.X, Y: center.Value.Y - at.Y);
            if (targetSide != side && (Math.Abs(offset.X) > 1 || Math.Abs(offset.Y) > 1))
                return (null, "center_anchor_side_change");
            var goal = positionSame ? center.Value : (row.X, row.Y);
            var turn = (toRotation - rotation) / 1_000_000d * Math.PI / 180d;
            var cos = Math.Cos(turn);
            var sin = Math.Sin(turn);
            to = (goal.X - (long)Math.Round(offset.X * cos - offset.Y * sin), goal.Y - (long)Math.Round(offset.X * sin + offset.Y * cos));
        }
        return (new JsonObject
        {
            ["designator"] = row.Designator,
            ["line"] = row.Line,
            ["from"] = Pose(at, rotation, side),
            ["to"] = Pose(to, toRotation, targetSide)
        }, null);
    }

    static JsonObject Pose((long X, long Y) at, long rotation, string side) =>
        new() { ["at_nm"] = new JsonArray(at.X, at.Y), ["rotation_udeg"] = rotation, ["side"] = side };

    static long CircularDistance(long a, long b)
    {
        const long full = 360_000_000;
        var d = ((a - b) % full + full) % full;
        return Math.Min(d, full - d);
    }

    /// <summary>Altium's Pick Place centre: the midpoint of the bounding box of the pad centres (live, Altium 26: SOT-23-5
    /// centre = reference point, USB-C receptacle centre = midpoint of its outermost pad centres, not of the pad extents or
    /// the selection rectangle). Falls back to center_nm for a component without pads.</summary>
    public static (long X, long Y)? Center(JsonObject component)
    {
        if (component["pad_centers_nm"] is not JsonArray { Count: > 0 } pads)
            return Pair(component, "center_nm");
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        foreach (var pad in pads)
        {
            if (pad is not JsonArray { Count: 2 } point)
                throw new PlaceFileException("PLACEFILE_INPUT_INVALID", "pad_centers_nm entries must be [x, y].");
            var (x, y) = (point[0]!.GetValue<long>(), point[1]!.GetValue<long>());
            (minX, maxX, minY, maxY) = (Math.Min(minX, x), Math.Max(maxX, x), Math.Min(minY, y), Math.Max(maxY, y));
        }
        return (minX + (maxX - minX) / 2, minY + (maxY - minY) / 2);
    }

    static (long X, long Y)? Pair(JsonObject component, string name) =>
        component[name] is JsonArray { Count: 2 } value ? (value[0]!.GetValue<long>(), value[1]!.GetValue<long>()) : null;

    static string Sha(JsonObject input, string name)
    {
        var value = input[name]?.GetValue<string>() ?? "";
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(Uri.IsHexDigit))
            throw new PlaceFileException("PLACEFILE_INPUT_INVALID", name + " must be sha256:<64 hex>.");
        return value.ToLowerInvariant();
    }

    // ---- parsing ----

    enum Field { Designator, RefX, RefY, CenterX, CenterY, PlainX, PlainY, Rotation, Side }

    public static Parsed Parse(string text, string? unitsParameter, string anchorParameter)
    {
        if (unitsParameter is not (null or "mm" or "mil"))
            throw new PlaceFileException("PLACEFILE_INPUT_INVALID", "units must be mm or mil.");
        if (anchorParameter is not ("auto" or "origin" or "center"))
            throw new PlaceFileException("PLACEFILE_INPUT_INVALID", "anchor must be auto, origin or center.");
        var lines = text.TrimStart('﻿').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string? declared = null;
        var preamble = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Contains("Pick and Place", StringComparison.OrdinalIgnoreCase) || line.StartsWith("File Design Information", StringComparison.OrdinalIgnoreCase))
                preamble = true;
            if (line.TrimStart().StartsWith("Units used:", StringComparison.OrdinalIgnoreCase))
                declared = UnitWord(line[(line.IndexOf(':') + 1)..].Trim()) ?? throw new PlaceFileException("PLACEFILE_UNITS_UNKNOWN", "Unrecognized 'Units used:' line: " + line.Trim());
            var delimiter = line.Contains(',') ? ',' : line.Contains('\t') ? '\t' : ' ';
            var headers = delimiter == ' ' ? AlignedHeader(line) : Split(line, delimiter).Select(cell => (Name: cell, Start: 0)).ToList();
            var map = new Dictionary<Field, int>();
            var suffixUnits = new List<string>();
            for (var column = 0; column < headers.Count; column++)
            {
                var (key, unit) = HeaderKey(headers[column].Name);
                if (unit is not null)
                    suffixUnits.Add(unit);
                if (FieldOf(key) is { } field && !map.ContainsKey(field))
                    map[field] = column;
            }
            if (!map.ContainsKey(Field.Designator) || !(map.ContainsKey(Field.RefX) || map.ContainsKey(Field.CenterX) || map.ContainsKey(Field.PlainX)))
                continue;
            var altium = preamble || map.ContainsKey(Field.RefX) || map.ContainsKey(Field.CenterX);
            var anchor = anchorParameter switch
            {
                "origin" => map.ContainsKey(Field.RefX) || map.ContainsKey(Field.PlainX) ? "origin" : null,
                "center" => map.ContainsKey(Field.CenterX) ? "center" : null,
                _ => map.ContainsKey(Field.RefX) ? "origin" : map.ContainsKey(Field.CenterX) ? "center" : "origin"
            } ?? throw new PlaceFileException("PLACEFILE_ANCHOR_UNAVAILABLE", "The file has no " + anchorParameter + " columns.");
            var (xField, yField) = anchor == "center" ? (Field.CenterX, Field.CenterY) : map.ContainsKey(Field.RefX) ? (Field.RefX, Field.RefY) : (Field.PlainX, Field.PlainY);
            if (!map.ContainsKey(yField))
                throw new PlaceFileException("PLACEFILE_HEADER_NOT_FOUND", "The header has an X column without its Y column.");
            var units = new HashSet<string>(suffixUnits);
            if (declared is not null) units.Add(declared);
            if (unitsParameter is not null) units.Add(unitsParameter);
            var rows = new List<Row>();
            var valueUnits = new HashSet<string>();
            for (var next = index + 1; next < lines.Length; next++)
            {
                if (string.IsNullOrWhiteSpace(lines[next]))
                    continue;
                var cells = delimiter == ' ' ? AlignedCells(lines[next], headers) : Split(lines[next], delimiter);
                string Cell(Field field) => map.TryGetValue(field, out var column) && column < cells.Count ? cells[column] : "";
                var designator = Cell(Field.Designator);
                if (designator.Length == 0)
                    continue;
                if (rows.Count == MaxRows)
                    throw new PlaceFileException("PLACEFILE_TOO_LARGE", "More than " + MaxRows + " rows.");
                var (x, xDigits, xUnit) = Number(Cell(xField), next + 1);
                var (y, yDigits, yUnit) = Number(Cell(yField), next + 1);
                foreach (var unit in new[] { xUnit, yUnit })
                    if (unit is not null) valueUnits.Add(unit);
                long? rotation = null;
                var rotationDigits = 0;
                if (Cell(Field.Rotation) is { Length: > 0 } rotationText)
                {
                    var (degrees, digits, _) = Number(rotationText, next + 1);
                    rotation = (long)Math.Round((((double)degrees % 360d) + 360d) % 360d * 1_000_000d);
                    rotation %= 360_000_000;
                    rotationDigits = digits;
                }
                var sideText = Cell(Field.Side);
                var side = sideText.Length == 0 ? null : SideWord(sideText) ?? throw new PlaceFileException("PLACEFILE_VALUE_INVALID", "line " + (next + 1) + ": side '" + sideText + "' is not top/bottom.");
                // PositionTolerance carries the printed decimals until the units are known. Only Altium's own export
                // rounds positions, so only it gets the half-last-digit tolerance; a plain CSV is an exact target.
                rows.Add(new Row(next + 1, designator, Scaled(x), Scaled(y), altium ? Math.Min(xDigits, yDigits) : 9, rotation,
                    altium ? Math.Max(1, Half(rotationDigits, 1_000_000)) : 1, side));
            }
            units.UnionWith(valueUnits);
            if (units.Count == 0)
                throw new PlaceFileException("PLACEFILE_UNITS_UNKNOWN", "The file does not state its units; pass units mm or mil.");
            if (units.Count > 1)
                throw new PlaceFileException("PLACEFILE_UNITS_CONFLICT", "The file and parameters state different units: " + string.Join(", ", units.Order()));
            var resolved = units.Single();
            var scale = resolved == "mm" ? NmPerMm : NmPerMil;
            var final = rows.Select(row => row with
            {
                X = (long)Math.Round(row.X / 1e9m * scale),
                Y = (long)Math.Round(row.Y / 1e9m * scale),
                PositionTolerance = Math.Max(1, Half((int)row.PositionTolerance, scale))
            }).ToList();
            return new Parsed(altium ? "altium-pick-place" : "plain-csv", resolved, anchor, final);
        }
        throw new PlaceFileException("PLACEFILE_HEADER_NOT_FOUND", "No header row with a designator and X/Y columns.");
    }

    // Values are carried as value * 1e9 (exact for up to 9 decimals) until the units are resolved.
    static long Scaled(decimal value) => (long)Math.Round(value * 1_000_000_000m);

    static long Half(int digits, long unit) => (long)Math.Round(0.5m * unit / (decimal)Math.Pow(10, digits));

    static (decimal Value, int Digits, string? Unit) Number(string text, int line)
    {
        var value = text.Trim();
        string? unit = null;
        foreach (var (suffix, word) in new[] { ("mils", "mil"), ("mil", "mil"), ("mm", "mm") })
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                unit = word;
                value = value[..^suffix.Length].Trim();
                break;
            }
        if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
            throw new PlaceFileException("PLACEFILE_VALUE_INVALID", "line " + line + ": '" + text + "' is not a number.");
        var dot = value.IndexOf('.');
        return (number, dot < 0 ? 0 : value.Length - dot - 1, unit);
    }

    static (string Key, string? Unit) HeaderKey(string header)
    {
        var name = header.Trim().Trim('"').Trim();
        string? unit = null;
        var open = name.LastIndexOf('(');
        if (open >= 0 && name.EndsWith(')'))
        {
            unit = UnitWord(name[(open + 1)..^1]);
            name = name[..open];
        }
        var key = new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return (key, unit);
    }

    static Field? FieldOf(string key) => key switch
    {
        "designator" or "refdes" or "reference" or "ref" or "designators" => Field.Designator,
        "refx" or "referencex" => Field.RefX,
        "refy" or "referencey" => Field.RefY,
        "centerx" or "centrex" or "midx" => Field.CenterX,
        "centery" or "centrey" or "midy" => Field.CenterY,
        "x" or "posx" or "locationx" => Field.PlainX,
        "y" or "posy" or "locationy" => Field.PlainY,
        "rotation" or "rot" or "angle" => Field.Rotation,
        "side" or "layer" or "tb" => Field.Side,
        _ => null
    };

    static string? UnitWord(string text) => text.Trim().ToLowerInvariant() switch
    {
        "mm" or "metric" or "millimeter" or "millimeters" => "mm",
        "mil" or "mils" or "imperial" => "mil",
        _ => null
    };

    static string? SideWord(string text) => text.Trim().ToLowerInvariant() switch
    {
        "t" or "top" or "toplayer" or "top layer" => "top",
        "b" or "bottom" or "bottomlayer" or "bottom layer" => "bottom",
        _ => null
    };

    static List<string> Split(string line, char delimiter)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == delimiter) { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(ch);
        }
        cells.Add(cell.ToString().Trim());
        return cells;
    }

    /// <summary>Altium's legacy aligned text table: single-space separated names where 'X'/'Y' join the word before
    /// (Mid X, Ref Y, ...); each column starts where its name starts.</summary>
    static List<(string Name, int Start)> AlignedHeader(string line)
    {
        var tokens = new List<(string Name, int Start)>();
        var i = 0;
        while (i < line.Length)
        {
            if (line[i] == ' ') { i++; continue; }
            var start = i;
            while (i < line.Length && line[i] != ' ') i++;
            var word = line[start..i];
            if (tokens.Count > 0 && HeaderKey(word).Key is "x" or "y" && FieldOf(HeaderKey(tokens[^1].Name + word).Key) is not null)
                tokens[^1] = (tokens[^1].Name + " " + word, tokens[^1].Start);
            else
                tokens.Add((word, start));
        }
        return tokens;
    }

    static List<string> AlignedCells(string line, List<(string Name, int Start)> headers)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == headers.Count)
            return words.ToList();
        var cells = new List<string>();
        for (var column = 0; column < headers.Count; column++)
        {
            var start = headers[column].Start;
            var end = column + 1 < headers.Count ? headers[column + 1].Start : line.Length;
            cells.Add(start >= line.Length ? "" : line[start..Math.Min(end, line.Length)].Trim());
        }
        return cells;
    }
}
