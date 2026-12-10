using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Strict, Altium-free verifier for the semantic half of the provider upgrade
/// gate. The native harness owns producing the evidence; this shared core owns
/// the stable acceptance contract.
/// </summary>
public static class BehavioralCanaryCore
{
    public const string Schema = "org.etch.behavioral-canary-receipt";
    public const string Version = "1.0.0";
    public static readonly string[] RequiredCases =
    [
        "interactive_process_policy", "replicate_link_pad_assertion", "sch_svg_scene",
        "sync_cold_compare", "pin_frame", "compile_stage_reassertion",
        "capture_cold_hash", "rendertodc_bounds_retry", "reserved_keys", "pose_matrix_18",
        "c6_query_render"
    ];

    /// <summary>Release gate: the receipt must come from this exact provider build.</summary>
    public static JsonObject Validate(JsonObject receipt, string expectedProviderFingerprint)
    {
        ProviderDocuments.RequireStamped(receipt, Schema);
        if (receipt["provider_fingerprint"]?.GetValue<string>() != expectedProviderFingerprint)
            throw new InvalidDataException("Behavioral canary receipt is stale for the installed provider fingerprint.");
        return ValidateCases(receipt, expectedProviderFingerprint);
    }

    /// <summary>Daily gate: the receipt must come from the installed Altium modules (any etch build).</summary>
    public static JsonObject ValidateForNativeModules(JsonObject receipt, string expectedNativeModulesSha256)
    {
        ProviderDocuments.RequireStamped(receipt, Schema);
        if (!FileSha256.Matches(expectedNativeModulesSha256, receipt["native_modules_sha256"]?.GetValue<string>()))
            throw new InvalidDataException("Behavioral canary receipt was produced on different Altium modules.");
        var result = ValidateCases(receipt, receipt["provider_fingerprint"]?.GetValue<string>() ?? "");
        result["native_modules_sha256"] = expectedNativeModulesSha256;
        return result;
    }

    private static JsonObject ValidateCases(JsonObject receipt, string providerFingerprint)
    {
        if (receipt["schema"]?.GetValue<string>() != Schema || receipt["version"]?.GetValue<string>() != Version)
            throw new InvalidDataException("Behavioral canary receipt schema/version is unsupported.");
        var cases = receipt["cases"] as JsonObject ?? throw new InvalidDataException("Behavioral canary receipt has no cases object.");
        var actual = cases.Select(value => value.Key).Order(StringComparer.Ordinal).ToArray();
        var expected = RequiredCases.Order(StringComparer.Ordinal).ToArray();
        if (!actual.SequenceEqual(expected, StringComparer.Ordinal))
            throw new InvalidDataException("Behavioral canary cases must equal the complete required set.");
        foreach (var name in RequiredCases)
        {
            var entry = cases[name] as JsonObject ?? throw new InvalidDataException($"Behavioral canary {name} is not an object.");
            var status = entry["status"]?.GetValue<string>();
            if (name == "sch_svg_scene" && status == "advisory")
            {
                if (entry["fallback"]?.GetValue<string>() != "outjob-svg" || string.IsNullOrWhiteSpace(entry["reason"]?.GetValue<string>()))
                    throw new InvalidDataException("The schematic SVG advisory requires the documented outjob-svg fallback and a reason.");
            }
            else if (status != "passed")
                throw new InvalidDataException($"Behavioral canary {name} did not pass.");
            if (string.IsNullOrWhiteSpace(entry["evidence_sha256"]?.GetValue<string>()) || !entry["evidence_sha256"]!.GetValue<string>().StartsWith("sha256:", StringComparison.Ordinal))
                throw new InvalidDataException($"Behavioral canary {name} lacks a qualified evidence hash.");
        }
        var pose = cases["pose_matrix_18"]!.AsObject();
        if (pose["case_count"]?.GetValue<int>() != 18 || pose["carriers"] is not JsonArray carriers || carriers.Count != 2 || !carriers.Select(value => value?.GetValue<string>()).Order(StringComparer.Ordinal).SequenceEqual(new[] { "board-step", "ipc-2581" }, StringComparer.Ordinal))
            throw new InvalidDataException("The pose canary must bind the full 18-case two-carrier contract.");
        return new JsonObject
        {
            ["status"] = "passed",
            ["provider_fingerprint"] = providerFingerprint,
            ["receipt_content_hash"] = receipt["content_hash"]!.DeepClone(),
            ["case_count"] = RequiredCases.Length,
            ["advisory_count"] = cases.Count(value => value.Value?["status"]?.GetValue<string>() == "advisory")
        };
    }
}
