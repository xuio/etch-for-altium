using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// fpga.pins.compare: vendor pin-constraint file versus the compiled schematic. Pure: no Altium.
/// <para>Parsers read the pin assignments of four vendor formats as plain text (no Tcl evaluation, no variables,
/// no loops): AMD/Xilinx XDC (<c>set_property PACKAGE_PIN</c> and <c>-dict</c>), Microchip PDC (<c>set_io</c>),
/// Gowin CST (<c>IO_LOC</c>/<c>IO_PORT</c>) and Lattice LPF (<c>LOCATE COMP ... SITE</c>/<c>IOBUF PORT</c>).</para>
/// <para>Port-to-net rule, first hit wins: (1) the caller's <c>net_map</c> entry for the exact port name, used alone;
/// (2) the port name itself; (3) for a bus element <c>name[n]</c> the Altium bus-member net <c>name</c>+<c>n</c>.
/// Names compare case-insensitively (Altium net identifiers are case-insensitive); a match that differs only in case
/// is reported with <c>case_differs</c>. Pin numbers compare case-insensitively after trimming.</para>
/// </summary>
public static class FpgaPinCompareCore
{
    public const string Schema = "org.etch.fpga-pin-compare";
    public const string Version = "1.0.0";
    public static readonly string[] Formats = ["xdc", "pdc", "cst", "lpf"];

    /// <summary>The format named by the caller, else the file extension; null when neither is a known format.</summary>
    public static string? FormatFor(string path, string? format)
    {
        var value = (string.IsNullOrWhiteSpace(format) ? Path.GetExtension(path).TrimStart('.') : format).Trim().ToLowerInvariant();
        return Formats.Contains(value) ? value : null;
    }

    /// <summary>Pin assignments of one constraint file: {format, assignments[{port,pin,io_standard,line}], io_standards, notes}.</summary>
    public static JsonObject Parse(string text, string format)
    {
        var assignments = new List<(string Port, string Pin, int Line)>();
        var standards = new Dictionary<string, string>(StringComparer.Ordinal);
        var notes = new JsonArray();
        foreach (var (statement, line) in Statements(text, format))
        {
            switch (format)
            {
                case "xdc": Xdc(statement, line, assignments, standards, notes); break;
                case "pdc": Pdc(statement, line, assignments, standards, notes); break;
                case "cst": Cst(statement, line, assignments, standards, notes); break;
                case "lpf": Lpf(statement, line, assignments, standards, notes); break;
                default: throw new ArgumentException("Unknown constraint format: " + format);
            }
        }
        return new JsonObject
        {
            ["format"] = format,
            ["assignments"] = new JsonArray(assignments.Select(row => (JsonNode?)new JsonObject
            {
                ["port"] = row.Port,
                ["pin"] = row.Pin,
                ["io_standard"] = standards.TryGetValue(row.Port, out var standard) ? standard : null,
                ["line"] = row.Line
            }).ToArray()),
            ["notes"] = notes
        };
    }

