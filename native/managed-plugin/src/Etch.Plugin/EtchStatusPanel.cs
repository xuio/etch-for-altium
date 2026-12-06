using System.Drawing;
using Etch.ProviderData;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Etch.Plugin;

/// <summary>The fallback floating etch window: hosts the same <see cref="EtchPanelContent"/> as the docked Altium panel
/// (<see cref="EtchPanel"/>). Used only when the docked panel could not be registered on this Altium.</summary>
internal sealed class EtchStatusPanel : Form
{
    private readonly EtchPanelContent _content = new() { Dock = DockStyle.Fill };

    internal EtchStatusPanel()
    {
        Text = "etch";
        Width = 520;
        Height = 560;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Controls.Add(_content);
    }

    internal void RefreshStatus() => _content.RefreshStatus();
}

/// <summary>
/// Everything the etch panel shows: status header (versions, plugin state, MCP access mode, Altium compatibility and
/// write qualification, the new-version notice, the commands for an unqualified build), the "Pause changes by agents"
/// switch, the documents list (per-document freshness, export-on-save toggle, Sync) and the live access log.
/// Errors show in the panel text, never as a dialog; no exception ever leaves a panel event into Altium; the refresh
/// timer ticks once a second and does nothing while the panel is hidden.
/// </summary>
internal sealed class EtchPanelContent : UserControl
{
    // ---- sections (Altium Properties style: collapsible headers with a caret)
    private readonly EtchSection _statusSection = new("Status", fill: false);
    private readonly EtchSection _clientsSection = new("Connected clients", fill: false);
    private readonly EtchListBox _clients = new() { Dock = DockStyle.Fill };
    private long _shownClientsVersion = -1;
    private readonly EtchSection _accessSection = new("Agent access", fill: false);
    private readonly EtchSection _documentsSection = new("Documents", fill: false);
    private readonly EtchSection _logSection = new("Access log", fill: true);
    // ---- running jobs (EtchPanelProgress.cs): shown only while a job runs or is queued
    private readonly EtchRunningSection _running = new();
    // ---- status
    private readonly EtchStatusLine _version = new();
    private readonly EtchStatusLine _plugin = new();
    private readonly EtchStatusLine _mcp = new();
    private readonly EtchStatusLine _compat = new() { Link = true };
    private readonly EtchStatusLine _qualification = new() { Faded = true };
    private readonly EtchField _hidden = new(search: false, multiline: true) { Dock = DockStyle.Top, Height = 64, Visible = false };
    // The one-time new-Altium-version notice of this session (same line as in the Messages panel); hidden when none.
    private readonly EtchStatusLine _altium = new() { Visible = false, Tone = EtchTone.Warning };
    private readonly TableLayoutPanel _commands = new() { Dock = DockStyle.Top, Height = 84, ColumnCount = 2, Visible = false };
    // ---- agent access
    private readonly EtchCheckBox _pause = new() { Dock = DockStyle.Top, Text = "Pause changes by agents", Strong = true };
    private readonly EtchStatusLine _pauseNote = new() { Faded = true };
    // ---- documents
    private readonly EtchCheckBox _exportOnSave = new() { Dock = DockStyle.Top, Text = "Export on save" };
    private readonly EtchListBox _list = new() { Dock = DockStyle.Fill };
    private readonly EtchStatusLine _receipt = new() { Dock = DockStyle.Bottom, Faded = true };
    private readonly EtchFlatButton _sync = new("Sync to etch", EtchGlyphs.Sync) { Dock = DockStyle.Right };
    // ---- access log
    private readonly EtchField _search = new(search: true, multiline: false, placeholder: "Search") { Dock = DockStyle.Fill };
    private readonly EtchFlatButton[] _filters =
    [
        new("All") { Toggle = true, Selected = true, Dock = DockStyle.Right },
        new("Changes") { Toggle = true, Dock = DockStyle.Right },
        new("Errors") { Toggle = true, Dock = DockStyle.Right },
    ];
    private readonly EtchFlatButton _openFolder = new("", EtchGlyphs.Folder) { Dock = DockStyle.Right };
    private readonly EtchFlatButton _copyRow = new("", EtchGlyphs.Copy) { Dock = DockStyle.Right, Visible = false };
    private readonly EtchLogView _log = new() { Dock = DockStyle.Fill, ShowItemToolTips = true };
    private readonly EtchStatusLine _logNote = new() { Dock = DockStyle.Bottom, Faded = true };
    // Shown (with the Copy button) only while a log row is selected; otherwise the log takes the space.
    private readonly EtchField _rowDetails = new(search: false, multiline: true) { Dock = DockStyle.Bottom, Height = 72, Visible = false };
    private readonly Panel _detailGap = new() { Dock = DockStyle.Bottom, Height = 6, Visible = false };
    private readonly ToolTip _tips = new();

    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };
    private readonly List<string?> _rowPaths = [];
    private readonly List<AccessEntry> _logRows = [];
    private long _shownLogVersion = -1;
    private string _shownFilter = "";
    private string _shownSearch = "";
    private int _filterIndex;
    private string _themeId = "\0";
    private int _ticks;
    private bool _showingSetting;
    private bool _writingSetting;
    private bool _showingPause;
    private string? _settingError;
    private DateTimeOffset _settingErrorUtc;
    private string? _pauseError;

    internal static readonly string[] UnqualifiedCommands =
    [
        "etch upgrade check",
        "etch upgrade qualify --manual --all --reason \"...\"",
        "etch update check"
    ];

    internal EtchPanelContent()
    {
        Font = EtchPanelTheme.Font;
        DoubleBuffered = true;
        // ---- Status section: dotted lines, the hidden-actions list, the commands for an unqualified build.
        _commands.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _commands.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
        foreach (var command in UnqualifiedCommands)
        {
            // A read-only field: the Copy button copies its text like Ctrl+C would (a user click, never automation).
            var text = new EtchField(search: false, multiline: false) { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 4, 2) };
            text.Box.Text = command;
            var copy = new EtchFlatButton("Copy") { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2) };
            copy.Click += (_, _) => Guarded("panel-copy-failed", () => { text.Box.SelectAll(); text.Box.Copy(); });
            _commands.Controls.Add(text);
            _commands.Controls.Add(copy);
        }
        // Dock order: the last added Top control sits highest.
        foreach (var control in new Control[] { _commands, _altium, _hidden, _qualification, _compat, _mcp, _plugin, _version })
            _statusSection.Body.Controls.Add(control);
        // ---- Connected clients: recent requests by address and client; remote first and highlighted.
        _clientsSection.Body.Controls.Add(_clients);
        _clientsSection.BodyHeight = EtchPanelLookCore.RowHeight + 10;
        // ---- Agent access section.
        _accessSection.Body.Controls.Add(_pauseNote);
        _accessSection.Body.Controls.Add(_pause);
        _accessSection.BodyHeight = 4 + _pause.Height + _pauseNote.Height + 8;
        // ---- Documents section: export-on-save, the list, the receipt line, a flat Sync button.
        var docBar = new Panel { Dock = DockStyle.Top, Height = 26 };
        docBar.Controls.Add(_exportOnSave);
        _exportOnSave.Dock = DockStyle.Fill;
        docBar.Controls.Add(_sync);
        var docList = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1) };
        docList.Controls.Add(_list);
        docList.Paint += (_, e) => BorderPaint(e.Graphics, docList);
        _documentsSection.Body.Controls.Add(docList);
        _documentsSection.Body.Controls.Add(docBar);
        _documentsSection.Body.Controls.Add(_receipt);
        _documentsSection.BodyHeight = 26 + 4 * EtchPanelLookCore.RowHeight + 2 + _receipt.Height + 12;
        // ---- Access log section: search + filter + tools, the grid, row details, the folder line.
        var logBar = new Panel { Dock = DockStyle.Top, Height = 24 };
        var gap = new Panel { Dock = DockStyle.Right, Width = 6 };
        logBar.Controls.Add(_search);
        logBar.Controls.Add(gap);
        // Right-docked controls: the last added sits rightmost. Left to right: search, All/Changes/Errors, folder, copy.
        foreach (var filter in _filters)
            logBar.Controls.Add(filter);
        logBar.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 4 });
        logBar.Controls.Add(_openFolder);
        logBar.Controls.Add(_copyRow);
        logBar.Controls.SetChildIndex(_search, 0);   // the Fill control docks last and takes the remaining width
        var logSpacer = new Panel { Dock = DockStyle.Top, Height = 6 };
        var logGrid = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1) };
        logGrid.Controls.Add(_log);
        logGrid.Paint += (_, e) => BorderPaint(e.Graphics, logGrid);
        var detailGap = _detailGap;
        _logSection.Body.Controls.Add(logGrid);
        _logSection.Body.Controls.Add(logSpacer);
        _logSection.Body.Controls.Add(logBar);
        _logSection.Body.Controls.Add(detailGap);
        _logSection.Body.Controls.Add(_rowDetails);
        _logSection.Body.Controls.Add(_logNote);
        foreach (var (name, width) in new[] { ("Time", 62), ("Client", 64), ("Action", 160), ("Kind", 56), ("Targets", 120), ("Result", 110), ("ms", 44) })
            _log.Columns.Add(name, width);
        _log.StretchColumn = 4;
        _log.ResultColumn = 5;
        _log.HideOrder = [3, 6, 4, 1];   // Kind, ms, Targets, Client
        _log.MinReadable = [56, 56, 90, 52, 90, 70, 40];   // narrower than this: dropped (tooltip and details keep it)
        _log.FallbackStretch = 2;                           // Targets hidden: Action takes the spare width
        _tips.SetToolTip(_openFolder, "Open log folder");
        _tips.SetToolTip(_copyRow, "Copy row details");
        _tips.SetToolTip(_sync, "Sync the selected (or focused) library to etch");
        _tips.SetToolTip(_compat, "Show or hide the hidden actions");
        // Dock order of the sections: the last added Top section sits highest; the log fills the rest.
        Controls.Add(_logSection);
        Controls.Add(_documentsSection);
        Controls.Add(_accessSection);
        Controls.Add(_clientsSection);
        Controls.Add(_running.Section);   // right under Status, above Connected clients (EtchPanelProgress.cs)
        Controls.Add(_statusSection);
        ApplyAltiumColours();
        LayoutStatus();

        _compat.Click += (_, _) => Guarded("panel-refresh-failed", () => SetShown(_hidden, !_shown.Contains(_hidden) && _hidden.Box.TextLength > 0));
        // The pause switch: the ONLY place that changes it (EtchPause.SetFromPanel runs on this UI thread). The source
        // (mouse, keyboard, or code when neither) goes into etch-pause.json and the access log.
        _pause.CheckedChanged += (_, _) =>
        {
            if (_showingPause)
                return;
            try
            {
                EtchPause.SetFromPanel(_pause.Checked, _pause.PendingInput ?? "code");
                _pauseError = null;
            }
            catch (Exception exception)
            {
                _pauseError = "Pause not changed: " + exception.Message;
                try { EtchLibrarySync.WriteReceipt(null, "pause-set-failed", exception.Message, null); }
                catch (Exception) { }
            }
            Guarded("panel-refresh-failed", RefreshPause);
        };
        _sync.Click += (_, _) => Guarded("panel-sync-failed", () =>
        {
            var index = _list.SelectedIndex;
            EtchLibrarySync.SyncFromUi(index >= 0 && index < _rowPaths.Count ? _rowPaths[index] : null);
            RefreshDocuments();
        });
        _list.DoubleClick += (_, _) => Guarded("panel-sync-failed", () =>
        {
            var index = _list.SelectedIndex;
            if (index >= 0 && index < _rowPaths.Count && _rowPaths[index] is { } path)
                EtchLibrarySync.SyncFromUi(path);
            RefreshDocuments();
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
            Guarded("panel-refresh-failed", RefreshDocuments);
        };
        for (var i = 0; i < _filters.Length; i++)
        {
            var index = i;
            _filters[i].Click += (_, _) => Guarded("panel-refresh-failed", () =>
            {
                _filterIndex = index;
                for (var j = 0; j < _filters.Length; j++) _filters[j].Selected = j == index;
                RefreshLog();
            });
        }
        _search.Box.TextChanged += (_, _) => Guarded("panel-refresh-failed", RefreshLog);
        // The selected row as JSON in a read-only box; Copy row details copies it like Ctrl+C (user click only).
        _log.SelectedIndexChanged += (_, _) => Guarded("panel-refresh-failed", ShowRowDetails);
        _log.KeyDown += (_, e) => Guarded("panel-refresh-failed", () =>
        {
            if (e.KeyCode != Keys.Escape) return;
            _log.SelectedItems.Clear();   // Esc: deselect, the details box hides
            e.Handled = true;
        });
        _copyRow.Click += (_, _) => Guarded("panel-copy-failed", () =>
        {
            if (_rowDetails.Box.TextLength == 0) return;
            _rowDetails.Box.SelectAll();
            _rowDetails.Box.Copy();
        });
        _openFolder.Click += (_, _) => Guarded("panel-open-folder-failed", () => OpenFolder(AccessLog.Folder));
        _refresh.Tick += (_, _) => Guarded("panel-refresh-failed", () => { if (Visible && IsHandleCreated) RefreshStatus(); });
        HandleCreated += (_, _) => { Guarded("panel-refresh-failed", RefreshStatus); _refresh.Start(); };
        HandleDestroyed += (_, _) => _refresh.Stop();
    }

    /// <summary>Altium's theme colours on every control; re-run when the theme id changes (light ↔ dark), checked on
    /// each refresh tick while the panel is visible.</summary>
    private void ApplyAltiumColours()
    {
        try
        {
            var id = EtchPanelTheme.ThemeId();
            if (id == _themeId) return;
            _themeId = id;
            var palette = EtchPanelTheme.Current;
            BackColor = palette.Body;
            ForeColor = palette.Text;
            ApplyTree(this, palette);
            _tips.BackColor = palette.Field;
            _tips.ForeColor = palette.Text;
            Invalidate(true);
        }
        catch (Exception) { }   // never let a theme read break the panel: the controls keep their last colours
    }

    private static void ApplyTree(Control parent, EtchPalette palette)
    {
        foreach (Control control in parent.Controls)
        {
            if (control is IEtchThemed themed)
                themed.Apply(palette);
            else if (control is Panel or TableLayoutPanel)
            {
                control.BackColor = palette.Body;
                control.ForeColor = palette.Text;
            }
            if (control is not TextBox)
                ApplyTree(control, palette);
        }
    }

    private static void BorderPaint(Graphics g, Control control)
    {
        using var pen = new Pen(EtchPanelTheme.Current.Border);
        g.DrawRectangle(pen, 0, 0, control.Width - 1, control.Height - 1);
    }

    // Optional status rows: shown/hidden here, so the section height follows (Control.Visible also reads false while
    // the whole panel is hidden, so it cannot be the source).
    private readonly HashSet<Control> _shown = [];

    private void SetShown(Control control, bool shown)
    {
        if (shown ? !_shown.Add(control) : !_shown.Remove(control))
            return;
        control.Visible = shown;
        LayoutStatus();
    }

    /// <summary>Status section height = its lines (the section is docked Top with a fixed body).</summary>
    private void LayoutStatus()
    {
        var height = _statusSection.Body.Padding.Vertical;
        foreach (Control control in _statusSection.Body.Controls)
            if ((control != _hidden && control != _altium && control != _commands) || _shown.Contains(control)) height += control.Height;
        if (_statusSection.BodyHeight != height) _statusSection.BodyHeight = height;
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
        ApplyAltiumColours();
        _running.RefreshRows();
        if (_ticks++ % 5 == 0)
            RefreshHeader();
        RefreshClients();
        RefreshPause();
        RefreshDocuments();
        RefreshLog();
    }

    private void RefreshHeader()
    {
        var snapshot = AltiumCompat.Current();
        var worker = ReloadableWorkerHost.BriefStatus();
        var mcp = AccessLog.Recent().FirstOrDefault(row => row.Client == "mcp" && row.McpAccess is not null);
        _version.Text = $"etch {AltiumCompat.EtchVersion} · Altium {snapshot.AltiumVersion}";
        _version.Tone = null;
        _plugin.Text = $"Plugin {AutomationModule.HttpState} · worker {(worker.ready ? "ready" : "not ready")} · {EngineWarmUp.PanelLine()}" + Profiler.PanelNote();
        _plugin.Tone = EtchPanelLookCore.PluginTone(AutomationModule.HttpState, worker.ready);
        _mcp.Text = mcp is null ? "MCP access: no MCP request seen yet" : $"MCP access: {mcp.McpAccess} (MCP request at {mcp.Utc.ToLocalTime():HH:mm})";
        _mcp.Tone = mcp is null ? EtchTone.Idle : mcp.McpAccess == "full" ? EtchTone.Warning : EtchTone.Ok;
        var catalogue = ReloadableWorkerHost.Capabilities();
        var hidden = catalogue.Where(c => snapshot.Actions.GetValueOrDefault(c.Action)?.State == "incompatible").Select(c => c.Action).Order(StringComparer.Ordinal).ToArray();
        var families = catalogue.Select(c => c.Family).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var qualified = AltiumCompat.Qualification(snapshot, families);
        var kinds = families.Select(f => qualified.TryGetValue(f, out var q) ? q.Kind : "unqualified").ToArray();
        var byKind = kinds.GroupBy(k => k).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}");
        var unqualified = kinds.Any(k => k == "unqualified");
        var hostIncompatible = snapshot.Host.State == "incompatible";
        _compat.Text = (hostIncompatible ? "This Altium is not compatible with etch: every action is refused. " : "")
            + $"API surface compatible for {catalogue.Length - hidden.Length}/{catalogue.Length} actions, {hidden.Length} hidden";
        _compat.Link = hidden.Length > 0;
        _compat.Tone = EtchPanelLookCore.CompatTone(hostIncompatible, hidden.Length, unqualified);
        _qualification.Text = "Write qualification: " + string.Join(", ", byKind);
        _hidden.Box.Text = string.Join(Environment.NewLine, hidden);
        if (hidden.Length == 0) SetShown(_hidden, false);
        SetShown(_commands, unqualified);
        var altium = AltiumCompatNotifier.PanelLine();
        _altium.Text = altium ?? "";
        SetShown(_altium, altium is not null);
        _statusSection.Note = hostIncompatible ? "not compatible" : _statusRemote ?? AutomationModule.HttpState;
        _statusSection.NoteTone = hostIncompatible ? EtchTone.Error : _statusRemote is not null ? EtchTone.Remote : _plugin.Tone;
    }

    private void ShowRowDetails()
    {
        var index = _log.SelectedIndices.Count > 0 ? _log.SelectedIndices[0] : -1;
        var visible = EtchPanelLookCore.RowDetailsVisible(index, _logRows.Count);
        _rowDetails.Box.Text = visible
            ? AccessLogCore.ToJson(_logRows[index]).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })
            : "";
        if (_rowDetails.Visible == visible) return;
        _logSection.Body.SuspendLayout();
        _rowDetails.Visible = visible;
        _detailGap.Visible = visible;
        _copyRow.Visible = visible;
        _logSection.Body.ResumeLayout(true);
    }

    // Connected clients: redrawn when the table changed, and every 5 s so active turns idle on time.
    private void RefreshClients()
    {
        var version = EtchClients.Table.Version;
        if (version == _shownClientsVersion && _ticks % 5 != 1)
            return;
        _shownClientsVersion = version;
        var now = DateTimeOffset.UtcNow;
        var offset = TimeZoneInfo.Local.GetUtcOffset(now);
        var clients = EtchClients.Table.Snapshot(now);
        var next = clients.Select(client => (EtchClientsCore.Row(client, now, offset), (EtchTone?)EtchPanelLookCore.ClientTone(client.Refused, client.IsRemote, client.IsActive(now)))).ToList();
        if (clients.Length == 0)
            next.Add(("No client requests in the last 35 minutes.", null));
        // In place, and only when a row changed: no clear/re-add, so an unchanged refresh repaints nothing.
        if (!EtchListSync.Same(_clients.Items, _clients.Tones, next))
        {
            _clients.BeginUpdate();
            EtchListSync.Apply(_clients.Items, _clients.Tones, next);
            _clients.EndUpdate();
        }
        _clientsSection.BodyHeight = Math.Min(5, Math.Max(1, _clients.Items.Count)) * EtchPanelLookCore.RowHeight + 10;
        var summary = EtchClientsCore.Summary(clients, now);
        var remoteActive = clients.Any(client => client.IsRemote && !client.Refused && client.IsActive(now));
        var knocking = clients.Any(client => client.Refused && client.IsRemote && client.IsActive(now));
        _clientsSection.Note = summary;
        _clientsSection.NoteTone = knocking ? EtchTone.Error : remoteActive ? EtchTone.Remote : clients.Length > 0 ? EtchTone.Ok : null;
        // Visible at a glance even with the sections collapsed: the Status header names remote access too.
        _statusRemote = remoteActive ? summary : knocking ? "refused remote requests" : null;
    }

    private string? _statusRemote;

    private void RefreshPause()
    {
        var paused = EtchPause.IsPaused;
        _showingPause = true;
        try { _pause.Checked = paused; }
        finally { _showingPause = false; }
        _pauseNote.Text = _pauseError ?? (paused ? "Paused: agents can read; every change is refused (ETCH_PAUSED)." : "Agents may read and change (within the MCP access mode).");
        _pauseNote.Tone = _pauseError is not null ? EtchTone.Error : paused ? EtchTone.Warning : null;
        var faded = !paused && _pauseError is null;
        if (_pauseNote.Faded != faded) { _pauseNote.Faded = faded; _pauseNote.Invalidate(); }
        _accessSection.Note = paused ? "paused" : "";
        _accessSection.NoteTone = paused ? EtchTone.Warning : null;
    }

    private void RefreshLog()
    {
        var filter = _filterIndex switch { 1 => "changes", 2 => "errors", _ => "all" };
        var search = _search.Box.Text.Trim();
        var version = AccessLog.Version;
        if (version == _shownLogVersion && filter == _shownFilter && search == _shownSearch && _shownLogVersion >= 0)
            return;
        var rows = AccessLog.Recent();
        _shownLogVersion = AccessLog.Version;
        _shownFilter = filter;
        _shownSearch = search;
        var selected = _log.SelectedIndices.Count > 0 && _log.SelectedIndices[0] < _logRows.Count ? _logRows[_log.SelectedIndices[0]] : null;
        _logRows.Clear();
        _logRows.AddRange(rows.Where(row => AccessLogCore.Matches(filter, row)
            && EtchPanelLookCore.MatchesSearch(search, row.Client, row.ClientLabel, row.Action, row.Kind, row.Result, row.Remote, string.Join(" ", row.Targets))));
        _log.BeginUpdate();
        try
        {
            _log.Items.Clear();
            _log.Tones.Clear();
            foreach (var row in _logRows)
            {
                var client = row.ClientLabel is null ? row.Client : $"{row.Client} ({row.ClientLabel})";
                if (row.Remote is not null && EtchClients.Table.IsRemoteHere(row.Remote)) client += " @" + row.Remote;
                var item = new ListViewItem(new[]
                {
                    row.Utc.ToLocalTime().ToString("HH:mm:ss"), client, row.Action, row.Kind,
                    string.Join(", ", row.Targets.Select(Path.GetFileName)), row.Result, row.DurationMs.ToString("0")
                })
                { ToolTipText = row.Targets.Length == 0 ? row.Action : string.Join(Environment.NewLine, row.Targets) };
                _log.Tones.Add(EtchPanelLookCore.ResultTone(row.Result, row.IsError));
                _log.Items.Add(item);
                if (ReferenceEquals(row, selected)) item.Selected = true;
            }
        }
        finally { _log.EndUpdate(); }
        _logNote.Text = $"{_logRows.Count} of the newest {rows.Length} rows · {AccessLog.Folder}";
        _logSection.Note = _logRows.Count == rows.Length ? $"{rows.Length} rows" : $"{_logRows.Count} of {rows.Length}";
        _log.Stretch();
    }

    private void RefreshDocuments()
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
        var next = new List<(string Text, EtchTone? Tone)>();
        _rowPaths.Clear();
        foreach (var row in rows)
        {
            next.Add(($"{Path.GetFileName(row.Path)}  ·  {row.State}  ·  {row.Source}", EtchPanelLookCore.DocumentTone(row.State)));
            _rowPaths.Add(row.Path);
        }
        if (next.Count == 0)
        {
            var focused = EtchLibrarySync.FocusedLibraryPath();
            next.Add((focused is not null ? $"{Path.GetFileName(focused)}  ·  idle" : "No managed library focused.", focused is not null ? EtchTone.Idle : null));
            _rowPaths.Add(null);
        }
        // In place, and only when a row changed (this runs every second).
        if (!EtchListSync.Same(_list.Items, _list.Tones, next))
        {
            _list.BeginUpdate();
            EtchListSync.Apply(_list.Items, _list.Tones, next);
            _list.EndUpdate();
        }
        var failed = rows.Where(value => value.State == "failed" && !string.IsNullOrWhiteSpace(value.Error))
            .OrderBy(value => value.UpdatedUtc).LastOrDefault();
        var noted = rows.Where(value => value.Note is not null).OrderBy(value => value.UpdatedUtc).LastOrDefault();
        var latest = rows.Select(value => value.ReceiptPath).LastOrDefault(value => !string.IsNullOrWhiteSpace(value));
        _receipt.Tone = _settingError is not null || failed is not null ? EtchTone.Error : null;
        if (_receipt.Faded != (_receipt.Tone is null)) { _receipt.Faded = _receipt.Tone is null; _receipt.Invalidate(); }
        _documentsSection.Note = rows.Count == 0 ? "" : $"{rows.Count(value => value.State == "fresh")}/{rows.Count} fresh";
        _documentsSection.NoteTone = rows.Count == 0 ? null : rows.Any(value => value.State == "failed") ? EtchTone.Error : rows.All(value => value.State == "fresh") ? EtchTone.Ok : EtchTone.Warning;
        _receipt.Text = _settingError
            ?? (failed is not null ? $"Error: {Path.GetFileName(failed.Path)}: {failed.Error}"
            : noted is not null ? $"{Path.GetFileName(noted.Path)}: {noted.Note}"
            : !setting.Enabled ? "Export on save is off: saves only mark documents stale."
            : ExportOnSaveCore.IsFallback(setting.Source) ? $"server.json exportOnSave unusable ({setting.Source}); using the default (on)."
            : latest is null ? "Last receipt: (none)" : "Last receipt: " + latest);
    }

    // "Open log folder": asks the Windows shell to show the folder (user click only; the plugin starts no process).
    private static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        var item = ILCreateFromPathW(folder);
        if (item == IntPtr.Zero)
            throw new IOException("The log folder cannot be shown: " + folder);
        try
        {
            var result = SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0);
            if (result != 0)
                throw new IOException($"The shell could not open the log folder (0x{result:X8}): {folder}");
        }
        finally { ILFree(item); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr ILCreateFromPathW(string path);
    [DllImport("shell32.dll")] private static extern void ILFree(IntPtr item);
    [DllImport("shell32.dll")] private static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr items, uint flags);
}
