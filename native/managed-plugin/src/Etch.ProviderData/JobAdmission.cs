namespace Etch.ProviderData;

/// <summary>
/// The pure admission rules every new job passes, on the submit AND the replay route (MainThreadDispatcher.AdmitAction),
/// in this order: multi-board writes switch, owner-approved actions, capability maturity / canary allowlist.
/// </summary>
public static class JobAdmission
{
    public sealed record Refusal(int Status, string Code, string Message);

    public static Refusal? Check(string action, bool mutating, string maturity, bool multiboardWritesEnabled,
        IReadOnlyCollection<string>? canaryAllowlist, IReadOnlyCollection<string>? ownerApproved)
    {
        // Multi-board writes go through the SystemDesigner serializer: off unless server.json turns them on.
        if (mutating && action.StartsWith("multiboard.", StringComparison.Ordinal) && !multiboardWritesEnabled)
            return new(409, "MULTIBOARD_WRITES_DISABLED", "Multi-board write actions are off on this host (set multiboardWritesEnabled in server.json to turn them on).");
        if (OwnerApprovedActions.Refusal(action, ownerApproved) is { } owner)
            return new(403, OwnerApprovedActions.Code, owner);
        if (!maturity.StartsWith("available", StringComparison.Ordinal) &&
            !(maturity == "canary-required" && (canaryAllowlist ?? []).Contains(action, StringComparer.Ordinal)))
            return new(409, "CAPABILITY_NOT_PROMOTED", $"{action} is {maturity}; its native AD26 canary has not been promoted.");
        return null;
    }
}
