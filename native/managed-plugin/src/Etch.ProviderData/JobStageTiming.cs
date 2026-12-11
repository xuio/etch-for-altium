namespace Etch.ProviderData;

// F31: a job whose action throws still reports where its time went. The dispatcher times its stages with one
// stopwatch that it restarts after each recorded stage; on a throw the open stage was never recorded, so its time
// leaked into lifecycle_finish. RecordFailure books the elapsed time on the stage that was open when the job threw.
public static class JobStageTiming
{
    // The stage that was open: dispatch_preflight until it was recorded, then native_action (writer lease + action)
    // until that was recorded; null when both were recorded (the throw came after the action returned).
    public static string? OpenStage(IDictionary<string, double> timings) =>
        !timings.ContainsKey("dispatch_preflight") ? "dispatch_preflight"
        : !timings.ContainsKey("native_action") ? "native_action"
        : null;

    // Records elapsedMs on the open stage and returns its name (null = nothing was open; the caller then keeps its
    // stopwatch running so the time stays with the next stage, as before).
    public static string? RecordFailure(IDictionary<string, double> timings, double elapsedMs)
    {
        var stage = OpenStage(timings);
        if (stage is not null)
            timings[stage] = Math.Round(elapsedMs, 3);
        return stage;
    }
}
