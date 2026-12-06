using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Shows the one-time "new Altium version" notice (<see cref="AltiumCompatNotice"/>) as one Messages-panel line and
/// one etch status panel line. Driven by the existing dispatcher timer tick (no notification handler of its own); it runs
/// once per process, on the first tick at least 5 s after load when no job runs and no dialog hard stop is latched. It
/// only suggests `etch upgrade check`; it never runs it and never opens a dialog.</summary>
internal static class AltiumCompatNotifier
{
    private static readonly DateTimeOffset LoadedUtc = DateTimeOffset.UtcNow;
    private static readonly TimeSpan After = TimeSpan.FromSeconds(5);
    private static bool _done;
    private static AltiumCompatNotice.Notice? _shown;

    internal static string StatePath => Path.Combine(ServerConfig.Root, "upgrade-gate", AltiumCompatNotice.StateFileName);

    /// <summary>UI-thread tick from the dispatcher timer.</summary>
    internal static void Tick(MainThreadDispatcher? dispatcher)
    {
        if (_done || DateTimeOffset.UtcNow - LoadedUtc < After || dispatcher is null || !dispatcher.DialogIsIdle || DialogPolicyMonitor.HardStop)
            return;
        _done = true;
        try
        {
            var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace;
            var manager = workspace is null ? null : IWorkspaceHelper.DM_MessagesManager(workspace);
            var hasUi = AutomationModule.MainWindowHandle != IntPtr.Zero && manager is not null;
            var snapshot = AltiumCompat.Current();
            var records = AltiumCompat.Records(out _);
            var notice = AltiumCompatNotice.Decide(AltiumCompat.NoticeInput(snapshot, ReloadableWorkerHost.Capabilities()), records,
                AltiumCompatNotice.ShownKeys(StatePath), hasUi);
            if (notice is null || manager is null)
                return;
            manager.AddMessage("[Warning]", notice.Message, "etch", "", "", "", -1, false, "", "");
            _shown = notice;
            AltiumCompatNotice.MarkShown(StatePath, notice, DateTimeOffset.UtcNow);
            AutomationModule.WriteDiagnostic("altium-compat-notice", notice.Message);
        }
        catch (Exception ex) { AutomationModule.WriteDiagnostic("altium-compat-notice-error", ex.ToString()); }
    }

    /// <summary>The etch status panel line for this session: the shown notice while it still holds (a new-build line goes
    /// away once a qualification record applies to the running build).</summary>
    internal static string? PanelLine()
    {
        if (_shown is not { } notice)
            return null;
        if (notice.Kind == AltiumCompatNotice.NewBuild && AltiumCompat.Records(out _).Any(r => AltiumCompatCore.Applies(r, notice.AltiumVersion, notice.Modules)))
            return null;
        return notice.Message;
    }
}
