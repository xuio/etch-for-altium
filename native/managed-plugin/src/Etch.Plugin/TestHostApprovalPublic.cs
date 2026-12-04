#if !ETCH_TEST_HOST_APPROVALS
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Public build: there is no test-only host approval channel (TestHostApproval.cs is compiled only when the
/// monorepo build property EtchTestHostApprovals is true). An explicit <c>"test_operator": true</c> fails
/// closed with 403; absent or <c>false</c> runs the real operator path, as in the monorepo build.
/// </summary>
internal static class TestHostApproval
{
    internal static bool Requested(JsonElement parameters)
    {
        if (!parameters.TryGetProperty(TestHostApprovalCore.RequestField, out var value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.False => false,
            JsonValueKind.True => throw new ApiException(403, TestHostApprovalCore.Code, "reason=not-in-this-build; this etch build has no test-only host approval channel."),
            _ => throw new ApiException(400, "FIELD_INVALID", TestHostApprovalCore.RequestField + " must be a boolean.")
        };
    }

    internal static void Gate(JsonElement parameters) => throw Unavailable();
    internal static void RequireCanaryResources(IEnumerable<string> resources) => throw Unavailable();
    internal static object Approve(JsonElement parameters) => throw Unavailable();
    internal static void Preflight(JsonElement parameters) => throw Unavailable();
    internal static ApprovalAttributionActions.Attribution Require(JsonElement parameters, JsonObject plan) => throw Unavailable();

    private static ApiException Unavailable() =>
        new(403, TestHostApprovalCore.Code, "reason=not-in-this-build; this etch build has no test-only host approval channel.");
}

/// <summary>Public build: no test-only diagnostic actions exist.</summary>
internal static class TestHostDiagnostics
{
    internal static IEnumerable<ActionCapability> Capabilities => [];
    internal static object? TryRun(DXP.IClient client, string action, JsonElement parameters) => null;
}
#endif
