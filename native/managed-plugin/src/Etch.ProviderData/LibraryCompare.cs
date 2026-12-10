using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch;

/// <summary>
/// Altium-free comparison rules for library drift and readback.
/// Rotation angles compare modulo 360: Altium stores a primitive at 360 degrees but reads it back as 0 after any
/// save, and -90 is the same orientation as 270. Pull keeps emitting what Altium reports, so the content hash of a
/// bundle never changes; only the equality used by plan, drift and collateral checks ignores the full turn.
/// Arc start/end angles are not rotations (0..360 is a full circle) and are compared as they are.
/// Custom-shape pads: Altium normalizes the x/y size of a pad layer whose shape is customshape on a later
/// whole-library save (a written 728346x531496 reads back 10000x10000), so for those layers the size fields are left
/// out of the compare; the outline (custom_shapes), offsets and layer data still compare. Hashes stay as pulled.
/// Symbol implementation links: Altium resets the provenance flags integrated_model and database_model on save of a
/// SchLib (written true, read back false), so they are left out of the compare for implementations rows only; the
/// model name, type, map, datafile links and the other flags still compare.
/// </summary>
public static class LibraryCompare
{
    static readonly HashSet<string> RotationKeys = new(StringComparer.Ordinal)
    {
        "rotation_deg", "hole_rotation_deg", "model_planar_rotation", "model_rotation", "model_planar_rotation_deg", "model_rotation_deg",
    };

    // Per pad layer: the shape key and the size fields Altium normalizes when that layer is customshape.
    static readonly (string[] ShapeKeys, string[] SizeKeys)[] CustomPadLayers =
    {
        (new[] { "shape", "top_shape" }, new[] { "x_size_internal", "y_size_internal" }),
        (new[] { "mid_shape" }, new[] { "mid_x_size_internal", "mid_y_size_internal" }),
        (new[] { "bottom_shape" }, new[] { "bottom_x_size_internal", "bottom_y_size_internal" }),
    };

    // Symbol implementation flags Altium sets itself on save (provenance of the model, not link content).
    static readonly string[] ImplementationProvenanceKeys = { "integrated_model", "database_model" };

    /// <summary>Degrees in [0, 360); values within 1e-9 of a full turn become 0.</summary>
    public static double NormalizeDegrees(double value)
    {
        var result = value % 360d;
        if (result < 0)
            result += 360d;
        return result < 1e-9 || 360d - result < 1e-9 ? 0d : result;
    }

    /// <summary>A copy of <paramref name="spec"/> with every rotation value normalized to [0, 360) and the normalized
    /// size fields of custom-shape pad layers removed. Strings stay strings (round-trip format), numbers stay numbers;
    /// non-numeric values are left alone.</summary>
    public static JsonNode CompareNormalized(JsonNode spec)
    {
        var copy = spec.DeepClone();
        Walk(copy);
        return copy;
    }

    /// <summary>True when both specs are equal after <see cref="CompareNormalized"/>. A pad whose shape differs
    /// (customshape on one side only) still differs through its shape keys.</summary>
    public static bool CompareEquivalent(JsonNode left, JsonNode right, Func<JsonNode, string> hash)
        => hash(CompareNormalized(left)) == hash(CompareNormalized(right));

