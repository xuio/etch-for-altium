using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// Altium-free rules for a schematic.apply component <c>update</c>: every field the caller does not name keeps its
/// placed value (location, rotation, mirror, designator, comment, part, designator/comment text offset, visibility
/// and Autoposition). SchematicActions reads the placed part into <see cref="Existing"/>, merges, and then runs the
/// same native re-copy/transform/move/text steps as a create.
/// </summary>
internal static class SchematicComponentUpdate
{
    /// <summary>A placed designator/comment text: absolute location (internal units), text rotation in degrees and the
    /// native TTextJustification index (0 BottomLeft .. 8 TopRight; null when it could not be read).</summary>
    internal sealed record Text(int X, int Y, int Rotation, bool Visible, bool? Autoposition, int? Justification = null);

    /// <summary>A placed part: origin (internal units), rotation in degrees, mirror and its attached texts.</summary>
    internal sealed record Existing(int X, int Y, int Rotation, bool Mirrored, string? Designator, string? Comment, int? PartId, Text? DesignatorText, Text? CommentText);

    /// <summary>
    /// True when the update re-copies the symbol from a SchLib (library_path and lib_reference, both required
    /// together). Otherwise the placed part is re-copied from itself, so unnamed state (parameters, footprint
    /// links) stays as it is.
    /// </summary>
    internal static bool FromLibrary(JsonElement requested)
    {
        var path = requested.TryGetProperty("library_path", out _);
        var reference = requested.TryGetProperty("lib_reference", out _);
        if (path != reference)
            throw new ApiException(400, "FIELD_REQUIRED", path ? "lib_reference" : "library_path");
        return path;
    }