    /// <summary>
    /// Compares parsed assignments with the FPGA part's schematic pins. A pin row is
    /// {pin, pin_name, net, kind}; kind is signal, power or unconnected.
    /// </summary>
    public static JsonObject Compare(string designator, JsonObject constraints, JsonArray schematicPins, JsonObject? netMap)
    {
        var map = (netMap ?? new JsonObject()).ToDictionary(pair => pair.Key, pair => pair.Value?.GetValue<string>() ?? "", StringComparer.Ordinal);
        var pins = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in schematicPins.OfType<JsonObject>())
        {
            var number = (row["pin"]?.GetValue<string>() ?? "").Trim();
            if (number.Length > 0 && !pins.ContainsKey(number))
                pins[number] = row;
        }
        var conflicts = new JsonArray();
        var byPin = new Dictionary<string, (string Port, string? Standard, int Line)>(StringComparer.OrdinalIgnoreCase);
        var portPins = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in constraints["assignments"]!.AsArray().OfType<JsonObject>())
        {
            var port = row["port"]!.GetValue<string>();
            var pin = row["pin"]!.GetValue<string>().Trim();
            var line = row["line"]?.GetValue<int>() ?? 0;
            if (!portPins.TryGetValue(port, out var list))
                portPins[port] = list = [];
            if (!list.Contains(pin, StringComparer.OrdinalIgnoreCase))
                list.Add(pin);
            if (byPin.TryGetValue(pin, out var prior) && prior.Port != port)
            {
                conflicts.Add(new JsonObject { ["kind"] = "pin-assigned-twice", ["pin"] = pin, ["ports"] = new JsonArray(prior.Port, port), ["line"] = line });
                continue;
            }
            byPin[pin] = (port, row["io_standard"]?.GetValue<string>(), line);
        }
        foreach (var (port, list) in portPins.Where(pair => pair.Value.Count > 1).OrderBy(pair => pair.Key, StringComparer.Ordinal))
            conflicts.Add(new JsonObject { ["kind"] = "port-on-several-pins", ["port"] = port, ["pins"] = new JsonArray(list.Select(pin => (JsonNode?)pin).ToArray()) });

        // Where each schematic signal net sits on the FPGA part (for the "port is on pin X instead" hint).
        var netPins = pins.Values.Where(row => Kind(row) == "signal")
            .GroupBy(row => row["net"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => row["pin"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray(), StringComparer.OrdinalIgnoreCase);

        var rows = new List<JsonObject>();
        int matched = 0, mismatched = 0, constraintOnly = 0, schematicOnly = 0;
        foreach (var (pin, assignment) in byPin)
        {
            var candidates = Candidates(assignment.Port, map);
            pins.TryGetValue(pin, out var schematic);
            var row = new JsonObject
            {
                ["pin"] = schematic?["pin"]?.GetValue<string>() ?? pin,
                ["pin_name"] = schematic?["pin_name"]?.GetValue<string>(),
                ["port"] = assignment.Port,
                ["expected_nets"] = new JsonArray(candidates.Select(c => (JsonNode?)c.Net).ToArray()),
                ["schematic_net"] = schematic?["net"]?.GetValue<string>(),
                ["io_standard"] = assignment.Standard,
                ["line"] = assignment.Line
            };
            if (schematic is null || Kind(schematic) == "unconnected")
            {
                row["status"] = "constraint-only";
                row["reason"] = schematic is null ? "pin-not-on-part" : "pin-unconnected";
                constraintOnly++;
            }
            else
            {
                var net = schematic["net"]?.GetValue<string>() ?? "";
                var hit = candidates.FirstOrDefault(c => string.Equals(c.Net, net, StringComparison.OrdinalIgnoreCase));
                if (hit.Net is not null)
                {
                    row["status"] = "matched";
                    row["rule"] = hit.Rule;
                    row["case_differs"] = !string.Equals(hit.Net, net, StringComparison.Ordinal);
                    matched++;
                }
                else
                {
                    row["status"] = "mismatch";
                    row["schematic_net_kind"] = Kind(schematic);
                    var elsewhere = candidates.Select(c => netPins.GetValueOrDefault(c.Net)).FirstOrDefault(found => found is { Length: > 0 });
                    row["schematic_pins_for_port"] = new JsonArray((elsewhere ?? []).Select(value => (JsonNode?)value).ToArray());
                    mismatched++;
                }
            }
            rows.Add(row);
        }
        int power = 0, unconnected = 0;
        foreach (var (pin, schematic) in pins)
        {
            if (byPin.ContainsKey(pin))
                continue;
            switch (Kind(schematic))
            {
                case "power": power++; continue;
                case "unconnected": unconnected++; continue;
            }
            var net = schematic["net"]?.GetValue<string>() ?? "";
            var ports = byPin.Where(pair => Candidates(pair.Value.Port, map).Any(c => string.Equals(c.Net, net, StringComparison.OrdinalIgnoreCase)))
                .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
            rows.Add(new JsonObject
            {
                ["pin"] = schematic["pin"]?.GetValue<string>() ?? pin,
                ["pin_name"] = schematic["pin_name"]?.GetValue<string>(),
                ["port"] = null,
                ["expected_nets"] = new JsonArray(),
                ["schematic_net"] = net,
                ["status"] = "schematic-only",
                ["constraint_pins_for_net"] = new JsonArray(ports.Select(value => (JsonNode?)value).ToArray())
            });
            schematicOnly++;
        }
        rows.Sort((left, right) => PinOrder(left["pin"]!.GetValue<string>(), right["pin"]!.GetValue<string>()));
        var clean = mismatched == 0 && constraintOnly == 0 && schematicOnly == 0 && conflicts.Count == 0;
        return new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["designator"] = designator,
            ["format"] = constraints["format"]?.GetValue<string>(),
            ["status"] = clean ? "match" : "mismatch",
            ["summary"] = new JsonObject
            {
                ["assignments"] = byPin.Count,
                ["matched"] = matched,
                ["mismatch"] = mismatched,
                ["constraint_only"] = constraintOnly,
                ["schematic_only"] = schematicOnly,
                ["conflicts"] = conflicts.Count,
                ["power_pins"] = power,
                ["unconnected_pins"] = unconnected,
                ["part_pins"] = pins.Count
            },
            ["pins"] = new JsonArray(rows.Where(row => row["status"]!.GetValue<string>() != "matched").Select(row => (JsonNode?)row).ToArray()),
            ["matched_pins"] = new JsonArray(rows.Where(row => row["status"]!.GetValue<string>() == "matched").Select(row => (JsonNode?)row).ToArray()),
            ["conflicts"] = conflicts,
            ["notes"] = constraints["notes"]?.DeepClone() ?? new JsonArray(),
            ["mapping_rule"] = "net_map[port] alone if given; else port, then name[n] -> name+n; case-insensitive (case_differs flags a case-only difference)"
        };
    }

    public static string Sha256(string text) => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string Kind(JsonObject row) => row["kind"]?.GetValue<string>() ?? "signal";

    private static List<(string Net, string Rule)> Candidates(string port, Dictionary<string, string> map)
    {
        if (map.TryGetValue(port, out var mapped) && mapped.Length > 0)
            return [(mapped, "net-map")];
        var result = new List<(string, string)> { (port, "exact") };
        var bus = Regex.Match(port, @"^(.*?)\[(\d+)\]$");
        if (bus.Success)
            result.Add((bus.Groups[1].Value + bus.Groups[2].Value, "bus-index"));
        return result;
    }

    /// <summary>Ball names (A1, AB12) sort by letters then number; plain numbers numerically.</summary>
    private static int PinOrder(string left, string right)
    {
        static (string, long, string) Key(string value)
        {
            var match = Regex.Match(value, @"^([A-Za-z]*)(\d+)(.*)$");
            return match.Success && long.TryParse(match.Groups[2].Value, out var number)
                ? (match.Groups[1].Value.ToUpperInvariant(), number, match.Groups[3].Value)
                : (value.ToUpperInvariant(), -1, "");
        }
        var (la, ln, lr) = Key(left);
        var (ra, rn, rr) = Key(right);
        var order = la.Length.CompareTo(ra.Length);
        if (order == 0) order = string.CompareOrdinal(la, ra);
        if (order == 0) order = ln.CompareTo(rn);
        if (order == 0) order = string.CompareOrdinal(lr, rr);
        return order == 0 ? string.CompareOrdinal(left, right) : order;
    }

    /// <summary>Statements with their first line: comments removed, Tcl continuations joined, ';' splits.</summary>
    private static IEnumerable<(string Text, int Line)> Statements(string text, string format)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var current = new StringBuilder();
        var start = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = StripComment(lines[index], format);
            var continued = format is "xdc" or "pdc" && line.TrimEnd().EndsWith('\\');
            if (continued)
                line = line.TrimEnd()[..^1];
            if (current.Length == 0)
                start = index + 1;
            current.Append(line).Append(' ');
            if (continued)
                continue;
            foreach (var part in SplitStatements(current.ToString()))
                if (part.Trim().Length > 0)
                    yield return (part.Trim(), start);
            current.Clear();
        }
        if (current.ToString().Trim().Length > 0)
            yield return (current.ToString().Trim(), start);
    }

    private static string StripComment(string line, string format)
    {
        var inQuote = false;
        for (var index = 0; index < line.Length; index++)
        {
            var c = line[index];
            if (c == '"') inQuote = !inQuote;
            if (inQuote) continue;
            if (c == '/' && index + 1 < line.Length && line[index + 1] == '/' && format is "cst" or "lpf")
                return line[..index];
            // Tcl/LPF '#': a comment at a command start (line start or after ';').
            if (c == '#' && format is not "cst" && line[..index].TrimEnd() is var before && (before.Length == 0 || before.EndsWith(';')))
                return line[..index];
        }
        return line;
    }

    private static IEnumerable<string> SplitStatements(string text)
    {
        var depth = 0;
        var inQuote = false;
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c == '"') inQuote = !inQuote;
            else if (!inQuote && c is '{' or '[') depth++;
            else if (!inQuote && c is '}' or ']') depth = Math.Max(0, depth - 1);
            else if (!inQuote && depth == 0 && c == ';')
            {
                yield return text[start..index];
                start = index + 1;
            }
        }
        yield return text[start..];
    }

    /// <summary>Tcl-like words: {braced}, "quoted" and [bracketed] stay one word (outer delimiters removed for braces/quotes).</summary>
    private static List<string> Words(string text)
    {
        var words = new List<string>();
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            if (index >= text.Length) break;
            var c = text[index];
            if (c is '{' or '[')
            {
                var close = c == '{' ? '}' : ']';
                var depth = 0;
                var begin = index;
                for (; index < text.Length; index++)
                {
                    if (text[index] == c) depth++;
                    else if (text[index] == close && --depth == 0) { index++; break; }
                }
                var word = text[begin..Math.Min(index, text.Length)];
                words.Add(c == '{' ? word.Trim('{', '}').Trim() : word);
            }
            else if (c == '"')
            {
                var end = text.IndexOf('"', index + 1);
                if (end < 0) end = text.Length;
                words.Add(text[(index + 1)..end]);
                index = end + 1;
            }
            else
            {
                var begin = index;
                // A bare word keeps an attached [n] index (Vivado accepts get_ports led[0] in braces only, but be lenient).
                while (index < text.Length && !char.IsWhiteSpace(text[index]))
                {
                    if (text[index] == '[')
                    {
                        var close = text.IndexOf(']', index);
                        index = close < 0 ? text.Length : close + 1;
                        continue;
                    }
                    index++;
                }
                words.Add(text[begin..index]);
            }
        }
        return words;
    }

    private static List<string> PortsOf(string word, JsonArray notes, int line)
    {
        // [get_ports {a b}] / [get_ports a] / [get_ports -nocase a]
        var inner = word.StartsWith('[') ? word[1..^1].Trim() : word;
        var parts = Words(inner);
        if (parts.Count == 0 || !parts[0].Equals("get_ports", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add(Note(line, "object is not a get_ports query", word));
            return [];
        }
        var ports = parts.Skip(1).Where(value => !value.StartsWith('-')).SelectMany(value => Words(value)).ToList();
        if (ports.Any(value => value.Contains('*') || value.Contains('?')))
        {
            notes.Add(Note(line, "wildcard port patterns are not expanded", word));
            return [];
        }
        return ports;
    }

    private static JsonObject Note(int line, string message, string text) => new() { ["line"] = line, ["note"] = message, ["text"] = text.Length > 160 ? text[..160] : text };

    private static void Xdc(string statement, int line, List<(string, string, int)> assignments, Dictionary<string, string> standards, JsonArray notes)
    {
        var words = Words(statement);
        if (words.Count < 3 || !words[0].Equals("set_property", StringComparison.OrdinalIgnoreCase))
            return;
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string target;
        if (words[1].Equals("-dict", StringComparison.OrdinalIgnoreCase))
        {
            var pairs = Words(words[2]);
            for (var index = 0; index + 1 < pairs.Count; index += 2)
                properties[pairs[index]] = pairs[index + 1];
            target = words.Count > 3 ? words[3] : "";
        }
        else
        {
            if (words.Count < 4) return;
            properties[words[1]] = words[2];
            target = words[3];
        }
        if (!properties.ContainsKey("PACKAGE_PIN") && !properties.ContainsKey("IOSTANDARD"))
            return;
        var ports = PortsOf(target, notes, line);
        if (properties.TryGetValue("PACKAGE_PIN", out var pin))
        {
            if (ports.Count == 1)
                assignments.Add((ports[0], pin, line));
            else if (ports.Count > 1)
                notes.Add(Note(line, "PACKAGE_PIN on several ports", statement));
        }
        if (properties.TryGetValue("IOSTANDARD", out var standard))
            foreach (var port in ports)
                standards[port] = standard;
    }

    private static void Pdc(string statement, int line, List<(string, string, int)> assignments, Dictionary<string, string> standards, JsonArray notes)
    {
        var words = Words(statement);
        if (words.Count < 2 || !words[0].Equals("set_io", StringComparison.OrdinalIgnoreCase))
            return;
        string? port = null, pin = null, standard = null;
        for (var index = 1; index < words.Count; index++)
        {
            var word = words[index];
            if (!word.StartsWith('-'))
            {
                port ??= word;
                continue;
            }
            var value = index + 1 < words.Count ? words[index + 1] : null;
            switch (word.ToLowerInvariant())
            {
                case "-port_name": port = value; index++; break;
                case "-pin_name": case "-pinname": pin = value; index++; break;
                case "-io_std": case "-iostd": case "-iostandard": standard = value; index++; break;
                default:
                    // Options with a value (-fixed true, -DIRECTION OUTPUT); a following option word means none.
                    if (value is not null && !value.StartsWith('-')) index++;
                    break;
            }
        }
        if (port is null || pin is null)
        {
            if (port is not null && standard is not null) standards[port] = standard;
            else notes.Add(Note(line, "set_io without port or pin", statement));
            return;
        }
        assignments.Add((port, pin, line));
        if (standard is not null) standards[port] = standard;
    }

    private static void Cst(string statement, int line, List<(string, string, int)> assignments, Dictionary<string, string> standards, JsonArray notes)
    {
        var words = Words(statement);
        if (words.Count < 3)
            return;
        if (words[0].Equals("IO_LOC", StringComparison.OrdinalIgnoreCase))
        {
            var pins = words[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (pins.Length == 0) return;
            assignments.Add((words[1], pins[0], line));
            if (pins.Length > 1)
                notes.Add(Note(line, "differential IO_LOC: only the first (P) pin is compared", statement));
        }
        else if (words[0].Equals("IO_PORT", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var word in words.Skip(2))
                if (word.StartsWith("IO_TYPE=", StringComparison.OrdinalIgnoreCase))
                    standards[words[1]] = word["IO_TYPE=".Length..];
        }
    }

    private static void Lpf(string statement, int line, List<(string, string, int)> assignments, Dictionary<string, string> standards, JsonArray notes)
    {
        var words = Words(statement);
        if (words.Count >= 5 && words[0].Equals("LOCATE", StringComparison.OrdinalIgnoreCase) && words[1].Equals("COMP", StringComparison.OrdinalIgnoreCase)
            && words[3].Equals("SITE", StringComparison.OrdinalIgnoreCase))
            assignments.Add((words[2], words[4], line));
        else if (words.Count >= 3 && words[0].Equals("IOBUF", StringComparison.OrdinalIgnoreCase) && words[1].Equals("PORT", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var word in words.Skip(3))
                if (word.StartsWith("IO_TYPE=", StringComparison.OrdinalIgnoreCase))
                    standards[words[2]] = word["IO_TYPE=".Length..];
        }
        else if (words.Count >= 2 && words[0].Equals("LOCATE", StringComparison.OrdinalIgnoreCase))
            notes.Add(Note(line, "LOCATE statement that is not COMP ... SITE", statement));
    }
}
