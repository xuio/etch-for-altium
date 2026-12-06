using System.Drawing;
using System.Windows.Forms;

namespace Etch.Plugin;

/// <summary>
/// The panel's "Running" section: one row per running or queued job (action, client, label, a flat progress bar in
/// the theme's accent colour, "123 / 456", elapsed time and "about 2 min left"). Shown only while something runs or a
/// finished row is fading out. The panel's 1 s tick refreshes it while visible; while an action holds Altium's UI
/// thread the dispatcher's progress hook repaints it directly (at most ~4 times per second, only when visible).
/// </summary>
internal sealed class EtchRunningSection
{
    private static readonly HashSet<EtchRunningSection> Live = [];
    private readonly EtchRunningView _view = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _fade = new() { Interval = 100 };
    private bool _shown = true;

    internal EtchRunningSection()
    {
        Section = new EtchSection("Running", fill: false);
        Section.Body.Controls.Add(_view);
        SetShown(false);
        _fade.Tick += (_, _) => Guard(() => { if (!RefreshRows()) _fade.Stop(); });
        _view.HandleCreated += (_, _) => Guard(() =>
        {
            Live.Add(this);
            MainThreadDispatcher.JobProgressPublished ??= OnProgressPublished;
        });
        _view.HandleDestroyed += (_, _) => { Live.Remove(this); _fade.Stop(); };
    }

    internal EtchSection Section { get; }

    /// <summary>Re-read the dispatcher and repaint; returns true while a finished row is still fading.</summary>
    internal bool RefreshRows()
    {
        var dispatcher = AutomationModule.JobDispatcher;
        var (running, queued) = dispatcher is null ? (null, Array.Empty<ManagedJob>()) : dispatcher.ProgressJobs();
        var rows = new List<EtchRunningRow>();
        if (running is not null)
            rows.Add(Row(running, running.Progress?.Snapshot(), null));
        // At most MaxQueuedRows queued rows (the header note counts them all), so a burst does not push the panel away.
        for (var i = 0; i < Math.Min(queued.Length, JobProgressRows.MaxQueuedRows); i++)
            rows.Add(Row(queued[i], null, i));
        var fading = _view.SetRows(rows, DateTime.UtcNow);   // invalidates the rows only when something shows
        SetShown(_view.RowCount > 0);
        if (_shown)
        {
            var height = Section.Body.Padding.Vertical + _view.RowCount * EtchRunningView.RowHeight;
            if (Section.BodyHeight != height) Section.BodyHeight = height;
            Section.Note = running is null ? "" : queued.Length > 0 ? $"{queued.Length} queued" : "";
        }
        if (fading && !_fade.Enabled) _fade.Start();
        return fading;
    }

    private static EtchRunningRow Row(ManagedJob job, JobProgressSnapshot? progress, int? queueIndex)
    {
        var client = AccessLogCore.ParseClient(job.ClientHeader);
        return new EtchRunningRow(job.Id, job.Action, JobProgressRows.ClientText(client.Kind, client.Label, IsRemote(job.RemoteAddress)), progress, queueIndex);
    }

    // Same rule as the Connected clients section: neither loopback nor one of this machine's own addresses.
    private static bool IsRemote(string? address) => EtchClients.Table.IsRemoteHere(address);

    private void SetShown(bool shown)
    {
        if (_shown == shown) return;
        _shown = shown;
        Section.Visible = shown;
    }

    /// <summary>The dispatcher's publish hook: runs on the reporting thread; repaints only on the UI thread and only a
    /// visible panel (an action that reports from a worker thread waits for the next tick).</summary>
    private static void OnProgressPublished()
    {
        if (!AutomationModule.IsUiThread)
            return;   // Live and the controls belong to the UI thread; the 1 s tick catches up
        foreach (var section in Live.ToArray())
            section.Guard(() =>
            {
                var view = section._view;
                if (!view.IsHandleCreated || view.InvokeRequired || !IsReallyVisible(section.Section.Parent))
                    return;
                var wasShown = section._shown;
                section.RefreshRows();
                // The UI thread is busy in the action, so nothing paints unless we do: paint only the Running rows
                // (their own window, WM_PAINT only, no message pump). Only when the section appears or goes (once per
                // job) is the panel below repainted, because the sections moved.
                if (wasShown != section._shown)
                    section.Section.Parent?.Refresh();
                else
                    section._view.Update();
            });
    }

    private static bool IsReallyVisible(Control? control)
    {
        for (var current = control; current is not null; current = current.Parent)
            if (!current.Visible) return false;
        return control is not null;
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception) { }   // the Running section must never throw into Altium or into the action
    }
}

internal sealed record EtchRunningRow(string Id, string Action, string Client, JobProgressSnapshot? Progress, int? QueueIndex);

/// <summary>Owner-drawn running/queued rows: flat, theme colours, no WinForms progress bar.</summary>
internal sealed class EtchRunningView : Control, IEtchThemed
{
    internal const int RowHeight = 54;
    internal const double FadeSeconds = 1.5;
    private EtchPalette _palette = EtchPanelLookCore.Light;
    private List<(EtchRunningRow Row, DateTime? FinishedUtc)> _rows = [];

