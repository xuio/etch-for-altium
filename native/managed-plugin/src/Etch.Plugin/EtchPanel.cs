using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Forms;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// The docked Altium panel "etch" (View ▸ Panels / the Panels button, like Properties): registered the way Altium's own
/// managed modules register theirs (manifest PanelInfo block + a ServerPanelView over a ServerPanelForm, added to the
/// server module and the client). Everything inside is <see cref="EtchPanelContent"/>. When registration fails on an
/// Altium (missing or changed panel API, any exception) the plugin keeps running and the menu command opens the
/// floating <see cref="EtchStatusPanel"/> instead: never a broken panel, never an exception into Altium's startup.
/// </summary>
internal static class EtchPanel
{
    /// <summary>The panel's view name and caption; equals the PanelInfo Name in manifest/Etch.Plugin.ins.</summary>
    internal const string Name = "etch";
    private static IServerView? _view;   // interface-typed: loading EtchPanel never needs the panel types
    private static string? _error;

    internal static bool Registered => _view is not null;
    internal static string? Error => _error;

    /// <summary>Called once from the server module constructor (UI thread). Never throws.</summary>
    internal static void Register(ServerModule module, IClient client)
    {
        try { RegisterCore(module, client); }
        catch (Exception ex)
        {
            _view = null;
            _error = ex.GetType().Name + ": " + ex.Message;
            AutomationModule.WriteDiagnostic("etch-panel-register-error", ex.ToString());
        }
    }

    // Separate, never inlined: a missing panel type on a future Altium fails here (TypeLoadException) inside Register's catch.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterCore(ServerModule module, IClient client)
    {
        var view = new EtchPanelView(new EtchPanelForm(), Name, Name);
        module.AddServerView(view);
        client.AddServerView(view);
        _view = view;
        // First-open placement runs from a 1 s UI timer (Altium does not call ApplicationIdle on this module).
        _client = client;
        _placementTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _placementTimer.Tick += (_, _) => PlacementTick();
    }

    private static int _idleTicks;
    private static bool _placementDone;
    private static IClient? _client;
    private static System.Windows.Forms.Timer? _placementTimer;

    /// <summary>Starts the first-open timer (after the module is fully constructed). Never throws.</summary>
    internal static void StartPlacement()
    {
        try { _placementTimer?.Start(); }
        catch (Exception ex) { AutomationModule.WriteDiagnostic("etch-panel-placement-error", ex.ToString()); }
    }

    private static void PlacementTick()
    {
        OnIdle(_client);
        if (_placementDone)
        {
            try { _placementTimer?.Stop(); _placementTimer?.Dispose(); _placementTimer = null; }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// First-open placement, called once a second from the placement timer until done. Once per installation
    /// (no <see cref="EtchPanelPlacementCore.FileName"/> marker yet) the panel is made visible in the main window without
    /// taking focus; Altium has no saved layout entry for it, so it opens floating and the user docks it wherever they
    /// like. The marker is written right after, and etch never opens,
    /// moves or docks the panel again: closing, floating or moving it is the user's layout, which Altium saves and
    /// restores. A panel already open in the restored layout only gets the marker. Never throws.
    /// </summary>
    internal static void OnIdle(IClient? client)
    {
        if (_placementDone)
            return;
        try
        {
            if (_view is null || client is null || ++_idleTicks < EtchPanelPlacementCore.SettleTicks)
                return;
            var marker = MarkerPath;
            if (!EtchPanelPlacementCore.FirstOpenOwed(marker))
            {
                _placementDone = true;
                return;
            }
            var outcome = OpenFirstTime(client);
            if (outcome is null)
            {
                // No main window or GUI manager yet: try again on a later tick, then give up for this session.
                if (_idleTicks >= EtchPanelPlacementCore.GiveUpTicks)
                {
                    _placementDone = true;
                    AutomationModule.WriteDiagnostic("etch-panel-placement-error", "No Altium main window or GUI manager after " + _idleTicks + " idle ticks; the panel was not opened.");
                }
                return;
            }
            _placementDone = true;
            EtchPanelPlacementCore.WriteMarker(marker, DateTimeOffset.UtcNow, outcome);
        }
        catch (Exception ex)
        {
            _placementDone = true;
            AutomationModule.WriteDiagnostic("etch-panel-placement-error", ex.ToString());
        }
    }

    /// <summary>"opened", "already-open" (layout restored it), or null when Altium is not ready yet.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? OpenFirstTime(IClient client)
    {
        var gui = IClientHelper.GetGUIManager(client);
        if (gui is null || client.GetMainWindowHandle() == 0)
            return null;
        if (gui.GetPanelIsOpenInAnyForm(Name))
            return "already-open";
        gui.SetPanelVisibleInCurrentForm(Name, true);   // visible, not active: no focus taken from the user's document
        return "opened";
    }

    internal static string MarkerPath => Path.Combine(ServerConfig.Root, EtchPanelPlacementCore.FileName);

    /// <summary>Altium asks the module for the view by name (restored layouts). Null for any other name or on failure.</summary>
    internal static IServerView? Find(string name) => string.Equals(name, Name, StringComparison.OrdinalIgnoreCase) ? _view : null;

    /// <summary>The menu command: shows and focuses the docked panel; returns false when the caller should fall back to
    /// the floating window. Never throws.</summary>
    internal static bool Show(IClient? client)
    {
        try
        {
            if (_view is null || client is null) return false;
            return ShowCore(client);
        }
        catch (Exception ex)
        {
            AutomationModule.WriteDiagnostic("etch-panel-show-error", ex.ToString());
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ShowCore(IClient client)
    {
        var gui = IClientHelper.GetGUIManager(client);
        if (gui is null) return false;
        gui.SetPanelVisibleInCurrentForm(Name, true);
        gui.SetPanelActiveInCurrentForm(Name);
        return true;
    }
}

/// <summary>The panel form Altium docks (light/dark from Altium's UI theme via the content).</summary>
public sealed class EtchPanelForm : ServerPanelForm
{
    /// <summary>Creates the form with the etch panel content.</summary>
    public EtchPanelForm()
    {
        Text = EtchPanel.Name;
        Controls.Add(new EtchPanelContent { Dock = DockStyle.Fill });
    }
}

/// <summary>The server view Altium lists under Panels (public: Altium reaches it through COM, like its own views).</summary>
public sealed class EtchPanelView : ServerPanelView
{
    /// <summary>Wraps the panel form under the given view name and caption.</summary>
    public EtchPanelView(ServerPanelForm form, string viewName, string caption) : base(form, viewName, caption) { }
}
