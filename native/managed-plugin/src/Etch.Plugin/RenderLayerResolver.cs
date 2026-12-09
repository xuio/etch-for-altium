using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>Altium-free logic behind single-layer PcbDoc renders: requested layer name to one
/// board-stack layer, and the 2d board-mm to capture-pixel affine. Pure functions over plain rows so
/// the RenderLayerTests table exercises exactly the code the Worker runs (RenderLayerMapping.cs
/// feeds it the native stack rows and probe readbacks).</summary>
internal static class RenderLayerResolver
{
    /// <summary>One copper layer of the board stack, top to bottom. <paramref name="Position"/> is the
    /// 1-based copper position (L&lt;n&gt;); <paramref name="Kind"/> is "signal" or "plane";
    /// <paramref name="Generic"/> is n of Mid-Layer n / Internal Plane n (null for top and bottom).</summary>
    internal sealed record StackRow(int LayerId, string Name, int Position, string Kind, int? Generic);

    /// <summary>A layer one naming rule points at; Match is fixed-name, stack-name, v6-generic or copper-position.</summary>
    internal sealed record Candidate(int LayerId, string Name, string Match, int? Position);

    /// <summary>Layer set (Error null) or the error code with the conflicting candidates.</summary>
    internal sealed record Resolution(Candidate[] Layers, string? Error, string? Requested, Candidate[] Candidates);

    internal static string Key(string value) => Regex.Replace(value, @"[\s\-_]", "").ToLowerInvariant();

    /// <summary>The one spelling rule for a PCB layer name a writer takes: spaces and '-' ignored, case-insensitive ('_' is
    /// significant), so "Multi Layer", "Multi-Layer" and "multilayer" are one layer. Writers use it for the input lookup
    /// (RoomActions.SetLayer) and for the readback compare (SameLayerName); results keep Altium's own spelling. The rule
    /// itself lives in Etch.ProviderData.PcbLayerNames so the board planner compares with it too.</summary>
    internal static string NameKey(string layer) => Etch.ProviderData.PcbLayerNames.Key(layer);

    /// <summary>True when a requested layer name and a native readback name spell the same layer (NameKey).</summary>
    internal static bool SameLayerName(string? requested, string? actual) =>
        Etch.ProviderData.PcbLayerNames.Same(requested, actual);

    /// <summary>The fixed display-layer name a request spells (spaces and '-' ignored, case-insensitive;
    /// '_' is NOT a separator here), or null. RenderActions.CanonicalLayer throws UNKNOWN_LAYER on null.</summary>
    internal static string? FixedName(string layer) => NameKey(layer) switch { "toplayer" => "Top Layer", "bottomlayer" => "Bottom Layer", "multilayer" => "Multi-Layer", "topoverlay" => "Top Overlay", "bottomoverlay" => "Bottom Overlay", "toppaste" => "Top Paste", "bottompaste" => "Bottom Paste", "topsolder" => "Top Solder", "bottomsolder" => "Bottom Solder", "mechanical9" => "Mechanical 9", "mechanical11" => "Mechanical 11", "mechanical13" => "Mechanical 13", "mechanical15" => "Mechanical 15", "mechanical16" => "Mechanical 16", _ => null };

    /// <summary>Every rule is evaluated (fixed display name, stack name with case and separators
    /// ignored, Mid-Layer n / Internal Plane n, L&lt;n&gt;). All rules that match must agree on one
    /// layer; rules pointing at different layers fail AMBIGUOUS_LAYER (e.g. a stack layer named L3 that
    /// is the 4th copper layer), as do two stack names with the same key. The reported match is the
    /// highest-priority agreeing rule, in the order above.</summary>
    internal static Resolution ResolveOne(string requested, IReadOnlyList<StackRow> copper, Candidate? fixedName)
    {
        var key = Key(requested);
        var found = new List<Candidate>();
        if (fixedName is not null)
            found.Add(fixedName with { Match = "fixed-name", Position = copper.FirstOrDefault(row => row.LayerId == fixedName.LayerId)?.Position });
        var byName = copper.Where(row => Key(row.Name) == key).Select(row => new Candidate(row.LayerId, row.Name, "stack-name", row.Position)).ToArray();
        if (byName.Length > 1)
            return new([], "AMBIGUOUS_LAYER", requested, byName);
        found.AddRange(byName);
        var generic = Regex.Match(key, @"^(midlayer|internalplane|plane)(\d{1,3})$");
        if (generic.Success)
        {
            var kind = generic.Groups[1].Value == "midlayer" ? "signal" : "plane";
            var n = int.Parse(generic.Groups[2].Value);
            found.AddRange(copper.Where(row => row.Kind == kind && row.Generic == n).Select(row => new Candidate(row.LayerId, row.Name, "v6-generic", row.Position)));
        }
        var position = Regex.Match(key, @"^l(\d{1,3})$");
        if (position.Success)
        {
            var p = int.Parse(position.Groups[1].Value);
            found.AddRange(copper.Where(row => row.Position == p).Select(row => new Candidate(row.LayerId, row.Name, "copper-position", row.Position)));
        }
        var layers = found.GroupBy(row => row.LayerId).Select(group => group.First()).ToArray();
        return layers.Length switch
        {
            0 => new([], "UNKNOWN_LAYER", requested, []),
            1 => new(layers, null, requested, [.. found]),
            _ => new([], "AMBIGUOUS_LAYER", requested, [.. found])
        };
    }

