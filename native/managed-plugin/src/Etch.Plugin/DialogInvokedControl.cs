using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Etch.Plugin;

/// <summary>The one declared control a governed dialog handler pressed (or, in a delegated incident, the
/// declared control the action driver owns). Recorded so the proof of a delegated dialog answer is quotable.
/// <see cref="Name"/> is the control's own label and always equals the declared control text: a live label
/// that differs is never recorded. No other window text is carried.</summary>
internal sealed record DialogInvokedControl(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("automation_id")] string? AutomationId,
    [property: JsonPropertyName("control_type")] string? ControlType,
    [property: JsonPropertyName("control_class")] string ControlClass,
    [property: JsonPropertyName("matched_by")] string MatchedBy,
    [property: JsonPropertyName("activation")] string? Activation)
{
    /// <summary>UI Automation element whose Name equals the declared control text (UiaInvoke, MenuItemMouse).</summary>
    internal const string MatchedByUiaName = "uia-name";
    /// <summary>Child window whose window text equals the declared control text (ButtonMessage, ExactControlMouse).</summary>
    internal const string MatchedByWindowText = "window-text";
    /// <summary>Monitor side of a delegation: the single control the matched per-action allow-list declares.</summary>
    internal const string MatchedByDeclaredAllowList = "declared-allow-list";

    internal static DialogInvokedControl? Uia(string name, string className, string controlType, string automationId, string declaredText, string declaredClass, string activation)
    {
        if (name != declaredText) return null;
        return new(declaredText, string.IsNullOrEmpty(automationId) ? null : automationId, string.IsNullOrEmpty(controlType) ? null : controlType,
            string.IsNullOrEmpty(className) ? declaredClass : className, MatchedByUiaName, activation);
    }

    internal static DialogInvokedControl? Win32(string text, string className, int? controlId, string declaredText, string declaredClass, string activation)
    {
        if (text != declaredText) return null;
        return new(declaredText, controlId?.ToString(System.Globalization.CultureInfo.InvariantCulture), null,
            string.IsNullOrEmpty(className) ? declaredClass : className, MatchedByWindowText, activation);
    }

    /// <summary>The declared control of a delegation evidence object (<c>allowed_controls</c>), only when the
    /// matched allow-list entries declare exactly one control; null otherwise.</summary>
    internal static DialogInvokedControl? FromDelegationEvidence(object? evidence)
    {
        if (evidence is null) return null;
        var element = evidence is JsonElement value ? value : JsonSerializer.SerializeToElement(evidence);
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("allowed_controls", out var controls) || controls.ValueKind != JsonValueKind.Array)
            return null;
        var declared = controls.EnumerateArray()
            .Select(item => (Class: item.TryGetProperty("control_class", out var c) ? c.GetString() ?? "" : "", Text: item.TryGetProperty("control_text", out var t) ? t.GetString() ?? "" : ""))
            .Distinct().ToArray();
        return declared.Length == 1 && declared[0].Text.Length > 0
            ? new(declared[0].Text, null, null, declared[0].Class, MatchedByDeclaredAllowList, null)
            : null;
    }

    internal JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["automation_id"] = AutomationId,
        ["control_type"] = ControlType,
        ["control_class"] = ControlClass,
        ["matched_by"] = MatchedBy,
        ["activation"] = Activation
    };
}
