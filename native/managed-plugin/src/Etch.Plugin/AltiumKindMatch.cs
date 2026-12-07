using System.Runtime.InteropServices;

namespace Etch.Plugin;

/// <summary>
/// The part of <see cref="AltiumCast"/> that needs no Altium types, so tools/AltiumCastTests can run it on any machine.
/// </summary>
internal static class AltiumKindMatch
{
    /// <summary>The message Altium raises when a member of an interface the object does not implement is called.</summary>
    internal const string InterfaceNotSupported = "Interface not supported";

    /// <summary>True when <paramref name="kind"/> (an Altium enum member name) is one of <paramref name="kinds"/>.</summary>
    internal static bool Matches(string? kind, IReadOnlyList<string> kinds)
    {
        if (string.IsNullOrEmpty(kind))
            return false;
        foreach (var candidate in kinds)
            if (string.Equals(candidate, kind, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>True for the COM error Altium raises when a typed call reaches an object of another kind.</summary>
    internal static bool IsInterfaceNotSupported(Exception error) =>
        error is COMException && error.Message.Contains(InterfaceNotSupported, StringComparison.Ordinal);

    /// <summary>
    /// True when a typed read failed because the object is of another kind: Altium's COM error, or the .NET cast error
    /// of a managed Altium object (data-model adapters are plain .NET objects, where a hard cast fails normally).
    /// </summary>
    internal static bool IsOtherKind(Exception error) => error is InvalidCastException || IsInterfaceNotSupported(error);
}
