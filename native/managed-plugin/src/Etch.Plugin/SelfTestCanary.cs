using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>Host side of the self-test canary rule (see <see cref="SelfTestCanaryCore"/>): the upload ledger and the grant the
/// dispatcher hands to the worker for an approval-exempt self-test job.</summary>
internal static class SelfTestCanary
{
    internal static readonly SelfTestCanaryCore.Ledger Ledger = new();

    /// <summary>The worker params for this job: unchanged, or with the host's grant under the reserved key.</summary>
    internal static JsonElement WithGrant(string action, JsonElement parameters, SelfTestMarker? marker)
    {
        if (marker is null || !SelfTestCanaryCore.ExemptActions.Contains(action))
            return parameters;
        var grant = SelfTestCanaryCore.Grant(action, parameters, marker.WorkDir, marker.Allowed, ServerConfig.InstanceId, Ledger.Sha256,
            SelfTestCanaryCore.FileIsReparsePoint, SelfTestCanaryCore.FileSha256, out _);
        if (grant is null)
            return parameters;       // no exemption: the action applies its normal approval rule
        var obj = JsonNode.Parse(parameters.GetRawText())!.AsObject();
        obj[SelfTestCanaryCore.ReservedParam] = grant;
        using var doc = JsonDocument.Parse(obj.ToJsonString());
        return doc.RootElement.Clone();
    }
}