    internal EtchRunningView()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        SetStyle(ControlStyles.Selectable, false);
    }

    internal int RowCount => _rows.Count;

    public void Apply(EtchPalette palette)
    {
        _palette = palette;
        BackColor = palette.Body;
        ForeColor = palette.Text;
        Invalidate();
    }

    /// <summary>New rows; a row that disappeared stays as a fading "finished" row for <see cref="FadeSeconds"/>.
    /// Returns true while a row is fading.</summary>
    internal bool SetRows(List<EtchRunningRow> rows, DateTime now)
    {
        var next = rows.Select(row => (row, (DateTime?)null)).ToList();
        foreach (var (row, finished) in _rows)
        {
            if (rows.Any(item => item.Id == row.Id) || row.QueueIndex is not null)
                continue;
            var at = finished ?? now;
            if ((now - at).TotalSeconds < FadeSeconds)
                next.Add((row, at));
        }
        // Repaint only while something shows (a running row's time/ETA/indeterminate block moves every tick).
        if (next.Count > 0 || _rows.Count > 0) Invalidate();
        _rows = next;
        return _rows.Any(item => item.FinishedUtc is not null);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            var g = e.Graphics;
            g.Clear(_palette.Body);
            var now = DateTime.UtcNow;
            for (var i = 0; i < _rows.Count; i++)
                PaintRow(g, new Rectangle(0, i * RowHeight, Width, RowHeight), _rows[i].Row, _rows[i].FinishedUtc, now);
        }
        catch (Exception) { }
    }

    private void PaintRow(Graphics g, Rectangle bounds, EtchRunningRow row, DateTime? finished, DateTime now)
    {
        var alpha = finished is { } at ? JobProgressRows.FadeAlpha((now - at).TotalSeconds, FadeSeconds) : 1.0;
        Color Fade(Color colour) => JobProgressRows.Blend(colour, _palette.Body, alpha);
        var font = EtchPanelTheme.Font;
        var bold = EtchPanelTheme.Bold;
        var small = EtchPanelTheme.Small;
        var right = TextFormatFlags.Right | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var left = TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        var width = Math.Max(10, bounds.Width - 4);

        // Line 1: action (bold) and client.
        var clientWidth = Math.Min(width / 2, TextRenderer.MeasureText(row.Client, small).Width + 4);
        TextRenderer.DrawText(g, row.Action, bold, new Rectangle(bounds.X, bounds.Y + 2, width - clientWidth - 4, 17), Fade(_palette.Text), left);
        TextRenderer.DrawText(g, row.Client, small, new Rectangle(bounds.X + width - clientWidth, bounds.Y + 3, clientWidth, 16), Fade(_palette.Subtle), right);

        // Line 2: the bar (flat track, accent fill; indeterminate = a moving block).
        var bar = new Rectangle(bounds.X, bounds.Y + 22, width, 6);
        using (var track = new SolidBrush(Fade(_palette.Field)))
            g.FillRectangle(track, bar);
        using (var border = new Pen(Fade(_palette.Border)))
            g.DrawRectangle(border, bar.X, bar.Y, bar.Width - 1, bar.Height - 1);
        var fill = finished is not null ? 1.0 : row.QueueIndex is not null || row.Progress is null ? (double?)0 : JobProgressText.Fraction(row.Progress);
        var tone = row.Progress?.Stalled == true ? _palette.Warning : _palette.Accent;
        using (var brush = new SolidBrush(Fade(tone)))
        {
            if (fill is { } f)
            {
                if (f > 0) g.FillRectangle(brush, bar.X, bar.Y, Math.Max(2, (int)Math.Round(bar.Width * f)), bar.Height);
            }
            else
            {
                var (start, length) = JobProgressRows.IndeterminateBlock(now, bar.Width);
                g.FillRectangle(brush, bar.X + start, bar.Y, length, bar.Height);
            }
        }

        // Line 3: label left; count and timing right.
        string label, detail;
        if (finished is not null)
        {
            label = "finished";
            detail = row.Progress is { } last ? JobProgressText.Elapsed(last.ElapsedSeconds) : "";
        }
        else if (row.QueueIndex is { } ahead)
        {
            label = JobProgressText.Queued(ahead);
            detail = "";
        }
        else
        {
            var progress = row.Progress;
            label = progress?.Label ?? "starting";
            var count = progress is null ? "" : JobProgressText.Count(progress.Done, progress.Total);
            var timing = progress is null ? "" : JobProgressText.Timing(progress);
            detail = count.Length == 0 ? timing : timing.Length == 0 ? count : count + "  " + timing;
        }
        var detailWidth = Math.Min(width * 3 / 5, TextRenderer.MeasureText(detail, font).Width + 4);
        TextRenderer.DrawText(g, label, font, new Rectangle(bounds.X, bounds.Y + 31, width - detailWidth - 4, 17), Fade(_palette.Subtle), left);
        TextRenderer.DrawText(g, detail, font, new Rectangle(bounds.X + width - detailWidth, bounds.Y + 31, detailWidth, 17), Fade(_palette.Text), right);
    }
}
