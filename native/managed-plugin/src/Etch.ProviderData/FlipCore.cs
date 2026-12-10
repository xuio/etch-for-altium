using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Component side rules, free of the Altium SDK so they run under unit test. AD26 may serialize a bottom-side
/// component as Bottom Layer while normalizing FlippedOnLayer back to false on reopen, so the side is bottom when either
/// the flag is set or the native layer is the Bottom Layer; a flag-only test misses reopened bottom parts. A side change
/// is Altium's native flip (FlipComponent: layer and mirror together), which maps rotation t to 180 - t (mirror about the
/// vertical axis through the anchor; 90 and 270 are flip-invariant). Writers flip only on a real side change and then
/// write the declared rotation, so the readback compares side and rotation literally.</summary>
public static class FlipCore
{
    public const long FullTurnUdeg = 360_000_000;
    public const long HalfTurnUdeg = 180_000_000;

    public sealed class FlipException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>Authoritative side: "bottom" when the FlippedOnLayer flag is set or the native layer is the Bottom Layer.</summary>
    public static string Side(bool flippedOnLayer, bool bottomLayer) => flippedOnLayer || bottomLayer ? "bottom" : "top";

    /// <summary>Altium reports a bottom-side component mirrored; the flag alone is not reliable after reopen.</summary>
    public static bool Mirrored(bool flippedOnLayer, bool bottomLayer) => Side(flippedOnLayer, bottomLayer) == "bottom";

    public static string ValidSide(string? side) => side is "top" or "bottom"
        ? side
        : throw new FlipException("COMPONENT_SIDE_INVALID", $"side must be top or bottom, got '{side}'.");

    /// <summary>True when the component must be flipped (native FlipComponent) to reach the declared side.</summary>
    public static bool NeedsFlip(bool flippedOnLayer, bool bottomLayer, string desiredSide)
        => Side(flippedOnLayer, bottomLayer) != ValidSide(desiredSide);

    /// <summary>Rotation Altium's flip gives a component at rotation t: 180 - t, normalized to [0, 360).</summary>
    public static long FlipRotation(long rotationUdeg) => Normalize(HalfTurnUdeg - rotationUdeg);

    public static long Normalize(long rotationUdeg) => ((rotationUdeg % FullTurnUdeg) + FullTurnUdeg) % FullTurnUdeg;

    /// <summary>input: flipped_on_layer, bottom_layer, side (declared), rotation_udeg (declared), rotation_now_udeg (optional).
    /// Returns the observed side, whether a flip is needed, the rotation to write after it and Altium's flip rotation.</summary>
    public static JsonObject Plan(JsonObject input)
    {
        var flag = input["flipped_on_layer"]?.GetValue<bool>() ?? false;
        var bottom = input["bottom_layer"]?.GetValue<bool>() ?? false;
        var side = ValidSide(input["side"]?.GetValue<string>());
        var rotation = input["rotation_udeg"]?.GetValue<long>() ?? throw new FlipException("COMPONENT_ROTATION_REQUIRED", "rotation_udeg is required.");
        var now = input["rotation_now_udeg"]?.GetValue<long>() ?? rotation;
        var flip = NeedsFlip(flag, bottom, side);
        return new JsonObject
        {
            ["side_now"] = Side(flag, bottom),
            ["mirrored_now"] = Mirrored(flag, bottom),
            ["flip"] = flip,
            ["write_rotation_udeg"] = Normalize(rotation),
            ["flip_rotation_udeg"] = flip ? FlipRotation(now) : null,
            ["side_after"] = side,
            ["mirrored_after"] = side == "bottom"
        };
    }
}