    /// <summary>Plan <c>property_changes</c> rows (JSON-pointer path, before, after) between two canonical specs. The
    /// provenance flags of symbol <c>implementations</c> rows are not listed: the compare ignores them, so the plan
    /// shows only what decides the change. A whole row added or removed is listed whole.</summary>
    public static JsonArray PropertyChanges(JsonNode? before, JsonNode? after)
    {
        var changes = new JsonArray();
        Walk(Etch.ProviderData.ProviderDocuments.Canonicalize(before), Etch.ProviderData.ProviderDocuments.Canonicalize(after), "$", false);
        return changes;
        void Walk(JsonNode? left, JsonNode? right, string path, bool implementationRow)
        {
            if (JsonNode.DeepEquals(left, right))
                return;
            if (left is JsonObject leftObject && right is JsonObject rightObject)
            {
                foreach (var key in leftObject.Select(value => value.Key).Union(rightObject.Select(value => value.Key)).OrderBy(value => value, StringComparer.Ordinal))
                    if (!(implementationRow && ImplementationProvenanceKeys.Contains(key)))
                        Walk(leftObject[key], rightObject[key], path + "/" + key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal), false);
                return;
            }
            if (left is JsonArray leftArray && right is JsonArray rightArray && leftArray.Count == rightArray.Count)
            {
                var rows = path.EndsWith("/implementations", StringComparison.Ordinal);
                for (var index = 0; index < leftArray.Count; index++)
                    Walk(leftArray[index], rightArray[index], path + "/" + index.ToString(CultureInfo.InvariantCulture), rows);
                return;
            }
            changes.Add(new JsonObject { { "path", path }, { "before", left?.DeepClone() }, { "after", right?.DeepClone() } });
        }
    }

    static bool IsCustomShape(JsonNode? value)
        => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && string.Equals(text, "customshape", StringComparison.OrdinalIgnoreCase);

    static void Walk(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var (shapeKeys, sizeKeys) in CustomPadLayers)
                if (shapeKeys.Any(key => IsCustomShape(obj[key])))
                    foreach (var key in sizeKeys)
                        obj.Remove(key);
            if (obj["implementations"] is JsonArray implementations)
                foreach (var implementation in implementations.OfType<JsonObject>())
                    foreach (var key in ImplementationProvenanceKeys)
                        implementation.Remove(key);
            foreach (var name in obj.Select(pair => pair.Key).ToList())
            {
                if (RotationKeys.Contains(name))
                {
                    if (obj[name] is JsonArray values)
                        for (var index = 0; index < values.Count; index++)
                            values[index] = Normalized(values[index]);
                    else
                        obj[name] = Normalized(obj[name]);
                }
                else
                    Walk(obj[name]);
            }
        }
        else if (node is JsonArray array)
            foreach (var item in array)
                Walk(item);
    }

    static JsonNode? Normalized(JsonNode? value)
    {
        if (value is not JsonValue scalar)
            return value?.DeepClone();
        if (scalar.TryGetValue<string>(out var text))
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
                ? JsonValue.Create(NormalizeDegrees(parsed).ToString("R", CultureInfo.InvariantCulture))
                : JsonValue.Create(text);
        if (scalar.TryGetValue<double>(out var number) && double.IsFinite(number))
            return JsonValue.Create(NormalizeDegrees(number));
        return scalar.DeepClone();
    }

    /// <summary>
    /// Readback check for custom pad shapes: the desired pad item and the native readback carry the same
    /// custom_shapes rows (layer, shape_kind, every main-contour point and every hole point, in order).
    /// A pad without custom_shapes must read back without them. Malformed rings never match.
    /// </summary>
    public static bool CustomShapesMatch(JsonElement expectedPad, JsonElement readbackPad)
    {
        var want = expectedPad.ValueKind == JsonValueKind.Object && expectedPad.TryGetProperty("custom_shapes", out var e) && e.ValueKind == JsonValueKind.Array ? e : default;
        var have = readbackPad.ValueKind == JsonValueKind.Object && readbackPad.TryGetProperty("custom_shapes", out var a) && a.ValueKind == JsonValueKind.Array ? a : default;
        if (want.ValueKind != JsonValueKind.Array || have.ValueKind != JsonValueKind.Array)
            return want.ValueKind == have.ValueKind;
        if (want.GetArrayLength() != have.GetArrayLength())
            return false;
        var wantKeys = want.EnumerateArray().Select(ShapeKey).ToList();
        var haveKeys = have.EnumerateArray().Select(ShapeKey).ToList();
        return wantKeys.All(key => key is not null) && wantKeys.SequenceEqual(haveKeys);
    }

    static string? ShapeKey(JsonElement shape)
    {
        if (shape.ValueKind != JsonValueKind.Object || !shape.TryGetProperty("layer", out var layer) || layer.ValueKind != JsonValueKind.String)
            return null;
        var kind = shape.TryGetProperty("shape_kind", out var k) && k.ValueKind == JsonValueKind.Number && k.TryGetInt32(out var parsedKind) ? parsedKind : 0;
        if (!shape.TryGetProperty("main_contour_internal", out var main) || Ring(main) is not string mainRing)
            return null;
        var holes = new List<string>();
        if (shape.TryGetProperty("holes_internal", out var holeList))
        {
            if (holeList.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var hole in holeList.EnumerateArray())
            {
                if (Ring(hole) is not string ring)
                    return null;
                holes.Add(ring);
            }
        }
        return layer.GetString() + "|" + kind.ToString(CultureInfo.InvariantCulture) + "|" + mainRing + "|" + string.Join("/", holes);
    }

    static string? Ring(JsonElement ring)
    {
        if (ring.ValueKind != JsonValueKind.Array || ring.GetArrayLength() < 3)
            return null;
        var points = new List<string>();
        foreach (var point in ring.EnumerateArray())
        {
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2 || point[0].ValueKind != JsonValueKind.Number || point[1].ValueKind != JsonValueKind.Number || !point[0].TryGetInt32(out var x) || !point[1].TryGetInt32(out var y))
                return null;
            points.Add(x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join(";", points);
    }
}
