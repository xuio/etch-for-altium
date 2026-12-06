using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Reads Altium's active UI theme (IUITheme through the client's IUIThemeManager, the same source as Altium's own
/// DXP.DxpThemeManager) and turns it into an <see cref="EtchPalette"/>. Unlike DxpThemeManager it checks the theme's
/// "found" flag, so an unknown colour name falls back instead of turning black. Never throws: with no theme API the
/// panel uses the light fallback.
/// </summary>
internal static class EtchPanelTheme
{
    private static string? _themeId;
    private static EtchPalette? _palette;

    /// <summary>The palette for the current theme (cached per theme id).</summary>
    internal static EtchPalette Current
    {
        get
        {
            var id = ThemeId();
            if (_palette is null || !string.Equals(id, _themeId, StringComparison.Ordinal))
            {
                _palette = Read();
                _themeId = id;
            }
            return _palette;
        }
    }

    /// <summary>The active theme's id ("" when unknown); the panel re-applies colours when it changes.</summary>
    internal static string ThemeId()
    {
        try { return ThemeIdCore(); }
        catch (Exception) { return ""; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ThemeIdCore()
    {
        var theme = GlobalVars.UIThemeManager?.CurrentUITheme();
        return theme is null ? "" : (theme.GetHRID() ?? "") + "|" + (theme.GetLayoutId() ?? "");
    }

    private static EtchPalette Read()
    {
        try { return ReadCore(); }
        catch (Exception) { return EtchPanelLookCore.Light; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EtchPalette ReadCore()
    {
        var theme = GlobalVars.UIThemeManager?.CurrentUITheme();
        if (theme is null)
            return EtchPanelLookCore.Light;
        return EtchPanelLookCore.Build(name => theme.GetThemeColor(name, out var value) ? EtchPanelLookCore.FromColorRef(value) : null);
    }

    private static Font? _font;
    private static Font? _bold;
    private static Font? _small;

    /// <summary>Altium's panel font (Segoe UI 9 pt; Windows' default UI font when Segoe UI is missing).</summary>
    internal static Font Font => _font ??= Make(FontStyle.Regular, EtchPanelLookCore.FontSize);
    internal static Font Bold => _bold ??= Make(FontStyle.Bold, EtchPanelLookCore.FontSize);
    internal static Font Small => _small ??= Make(FontStyle.Regular, EtchPanelLookCore.FontSize - 0.75f);

    private static Font Make(FontStyle style, float size)
    {
        try
        {
            var font = new Font(EtchPanelLookCore.FontFamily, size, style, GraphicsUnit.Point);
            if (string.Equals(font.Name, EtchPanelLookCore.FontFamily, StringComparison.OrdinalIgnoreCase))
                return font;
            font.Dispose();
        }
        catch (Exception) { }
        return new Font(SystemFonts.DefaultFont, style);
    }

    /// <summary>Dark or light Windows scroll bars and list headers to match the theme. Cosmetic only; ignored on failure.</summary>
    internal static void ApplyScrollBars(Control control, bool dark)
    {
        try
        {
            if (control.IsHandleCreated)
                _ = SetWindowTheme(control.Handle, dark ? "DarkMode_Explorer" : "Explorer", null);
        }
        catch (Exception) { }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);
}
