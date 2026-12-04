namespace Etch.ProviderData;

/// <summary>Maturity rules of the action catalogue. "available*" actions are admitted by the dispatcher; the
/// monorepo-only test diagnostics use <see cref="TestOnly"/> and are admitted but never part of the promoted catalogue
/// (upgrade-gate coverage, families, client/host comparison).</summary>
public static class CapabilityMaturityCore
{
    public const string TestOnly = "available-test-only";

    public static bool Admitted(string maturity) => maturity.StartsWith("available", StringComparison.Ordinal);

    public static bool Promoted(string maturity) => Admitted(maturity) && maturity != TestOnly;
}
