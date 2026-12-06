namespace Etch.ProviderData;

/// <summary>When Altium is still starting. The plugin's listener opens while Altium still shows its start-up window
/// (<c>TStartUpWindow</c>); its main window (class <c>TDocumentForm</c>, the frame that hosts every editor) appears a few
/// seconds later. A document opened and shown before that gets no visible editor in this session, so a render failed
/// with EDITOR_CANVAS_NOT_FOUND after its 60 s editor wait, and a job running on the UI thread then also held up Altium's
/// own start. The dispatcher therefore starts no job until <see cref="MainWindowReady"/> is true (or
/// <see cref="MainWindowTimeoutMs"/> after the plugin loaded); queued jobs just wait, the UI thread stays free.
/// SDK-free so ProviderDataCli tests can check the decision.</summary>
public static class AltiumStartupCore
{
    /// <summary>Longest wait for the main window after the plugin loaded; then jobs run anyway.</summary>
    public const int MainWindowTimeoutMs = 180_000;

    public const string StartUpWindowClass = "TStartUpWindow";
    public const string MainWindowClass = "TDocumentForm";

    /// <summary>True when the visible top-level windows of the Altium process (class, client width, client height) include
    /// the main window at a usable size and no start-up window.</summary>
    public static bool MainWindowReady(IEnumerable<(string Class, int Width, int Height)> visibleTopWindows)
    {
        var mainWindow = false;
        foreach (var (windowClass, width, height) in visibleTopWindows)
        {
            if (string.Equals(windowClass, StartUpWindowClass, StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.Equals(windowClass, MainWindowClass, StringComparison.OrdinalIgnoreCase) && width >= 400 && height >= 250)
                mainWindow = true;
        }
        return mainWindow;
    }
}
