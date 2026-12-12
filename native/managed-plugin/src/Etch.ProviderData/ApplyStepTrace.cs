using System;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// The native step a design.pcb apply was running when it failed (POURCONV5, ruling on AUTH1LIVE3): a bare COM
/// error such as "Catastrophic failure (0x8000FFFF (E_UNEXPECTED))" names no step, so the apply records each step
/// (index, phase, resource address, native call) before it runs and the journal and the error carry the last one.
/// </summary>
public sealed class ApplyStepTrace
{
    public int Index { get; private set; }
    public string Phase { get; private set; } = "prepare";
    public string? Address { get; private set; }
    public string NativeCall { get; private set; } = "";

    /// <summary>Record the step about to run; the next failure is attributed to it.</summary>
    public void Step(string phase, string? address, string nativeCall)
    {
        Index++;
        Phase = phase;
        Address = address;
        NativeCall = nativeCall;
    }

    /// <summary>The journal/error row of the current step; null before the first step (nothing native ran yet).</summary>
    public JsonObject? Failure(int settersDone) => Index == 0 ? null : new JsonObject
    {
        ["index"] = Index,
        ["phase"] = Phase,
        ["address"] = Address,
        ["native_call"] = NativeCall,
        ["setters_done"] = settersDone
    };

    /// <summary>Exception type and the method that threw it (TargetSite, available without symbols): for a COM error
    /// this is the interop method of the failing native call, finer than the step.</summary>
    public static string Site(Exception error) =>
        error.GetType().Name + (error.TargetSite is { } site ? " at " + (site.DeclaringType?.Name is { } type ? type + "." : "") + site.Name : "");

    /// <summary>The error text with the step appended, so a reply that shows only the message still names it.</summary>
    public string Describe(string error) => Index == 0 ? error : $"{error} [apply step {Index}: {Phase} {Address ?? "-"} {NativeCall}]";
}
