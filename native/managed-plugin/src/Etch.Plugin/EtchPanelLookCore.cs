using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// The colours of the etch panel, resolved from Altium's active UI theme (light or dark). Every colour comes from the
/// theme by name when Altium has it; a colour the theme does not have is derived from the theme's own panel and text
/// colours, so a missing name never leaves a light patch in the dark theme. Pure: no Altium or WinForms types, so the
/// test tool runs it on any OS.
/// </summary>
internal sealed record EtchPalette(
    bool IsDark,
    Color Body,
    Color Text,
    Color Subtle,
    Color Disabled,
    Color Header,
    Color HeaderText,
    Color Border,
    Color Field,
    Color List,
    Color Selection,
    Color SelectionText,
    Color Hover,
    Color Pressed,
    Color Accent,
    Color Ok,
    Color Warning,
    Color Error,
    Color Idle);

/// <summary>The status-dot tone of one panel line.</summary>
internal enum EtchTone { Idle, Ok, Warning, Error, Remote }

/// <summary>Updates a list in place: only rows whose text or tone changed are touched (no clear/re-add on refresh, so
/// an unchanged refresh repaints nothing).</summary>
internal static class EtchListSync
{
    internal static bool Same<TTone>(System.Collections.IList items, IList<TTone> tones, IReadOnlyList<(string Text, TTone Tone)> next)
    {
        if (items.Count != next.Count || tones.Count != next.Count) return false;
        for (var i = 0; i < next.Count; i++)
            if (!Equals(items[i] as string, next[i].Text) || !EqualityComparer<TTone>.Default.Equals(tones[i], next[i].Tone)) return false;
        return true;
    }

    /// <summary>Returns the number of rows touched (set, added or removed).</summary>
    internal static int Apply<TTone>(System.Collections.IList items, IList<TTone> tones, IReadOnlyList<(string Text, TTone Tone)> next)
    {
        var touched = 0;
        while (tones.Count < items.Count) tones.Add(default!);
        var common = Math.Min(items.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            var changed = false;
            if (!Equals(items[i] as string, next[i].Text)) { items[i] = next[i].Text; changed = true; }
            if (!EqualityComparer<TTone>.Default.Equals(tones[i], next[i].Tone)) { tones[i] = next[i].Tone; changed = true; }
            if (changed) touched++;
        }
        for (var i = common; i < next.Count; i++) { items.Add(next[i].Text); tones.Add(next[i].Tone); touched++; }
        while (items.Count > next.Count) { items.RemoveAt(items.Count - 1); touched++; }
        while (tones.Count > next.Count) tones.RemoveAt(tones.Count - 1);
        return touched;
    }
}

internal static class EtchPanelLookCore
{
    /// <summary>Access-log column widths for the panel width. Columns in <paramref name="hideOrder"/> are dropped (width 0)
    /// until the rest fits, and also whenever they would end up narrower than their readable minimum (no "N…" stubs);
    /// spare width goes to <paramref name="stretch"/>, or to <paramref name="fallbackStretch"/> when that one is hidden.
    /// Columns that cannot be hidden shrink in proportion (at least 28 px) only when nothing hideable is left.</summary>
    internal static int[] FitColumns(int[] designed, int[] minReadable, int[] hideOrder, int stretch, int fallbackStretch, int available)
    {
        var shown = (int[])designed.Clone();
        foreach (var hide in hideOrder)
        {
            if (shown.Sum() <= available) break;
            if (hide >= 0 && hide < shown.Length) shown[hide] = 0;
        }
        while (true)
        {
            var widths = new int[shown.Length];
            var total = Math.Max(1, shown.Sum());
            if (total <= available)
            {
                Array.Copy(shown, widths, shown.Length);
                var target = stretch >= 0 && stretch < shown.Length && shown[stretch] > 0 ? stretch : fallbackStretch;
                if (target >= 0 && target < shown.Length && shown[target] > 0) widths[target] += available - total;
            }
            else
            {
                var scale = Math.Max(0, available) / (double)total;
                for (var i = 0; i < shown.Length; i++) widths[i] = shown[i] == 0 ? 0 : Math.Max(28, (int)(shown[i] * scale));
            }
            var squeezed = hideOrder.FirstOrDefault(h => h >= 0 && h < widths.Length && widths[h] > 0 && widths[h] < minReadable[h], -1);
            if (squeezed < 0) return widths;
            shown[squeezed] = 0;
        }
    }

