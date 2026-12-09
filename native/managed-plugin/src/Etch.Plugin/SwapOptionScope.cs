namespace Etch.Plugin;

/// <summary>PINSWAP25: Altium's NormalizePinSwaps only emits SwapPin rows when the project allows changing
/// schematic pins (PinSwapBy_Pin). The swap apply persists the net-label update method (by_pin off), so the
/// native-normalize Update Schematics turns PinSwapBy_Pin on for the duration of the sync only: both options are
/// read first, set, the sync runs, both are restored in a finally block and read back. A set that does not read
/// back refuses before the sync; a restore that does not read back refuses after it (the sync error, if any, is
/// kept as the inner exception). Pure (no Altium types) so tools/SwapOptionScopeTests runs the exact source.</summary>
internal static class SwapOptionScope
{
    internal readonly record struct PinSwapOptions(bool ByPin, bool ByNetlabel);

    internal sealed class SetMismatchException(PinSwapOptions before, PinSwapOptions during)
        : Exception("PinSwapBy_Pin did not read back as set before the schematic sync.")
    {
        internal PinSwapOptions Before { get; } = before;
        internal PinSwapOptions During { get; } = during;
    }

    internal sealed class RestoreMismatchException(PinSwapOptions before, PinSwapOptions? after, Exception? inner)
        : Exception("Project pin-swap options did not read back as restored after the schematic sync.", inner)
    {
        internal PinSwapOptions Before { get; } = before;
        internal PinSwapOptions? After { get; } = after;
    }

    internal static T WithPinSwapByPin<T>(Func<PinSwapOptions> read, Action<PinSwapOptions> write, Func<PinSwapOptions, T> sync)
    {
        var before = read();
        Exception? failure = null;
        try
        {
            write(before with { ByPin = true });
            var during = read();
            if (!during.ByPin || during.ByNetlabel != before.ByNetlabel)
                throw new SetMismatchException(before, during);
            return sync(during);
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            PinSwapOptions after;
            try
            {
                write(before);
                after = read();
            }
            catch (Exception restoreError)
            {
                throw new RestoreMismatchException(before, null, restoreError);
            }
            if (after != before)
                throw new RestoreMismatchException(before, after, failure);
        }
    }
}
