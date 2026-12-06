using System.Text.Json;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// Quiet Altium during mutating batch jobs (QuietPolicy: bulk.execute, change_set.apply, *.apply, *.converge without a
/// render/capture/preview step): the SDK's own batch brackets, IProcessControl.PreProcess/PostProcess (Altium defers
/// screen and panel updates while the process depth is above zero) and the Messages manager BeginUpdate/EndUpdate.
/// Always restored in the dispatcher's finally; a step that fails to enter is skipped, a restore error is logged and
/// never replaces the job's outcome. server.json "quietBatchWrites": false turns it off.
/// </summary>
internal static class QuietAltium
{
    /// <summary>Called by the action worker around the action; returns null when the job stays loud. The scope is
    /// also registered with <see cref="QuietGate"/>, so a capture or an expected dialog restores it early.</summary>
    internal static QuietScope? Begin(IClient client, string action, bool mutating, JsonElement parameters, Action<string, Exception> onError)
    {
        bool enabled;
        try { enabled = ServerConfig.Load().QuietBatchWrites; }
        catch (Exception) { enabled = false; }
        if (!QuietPolicy.ShouldQuiet(action, mutating, parameters, enabled))
            return null;
        var steps = new List<(string Name, Action Enter, Action Exit)>();
        var process = IClientHelper.GetProcessControl(client);
        if (process is not null)
        {
            var depthBefore = 0;
            steps.Add(("process", () =>
            {
                using var span = Prof.Span("quiet.enter", "process");
                depthBefore = process.GetProcessDepth();
                process.PreProcess(null, "");
            }, () =>
            {
                using var span = Prof.Span("quiet.exit", "process");
                process.PostProcess(null, "");
                // The dispatcher only starts a job at depth zero: never leave our bracket behind.
                for (var guard = 0; guard < 4 && process.GetProcessDepth() > depthBefore; guard++)
                    process.PostProcess(null, "");
            }));
        }
        var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace;
        var messages = workspace is null ? null : IWorkspaceHelper.DM_MessagesManager(workspace);
        if (messages is not null)
            steps.Add(("messages", () =>
            {
                using var span = Prof.Span("quiet.enter", "messages");
                messages.BeginUpdate();
            }, () =>
            {
                using var span = Prof.Span("quiet.exit", "messages");
                messages.EndUpdate();
            }));
        var scope = new QuietScope(steps, onError);
        QuietGate.Enter(scope);
        return scope;
    }
}
