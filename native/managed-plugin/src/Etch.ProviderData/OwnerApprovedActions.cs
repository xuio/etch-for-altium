namespace Etch.ProviderData;

/// <summary>
/// Actions that change the host itself (a deliberate fault, the upgrade-gate run that rewrites qualification
/// evidence, a raw Altium preference write) and therefore run only where the owner turned them on for this
/// instance: server.json <c>ownerApprovedActions</c> lists the exact action names (default: none). Every other
/// caller, whatever its token or route, gets 403 <see cref="Code"/> before the job is queued. No request field
/// can turn an action on.
/// </summary>
public static class OwnerApprovedActions
{
    public const string Code = "OWNER_APPROVAL_REQUIRED";
    public const string HostKey = "ownerApprovedActions";

    /// <summary>The guarded action names (exact).</summary>
    public static readonly IReadOnlyList<string> Actions = ["altium.settings.apply", "system.fault_canary", "system.upgrade_gate.run"];

    public static bool IsGuarded(string action) => Actions.Contains(action, StringComparer.Ordinal);

    /// <summary>Null when the action may run on this host, else the refusal text (names the action and the key only).</summary>
    public static string? Refusal(string action, IReadOnlyCollection<string>? enabled) =>
        !IsGuarded(action) || (enabled ?? []).Contains(action, StringComparer.Ordinal)
            ? null
            : $"{action} runs only on a host where the owner turned it on: add it to {HostKey} in this instance's server.json (off by default).";

    /// <summary>Null when the server.json list is valid: unique entries, each one of <see cref="Actions"/>.</summary>
    public static string? ConfigProblem(IReadOnlyCollection<string>? enabled)
    {
        var values = enabled ?? [];
        if (values.Any(value => !IsGuarded(value ?? "")))
            return $"{HostKey} may list only {string.Join(", ", Actions)}.";
        return values.Distinct(StringComparer.Ordinal).Count() != values.Count ? $"{HostKey} must not repeat an action." : null;
    }
}
