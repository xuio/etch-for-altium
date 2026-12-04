using System.IO;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Minimal in-AD etch status: per-document freshness, the export-on-save toggle and one Sync button
/// (the selected row, else the focused document). Errors show in the panel text, never as a dialog, and no
/// exception ever leaves a panel event into Altium.</summary>
internal sealed class EtchStatusPanel : Form
{
    private readonly CheckBox _exportOnSave = new() { Dock = DockStyle.Top, Height = 24, Text = "Export on save" };
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly Label _receipt = new() { Dock = DockStyle.Bottom, Height = 36, AutoEllipsis = true };
    private readonly Button _sync = new() { Dock = DockStyle.Bottom, Height = 32, Text = "Sync to etch" };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };
    private readonly List<string?> _rowPaths = [];
    private bool _showingSetting;
    private bool _writingSetting;
    private string? _settingError;
    private DateTimeOffset _settingErrorUtc;

    internal EtchStatusPanel()
    {
        Text = "etch";
        Width = 420;
        Height = 244;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Controls.Add(_list);
        Controls.Add(_exportOnSave);
        Controls.Add(_receipt);
        Controls.Add(_sync);
        _sync.Click += (_, _) => Guarded("panel-sync-failed", () =>
        {
            var index = _list.SelectedIndex;
            EtchLibrarySync.SyncFromUi(index >= 0 && index < _rowPaths.Count ? _rowPaths[index] : null);
            RefreshStatus();
        });
        _list.DoubleClick += (_, _) => Guarded("panel-sync-failed", () =>
        {
            var index = _list.SelectedIndex;
            if (index >= 0 && index < _rowPaths.Count && _rowPaths[index] is { } path)
                EtchLibrarySync.SyncFromUi(path);
            RefreshStatus();
        });
        _exportOnSave.CheckedChanged += async (_, _) =>
        {
            if (_showingSetting || _writingSetting)
                return;
            _writingSetting = true;
            _exportOnSave.Enabled = false;
            try
            {
                await EtchLibrarySync.SetExportOnSaveAsync(_exportOnSave.Checked);
                _settingError = null;
            }
            catch (Exception exception)
            {
                _settingError = "Export on save not changed: " + exception.Message;
                _settingErrorUtc = DateTimeOffset.UtcNow;
                try { EtchLibrarySync.WriteReceipt(null, "export-on-save-set-failed", exception.Message, null); }
                catch (Exception) { }
            }
            finally
            {
                _writingSetting = false;
                _exportOnSave.Enabled = true;
            }
            Guarded("panel-refresh-failed", RefreshStatus);
        };
        _refresh.Tick += (_, _) => Guarded("panel-refresh-failed", RefreshStatus);
        Load += (_, _) => { Guarded("panel-refresh-failed", RefreshStatus); _refresh.Start(); };
        FormClosed += (_, _) => _refresh.Stop();
    }

    private void Guarded(string receipt, Action action)
    {
        try { action(); }
        catch (Exception exception)
        {
            try
            {
                _receipt.Text = "Error: " + exception.Message;
                EtchLibrarySync.WriteReceipt(null, receipt, exception.Message, null);
            }
            catch (Exception) { }
        }
    }

    internal void RefreshStatus()
    {
        var setting = EtchLibrarySync.ExportOnSave();
        if (!_writingSetting)
        {
            _showingSetting = true;
            try { _exportOnSave.Checked = setting.Enabled; }
            finally { _showingSetting = false; }
        }
        // A failed toggle stays visible for 10 s, then the normal status line returns.
        if (_settingError is not null && DateTimeOffset.UtcNow - _settingErrorUtc > TimeSpan.FromSeconds(10))
            _settingError = null;
        var rows = EtchLibrarySync.Snapshot();
        var selected = _list.SelectedIndex >= 0 && _list.SelectedIndex < _rowPaths.Count ? _rowPaths[_list.SelectedIndex] : null;
        _list.BeginUpdate();
        _list.Items.Clear();
        _rowPaths.Clear();
        foreach (var row in rows)
        {
            _list.Items.Add($"{Path.GetFileName(row.Path)}  {row.State}  {row.Source}");
            _rowPaths.Add(row.Path);
        }
        if (_list.Items.Count == 0)
        {
            _list.Items.Add(EtchLibrarySync.FocusedLibraryPath() is { } focused
                ? $"{Path.GetFileName(focused)}  idle"
                : "No managed library focused.");
            _rowPaths.Add(null);
        }
        if (selected is not null && _rowPaths.IndexOf(selected) is var keep and >= 0)
            _list.SelectedIndex = keep;
        _list.EndUpdate();
        var failed = rows.Where(value => value.State == "failed" && !string.IsNullOrWhiteSpace(value.Error))
            .OrderBy(value => value.UpdatedUtc).LastOrDefault();
        var noted = rows.Where(value => value.Note is not null).OrderBy(value => value.UpdatedUtc).LastOrDefault();
        var latest = rows.Select(value => value.ReceiptPath).LastOrDefault(value => !string.IsNullOrWhiteSpace(value));
        _receipt.Text = _settingError
            ?? (failed is not null ? $"Error: {Path.GetFileName(failed.Path)}: {failed.Error}"
            : noted is not null ? $"{Path.GetFileName(noted.Path)}: {noted.Note}"
            : !setting.Enabled ? "Export on save is off: saves only mark documents stale."
            : ExportOnSaveCore.IsFallback(setting.Source) ? $"server.json exportOnSave unusable ({setting.Source}); using the default (on)."
            : latest is null ? "Last receipt: (none)" : "Last receipt: " + latest);
    }
}