    /// <summary>One layer of the board's V7 stack walk (top to bottom, every layer object): Index = walk index, LayerId =
    /// the TV6_Layer id, Kind "signal", "plane" or "other" (non-copper), Generic = n of Mid-Layer n / Internal Plane n.</summary>
    internal sealed record StackLayerRow(int Index, int LayerId, string Name, string Kind, int? Generic);

    /// <summary>The stack layer a writer's layer name means (via spans, drill pairs, plane layers). The board's own name wins
    /// (exact, then the NameKey spelling rule); then the V6 names by layer id: Top Layer / Bottom Layer (topId / bottomId),
    /// Mid-Layer n and Internal Plane n. So the "Top Layer"/"Bottom Layer" default via span and V6 names work on boards whose
    /// layers are user-renamed. Unlike ResolveOne there is no L&lt;n&gt; position rule (a layer named L3 stays L3). Null = no layer.</summary>
    internal static StackLayerRow? StackLayer(string requested, IReadOnlyList<StackLayerRow> stack, int topId, int bottomId)
    {
        var hit = stack.FirstOrDefault(row => string.Equals(row.Name, requested, StringComparison.OrdinalIgnoreCase))
            ?? stack.FirstOrDefault(row => SameLayerName(requested, row.Name));
        if (hit is not null)
            return hit;
        var key = NameKey(requested);
        if (key is "toplayer" or "bottomlayer")
            return stack.FirstOrDefault(row => row.LayerId == (key == "toplayer" ? topId : bottomId));
        var generic = Regex.Match(Key(requested), @"^(midlayer|internalplane)(\d{1,3})$");
        if (!generic.Success)
            return null;
        var kind = generic.Groups[1].Value == "midlayer" ? "signal" : "plane";
        var n = int.Parse(generic.Groups[2].Value);
        return stack.FirstOrDefault(row => row.Kind == kind && row.Generic == n);
    }

    /// <summary>Stack-row kind by TV6 layer id (Altium answers every interface type test with yes, so no `is` check):
    /// Internal Plane range = plane; Top, Bottom and the Mid-Layer range = signal; everything else = other.</summary>
    internal static string StackKind(int id, int top, int bottom, int mid1, int mid30, int plane1, int plane16) =>
        id >= plane1 && id <= plane16 ? "plane" : id == top || id == bottom || (id >= mid1 && id <= mid30) ? "signal" : "other";

    /// <summary>PCB_LAYER_NOT_FOUND message: the request plus the board's real copper layer names, top to bottom.</summary>
    internal static string StackLayerNotFound(string requested, IReadOnlyList<StackLayerRow> stack) =>
        $"{requested} (board copper layers: {string.Join(", ", stack.Where(row => row.Kind != "other").Select(row => row.Name))})";

    /// <summary>The layer token of capture file names and cache keys. Board-stack layers carry their
    /// copper position (L&lt;n&gt;) because distinct stack names can slug alike (GND/PWR vs GND PWR);
    /// fixed display layers keep their canonical name.</summary>
    internal static string FileLayer(string name, string match, int? position) => match == "fixed-name" || position is null ? name : $"{name}-L{position}";

    /// <summary>Resolve every requested name; the first failure wins; two names for one layer fail DUPLICATE_LAYER.</summary>
    internal static Resolution ResolveAll(IReadOnlyList<string> requested, IReadOnlyList<StackRow> copper, Func<string, Candidate?> fixedLookup)
    {
        var layers = new List<Candidate>();
        foreach (var name in requested)
        {
            var one = ResolveOne(name, copper, fixedLookup(name));
            if (one.Error is not null)
                return one;
            var layer = one.Layers[0];
            if (layers.FirstOrDefault(row => row.LayerId == layer.LayerId) is { } earlier)
                return new([], "DUPLICATE_LAYER", name, [earlier, layer]);
            layers.Add(layer);
        }
        return new([.. layers], null, null, []);
    }

    /// <summary>2x3 affine px = [A B Tx; C D Ty] * [x_mm, y_mm, 1].</summary>
    internal sealed record Affine(double A, double B, double Tx, double C, double D, double Ty)
    {
        internal double Det => A * D - B * C;

        /// <summary>Fit from whole-pixel readbacks at the centre o and at +span along x (ex) and y (ey).</summary>
        internal static Affine FromProbes((int X, int Y) o, (int X, int Y) ex, (int X, int Y) ey, double cxMm, double cyMm, double spanMm)
        {
            var a = (ex.X - o.X) / spanMm; var c = (ex.Y - o.Y) / spanMm;
            var b = (ey.X - o.X) / spanMm; var d = (ey.Y - o.Y) / spanMm;
            return new(a, b, o.X - a * cxMm - b * cyMm, c, d, o.Y - c * cxMm - d * cyMm);
        }

        internal (double X, double Y) Apply(double x, double y) => (A * x + B * y + Tx, C * x + D * y + Ty);

        /// <summary>The exact inverse (px to mm); caller rejects |Det| ~ 0 first.</summary>
        internal Affine Inverse()
        {
            var det = Det;
            var ia = D / det; var ib = -B / det; var ic = -C / det; var id = A / det;
            return new(ia, ib, -(ia * Tx + ib * Ty), ic, id, -(ic * Tx + id * Ty));
        }
    }
}