    /// <summary>Autoposition for a text spec with offset_internal: an explicit offset is manual (false) unless the
    /// spec carries the kept flag of the placed text.</summary>
    internal static bool Autoposition(JsonElement spec) => spec.TryGetProperty("autoposition", out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The named text justification: the native TTextJustification index 0..8 (0 BottomLeft, 1 BottomCenter,
    /// 2 BottomRight, 3 CenterLeft, 4 Center, 5 CenterRight, 6 TopLeft, 7 TopCenter, 8 TopRight), or null.</summary>
    internal static int? Justification(JsonElement spec, string name)
    {
        if (!spec.TryGetProperty("justification", out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var justification) || justification is < 0 or > 8)
            throw new ApiException(400, "INVALID_ATTACHED_TEXT_JUSTIFICATION", name);
        return justification;
    }

    /// <summary>Post-save readback: every designator/comment text justification the merged operation names is the
    /// placed one (<paramref name="specific"/> carries the text records with their <c>justification</c>).</summary>
    internal static bool JustificationMatches(JsonElement properties, JsonElement specific)
    {
        foreach (var name in new[] { "designator_text", "comment_text" })
        {
            if (!properties.TryGetProperty(name, out var spec) || spec.ValueKind != JsonValueKind.Object || Justification(spec, name) is not int expected)
                continue;
            if (!specific.TryGetProperty(name, out var text) || text.ValueKind != JsonValueKind.Object || !text.TryGetProperty("justification", out var actual)
                || actual.ValueKind != JsonValueKind.Number || actual.GetInt32() != expected)
                return false;
        }
        return true;
    }

    /// <summary>Symbol-frame offset to placed frame in Altium's order: counter-clockwise rotation, then X flip.</summary>
    internal static (int X, int Y) Placed(int x, int y, int rotation, bool mirrored)
    {
        var rotated = rotation switch
        {
            90 => (-y, x),
            180 => (-x, -y),
            270 => (y, -x),
            _ => (x, y)
        };
        return (mirrored ? -rotated.Item1 : rotated.Item1, rotated.Item2);
    }

    /// <summary>Inverse of <see cref="Placed(int, int, int, bool)"/>: placed offset back to the symbol frame.</summary>
    internal static (int X, int Y) SymbolOffset((int X, int Y) placed, int rotation, bool mirrored)
    {
        var x = mirrored ? -placed.X : placed.X;
        var y = placed.Y;
        return rotation switch
        {
            90 => (y, -x),
            180 => (-x, -y),
            270 => (-y, x),
            _ => (x, y)
        };
    }

    /// <summary>Requested properties with every unnamed field taken from the placed part.</summary>
    internal static JsonElement Merge(JsonElement requested, Existing existing)
    {
        var merged = JsonNode.Parse(requested.GetRawText())?.AsObject() ?? new JsonObject();
        var rotation = requested.TryGetProperty("rotation", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : existing.Rotation;
        var mirrored = requested.TryGetProperty("mirrored", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False ? m.GetBoolean() : existing.Mirrored;
        var mirrorChanged = mirrored != existing.Mirrored;
        var transformChanged = rotation != existing.Rotation || mirrorChanged;
        merged.TryAdd("at_internal", new JsonArray(existing.X, existing.Y));
        merged.TryAdd("rotation", existing.Rotation);
        merged.TryAdd("mirrored", existing.Mirrored);
        if (existing.Designator is not null)
            merged.TryAdd("designator", existing.Designator);
        if (existing.Comment is not null)
            merged.TryAdd("comment", existing.Comment);
        if (existing.PartId is int part)
            merged.TryAdd("part_id", part);
        KeepText(merged, "designator_text", existing.DesignatorText, existing, transformChanged, mirrorChanged);
        KeepText(merged, "comment_text", existing.CommentText, existing, transformChanged, mirrorChanged);
        return JsonSerializer.SerializeToElement(merged);
    }

    private static void KeepText(JsonObject merged, string name, Text? text, Existing existing, bool transformChanged, bool mirrorChanged)
    {
        if (text is null)
            return;
        if (merged[name] is not JsonObject spec)
        {
            if (merged.ContainsKey(name))
                return;
            spec = [];
            merged[name] = spec;
        }
        spec.TryAdd("visible", text.Visible);
        // A text rotation is absolute: kept only while the part keeps its rotation and mirror.
        if (!transformChanged)
            spec.TryAdd("rotation", text.Rotation);
        var namedOffset = spec.ContainsKey("offset_internal");
        var keepOffset = !transformChanged || text.Autoposition == false;
        // KEEPLOC-JUST: the justification stays wherever the offset stays, written back after the transform, so the
        // reset (un-mirror, re-mirror, orient) cannot change it. An update that changes the mirror leaves it to
        // Altium's one native Mirror, which mirrors the text with its offset (KEEPLOC-LIVE K3: BottomLeft 0 ->
        // BottomRight 2). A named justification is already in the spec and wins.
        if ((namedOffset || keepOffset) && !mirrorChanged && text.Justification is int justification)
            spec.TryAdd("justification", justification);
        if (namedOffset)
            return;
        // An auto-positioned text on a newly rotated/mirrored part goes where Altium puts it (native behaviour);
        // otherwise it keeps its symbol-frame offset and its Autoposition flag.
        if (!keepOffset)
            return;
        var offset = SymbolOffset((text.X - existing.X, text.Y - existing.Y), existing.Rotation, existing.Mirrored);
        spec["offset_internal"] = new JsonArray(offset.X, offset.Y);
        if (text.Autoposition is bool keep)
            spec["autoposition"] = keep;
    }

    /// <summary>One native transform step: <c>Orient</c> sets the quarter-turn rotation (degrees); <c>Mirror</c> calls
    /// ISch_GraphicalObject.Mirror once and the component must read <c>MirroredAfter</c> afterwards (fail closed).</summary>
    internal sealed record TransformStep(string Kind, int Rotation, bool MirroredAfter);

    /// <summary>
    /// The native steps from a placed state to the wanted one, or none when nothing changes. A re-copied part may
    /// already be rotated or mirrored, so it first returns to the canonical frame (rotation 0, unmirrored), then
    /// runs the proven mirror-then-orient order. Mirror is treated as a toggle: it is only called when the state
    /// must flip, and every call names the state it must leave, so a non-toggling Mirror fails closed.
    /// </summary>
    internal static IReadOnlyList<TransformStep> TransformPlan(int placedRotation, bool placedMirrored, int wantRotation, bool wantMirror)
    {
        if (placedRotation == wantRotation && placedMirrored == wantMirror)
            return Array.Empty<TransformStep>();
        var steps = new List<TransformStep> { new("orient", 0, placedMirrored) };
        if (placedMirrored)
            steps.Add(new("mirror", 0, false));
        if (wantMirror)
            steps.Add(new("mirror", 0, true));
        steps.Add(new("orient", wantRotation, wantMirror));
        return steps;
    }
}