    /// <summary>The row-details box (and its Copy button) shows only for a selected row.</summary>
    internal static bool RowDetailsVisible(int selectedIndex, int rowCount) => selectedIndex >= 0 && selectedIndex < rowCount;

    /// <summary>Altium's UI font (the X2 shell and its panels).</summary>
    internal const string FontFamily = "Segoe UI";
    internal const float FontSize = 9f;
    internal const int SectionHeaderHeight = 26;
    internal const int RowHeight = 22;
    internal const int LineHeight = 20;

    /// <summary>
    /// Theme colour names, in lookup order per slot. The first name of each slot is one Altium's own SDK theme manager
    /// (DXP.DxpThemeManager) reads, so it exists in every theme; later names are optional refinements.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string[]> ThemeNames = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["Body"] = ["PanelBackgroundColor"],
        ["Text"] = ["TextColor"],
        ["Subtle"] = ["SubtitleColor"],
        ["Disabled"] = ["TextDisabledColor"],
        ["Header"] = ["HeaderBackgroundColor"],
        ["HeaderText"] = ["TitleColor"],
        ["Border"] = ["ControlBorderColor"],
        ["Field"] = ["FieldBackgroundColor"],
        ["List"] = ["ListBackgroundColor"],
        ["Selection"] = ["ListItemBackgroundSelectedColor"],
        ["SelectionText"] = ["ContentItemSelectedColor"],
        ["Hover"] = ["ListItemBackgroundHoverColor", "ControlBackgroundHoverColor"],
        ["Pressed"] = ["ControlBackgroundPressedColor"],
        ["Accent"] = ["FocusBorderColor", "ControlBlueBackgroundColor"],
        ["Ok"] = ["ValidText"],
        ["Warning"] = ["WarningTextColor"],
        ["Error"] = ["ErrorColor"],
    };

    /// <summary>The light fallback (Altium 26 light theme look); used only for colours the theme cannot give.</summary>
    internal static readonly EtchPalette Light = new(false,
        Body: Rgb(0xF4F4F4), Text: Rgb(0x1E1E1E), Subtle: Rgb(0x6B6B6B), Disabled: Rgb(0xA0A0A0),
        Header: Rgb(0xE8E8E8), HeaderText: Rgb(0x1E1E1E), Border: Rgb(0xC8C8C8), Field: Rgb(0xFFFFFF), List: Rgb(0xFFFFFF),
        Selection: Rgb(0xCCE4F7), SelectionText: Rgb(0x1E1E1E), Hover: Rgb(0xE5F1FB), Pressed: Rgb(0xD0D0D0),
        Accent: Rgb(0x2A7BD3), Ok: Rgb(0x2E9E4F), Warning: Rgb(0xD98A00), Error: Rgb(0xD13438), Idle: Rgb(0x9A9A9A));

    /// <summary>The dark fallback (Altium 26 dark theme look).</summary>
    internal static readonly EtchPalette Dark = new(true,
        Body: Rgb(0x2B2B2B), Text: Rgb(0xE0E0E0), Subtle: Rgb(0xA0A0A0), Disabled: Rgb(0x6E6E6E),
        Header: Rgb(0x353535), HeaderText: Rgb(0xF0F0F0), Border: Rgb(0x4A4A4A), Field: Rgb(0x1F1F1F), List: Rgb(0x252525),
        Selection: Rgb(0x264F78), SelectionText: Rgb(0xFFFFFF), Hover: Rgb(0x3A3D41), Pressed: Rgb(0x505050),
        Accent: Rgb(0x4C9AE8), Ok: Rgb(0x4EC273), Warning: Rgb(0xE6A23C), Error: Rgb(0xF05A5E), Idle: Rgb(0x7A7A7A));

    /// <summary>
    /// The palette for the active theme. <paramref name="theme"/> returns a theme colour by name, or null when the theme
    /// does not define it (or there is no theme). Light or dark follows the theme's panel colour; every slot the theme
    /// cannot give falls back to the matching light/dark default, or (hover, header, pressed) to a blend of the theme's
    /// own body and text colours so it stays in the same tonal range.
    /// </summary>
    internal static EtchPalette Build(Func<string, Color?> theme)
    {
        Color? Find(string slot)
        {
            foreach (var name in ThemeNames[slot])
            {
                Color? value;
                try { value = theme(name); }
                catch (Exception) { value = null; }
                if (value is { } color)
                    return Color.FromArgb(255, color.R, color.G, color.B);
            }
            return null;
        }
        // No panel colour = no usable theme (no client, or a theme API that throws): the whole light fallback.
        if (Find("Body") is not { } bodyColor)
            return Light;
        var dark = IsDark(bodyColor);
        var basis = dark ? Dark : Light;
        var text = Find("Text") is { } t && Contrast(t, bodyColor) >= 3.0 ? t : basis.Text;
        Color Or(string slot, Color fallback) => Find(slot) ?? fallback;
        // A theme colour equal to the body (some themes paint headers flat) would erase the section header: derive instead.
        Color Distinct(string slot, Color derived) => Find(slot) is { } c && Distance(c, bodyColor) > 6 ? c : derived;
        var list = Or("List", bodyColor);
        return new EtchPalette(dark,
            Body: bodyColor,
            Text: text,
            Subtle: Or("Subtle", Blend(bodyColor, text, 0.62)),
            Disabled: Or("Disabled", Blend(bodyColor, text, 0.40)),
            Header: Distinct("Header", Blend(bodyColor, text, dark ? 0.07 : 0.05)),
            HeaderText: Or("HeaderText", text),
            Border: Distinct("Border", Blend(bodyColor, text, dark ? 0.20 : 0.18)),
            Field: Or("Field", basis.Field),
            List: list,
            Selection: Distinct("Selection", basis.Selection),
            SelectionText: Or("SelectionText", basis.SelectionText),
            Hover: Distinct("Hover", Blend(list, text, dark ? 0.10 : 0.06)),
            Pressed: Distinct("Pressed", Blend(bodyColor, text, dark ? 0.18 : 0.14)),
            Accent: Or("Accent", basis.Accent),
            Ok: Or("Ok", basis.Ok),
            Warning: Or("Warning", basis.Warning),
            Error: Or("Error", basis.Error),
            Idle: Blend(bodyColor, text, 0.45));
    }

    internal static Color ToneColor(EtchPalette palette, EtchTone tone) => tone switch
    {
        EtchTone.Ok => palette.Ok,
        EtchTone.Warning => palette.Warning,
        EtchTone.Error => palette.Error,
        EtchTone.Remote => palette.Warning,   // remote access stands out (amber); local stays green, refused red
        _ => palette.Idle,
    };

    /// <summary>Altium theme colours arrive as Windows COLORREF integers (0x00BBGGRR).</summary>
    internal static Color FromColorRef(int value) => Color.FromArgb(255, value & 0xFF, (value >> 8) & 0xFF, (value >> 16) & 0xFF);

    internal static bool IsDark(Color color) => RelativeLuminance(color) < 0.4;

    internal static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        int Mix(int a, int b) => (int)Math.Round(a + (b - a) * amount);
        return Color.FromArgb(255, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    /// <summary>WCAG contrast ratio of two colours (1 = none, 21 = black on white).</summary>
    internal static double Contrast(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(int value)
        {
            var c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static int Distance(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private static Color Rgb(int rgb) => Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);

    // ------------------------------------------------------------------ panel lines

    /// <summary>Dot tone of the plugin line: green when HTTP listens and the worker is ready.</summary>
    internal static EtchTone PluginTone(string httpState, bool workerReady) =>
        httpState.Contains("listening", StringComparison.OrdinalIgnoreCase) ? (workerReady ? EtchTone.Ok : EtchTone.Warning) : EtchTone.Error;

    /// <summary>Dot tone of the compatibility line.</summary>
    internal static EtchTone CompatTone(bool hostIncompatible, int hidden, bool anyUnqualified) =>
        hostIncompatible ? EtchTone.Error : hidden > 0 || anyUnqualified ? EtchTone.Warning : EtchTone.Ok;

    /// <summary>Dot tone of an access-log row from its result text.</summary>
    internal static EtchTone ResultTone(string result, bool isError)
    {
        if (isError)
            return EtchTone.Error;
        if (result.Contains("cancel", StringComparison.OrdinalIgnoreCase) || result.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || result.Contains("running", StringComparison.OrdinalIgnoreCase) || result.Contains("queued", StringComparison.OrdinalIgnoreCase))
            return EtchTone.Warning;
        return EtchTone.Ok;
    }

    /// <summary>Dot tone of a document row: fresh = ok, failed = error, stale/queued/running = pending.</summary>
    internal static EtchTone DocumentTone(string state) => state switch
    {
        "fresh" => EtchTone.Ok,
        "failed" => EtchTone.Error,
        "stale" or "queued" or "running" => EtchTone.Warning,
        _ => EtchTone.Idle,
    };

    /// <summary>Dot tone of a client row: refused = error, remote = accent (stands out), local active = ok, idle = grey.</summary>
    internal static EtchTone ClientTone(bool refused, bool remote, bool active) =>
        refused ? EtchTone.Error : !active ? EtchTone.Idle : remote ? EtchTone.Remote : EtchTone.Ok;

    /// <summary>The access-log search box: every whitespace-separated word must occur (case-insensitive) in one of the
    /// row's shown fields. An empty search matches every row.</summary>
    internal static bool MatchesSearch(string? search, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(search))
            return true;
        foreach (var word in search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!fields.Any(field => field is not null && field.Contains(word, StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }
}

/// <summary>
/// First open of the panel. The panel opens by itself once, on the first Altium start with etch installed; Altium
/// shows a panel it has no saved layout for as a floating window (without focus). The user docks it wherever they like;
/// Altium keeps the spot after File > Exit. After that the marker file exists and etch never opens, moves or docks the
/// panel again: the layout the user saves in Altium decides. A panel already open in the restored layout (installed by
/// an older build) only gets the marker.
/// </summary>
internal static class EtchPanelPlacementCore
{
    internal const string FileName = "etch-panel-placement.json";
    internal const string Schema = "etch.panel-placement/1";
    /// <summary>Seconds (timer ticks) to wait after start so Altium has restored its own layout first.</summary>
    internal const int SettleTicks = 5;
    /// <summary>Seconds after which the first open is given up for this session (no main window, no GUI manager).</summary>
    internal const int GiveUpTicks = 300;

    /// <summary>True when the first open is still owed: no marker. An unreadable marker counts as done (never reopen).</summary>
    internal static bool FirstOpenOwed(string markerPath)
    {
        try { return !File.Exists(markerPath); }
        catch (Exception) { return false; }
    }

    internal static void WriteMarker(string markerPath, DateTimeOffset utc, string outcome)
    {
        var json = new JsonObject
        {
            ["schema"] = Schema,
            ["first_open_utc"] = utc.ToUniversalTime().ToString("O"),
            ["outcome"] = outcome,
        };
        Save(markerPath, json);
    }

    private static void Save(string markerPath, JsonObject json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
        var temp = markerPath + ".tmp";
        File.WriteAllText(temp, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, markerPath, overwrite: true);
    }
}
