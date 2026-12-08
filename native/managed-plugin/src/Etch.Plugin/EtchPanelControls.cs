using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Etch.Plugin;

/// <summary>Controls that follow the panel palette; <see cref="EtchPanelContent"/> calls Apply on a theme change.</summary>
internal interface IEtchThemed
{
    void Apply(EtchPalette palette);
}

/// <summary>Small vector glyphs drawn in the text colour (no image files, crisp at any DPI).</summary>
internal static class EtchGlyphs
{
    internal static void Caret(Graphics g, Rectangle box, bool expanded, Color color)
    {
        var cx = box.X + box.Width / 2f;
        var cy = box.Y + box.Height / 2f;
        PointF[] points = expanded
            ? [new(cx - 4, cy - 2), new(cx + 4, cy - 2), new(cx, cy + 2.5f)]
            : [new(cx - 2, cy - 4), new(cx - 2, cy + 4), new(cx + 2.5f, cy)];
        using var brush = new SolidBrush(color);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillPolygon(brush, points);
    }

    internal static void Dot(Graphics g, Rectangle box, Color color)
    {
        var size = 8;
        var rect = new Rectangle(box.X + (box.Width - size) / 2, box.Y + (box.Height - size) / 2, size, size);
        using var brush = new SolidBrush(color);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillEllipse(brush, rect);
    }

    internal static void Magnifier(Graphics g, Rectangle box, Color color)
    {
        using var pen = new Pen(color, 1.4f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var x = box.X + box.Width / 2 - 5;
        var y = box.Y + box.Height / 2 - 5;
        g.DrawEllipse(pen, x, y, 7, 7);
        g.DrawLine(pen, x + 6, y + 6, x + 10, y + 10);
    }

    internal static void Folder(Graphics g, Rectangle box, Color color)
    {
        using var pen = new Pen(color, 1.2f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var x = box.X + box.Width / 2 - 7;
        var y = box.Y + box.Height / 2 - 5;
        g.DrawLines(pen, new PointF[] { new(x, y + 10), new(x, y), new(x + 5, y), new(x + 6.5f, y + 2), new(x + 14, y + 2), new(x + 14, y + 10), new(x, y + 10) });
    }

    internal static void Copy(Graphics g, Rectangle box, Color color)
    {
        using var pen = new Pen(color, 1.2f);
        var x = box.X + box.Width / 2 - 6;
        var y = box.Y + box.Height / 2 - 6;
        g.DrawRectangle(pen, x + 3, y + 3, 9, 9);
        g.DrawLines(pen, new PointF[] { new(x + 1, y + 9), new(x, y + 9), new(x, y), new(x + 9, y), new(x + 9, y + 1) });
    }

    internal static void Sync(Graphics g, Rectangle box, Color color)
    {
        using var pen = new Pen(color, 1.3f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(box.X + box.Width / 2 - 6, box.Y + box.Height / 2 - 6, 12, 12);
        g.DrawArc(pen, rect, 200, 250);
        var tip = new PointF(rect.Right - 1, rect.Y + 3);
        g.DrawLines(pen, new PointF[] { new(tip.X - 4, tip.Y), tip, new(tip.X, tip.Y - 4) });
    }
}

/// <summary>A section like those in Altium's Properties panel: a flat header row with a small caret and a bold title
/// that collapses and expands the body. Docked Top (fixed body height) or Fill (takes the remaining height).</summary>
internal sealed class EtchSection : Panel, IEtchThemed
{
    private readonly BufferedPanel _header = new() { Dock = DockStyle.Top, Height = EtchPanelLookCore.SectionHeaderHeight, Cursor = Cursors.Hand };
    private readonly bool _fill;
    private EtchPalette _palette = EtchPanelLookCore.Light;
    private bool _expanded = true;
    private bool _hover;

    internal EtchSection(string title, bool fill)
    {
        Title = title;
        _fill = fill;
        Dock = fill ? DockStyle.Fill : DockStyle.Top;
        Body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 4, 8, 6) };
        Controls.Add(Body);
        Controls.Add(_header);
        _header.Paint += (_, e) => PaintHeader(e.Graphics);
        _header.Click += (_, _) => Expanded = !Expanded;
        _header.MouseEnter += (_, _) => { _hover = true; _header.Invalidate(); };
        _header.MouseLeave += (_, _) => { _hover = false; _header.Invalidate(); };
        Relayout();
    }

    internal string Title { get; }
    internal Panel Body { get; }
    /// <summary>Right-aligned header note (e.g. "paused", "12 rows").</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string Note { get => _note; set { if (_note != value) { _note = value; _header.Invalidate(); } } }
    private string _note = "";
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal EtchTone? NoteTone { get => _noteTone; set { if (_noteTone != value) { _noteTone = value; _header.Invalidate(); } } }
    private EtchTone? _noteTone;
    /// <summary>Body height when docked Top and expanded.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int BodyHeight { get => _bodyHeight; set { if (_bodyHeight == value) return; _bodyHeight = value; Relayout(); } }
    private int _bodyHeight = 60;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            Body.Visible = value;
            Relayout();
            _header.Invalidate();
        }
    }

    private void Relayout()
    {
        if (_fill)
        {
            // Collapsed, the fill section is just its header at the top of the remaining space.
            Dock = _expanded ? DockStyle.Fill : DockStyle.Top;
            if (!_expanded) Height = _header.Height;
        }
        else
            Height = _header.Height + (_expanded ? _bodyHeight : 0);
    }

    public void Apply(EtchPalette palette)
    {
        _palette = palette;
        BackColor = palette.Body;
        Body.BackColor = palette.Body;
        Body.ForeColor = palette.Text;
        _header.BackColor = palette.Header;
        _header.Invalidate();
    }

    private void PaintHeader(Graphics g)
    {
        var rect = _header.ClientRectangle;
        using (var back = new SolidBrush(_hover ? EtchPanelLookCore.Blend(_palette.Header, _palette.Text, 0.05) : _palette.Header))
            g.FillRectangle(back, rect);
        using (var line = new Pen(_palette.Border))
        {
            g.DrawLine(line, 0, 0, rect.Width, 0);
            g.DrawLine(line, 0, rect.Height - 1, rect.Width, rect.Height - 1);
        }
        EtchGlyphs.Caret(g, new Rectangle(4, 0, 14, rect.Height), _expanded, _palette.Subtle);
        var noteWidth = 0;
        if (_note.Length > 0)
        {
            var size = TextRenderer.MeasureText(g, _note, EtchPanelTheme.Small);
            noteWidth = size.Width + (_noteTone is null ? 8 : 22);
            var noteRect = new Rectangle(rect.Width - noteWidth, 0, noteWidth - 8, rect.Height);
            if (_noteTone is { } tone)
                EtchGlyphs.Dot(g, new Rectangle(noteRect.X, 0, 12, rect.Height), EtchPanelLookCore.ToneColor(_palette, tone));
            // Remote access: the note (e.g. "2 clients (1 remote)") in the same amber as its dot.
            TextRenderer.DrawText(g, _note, EtchPanelTheme.Small, noteRect,
                _noteTone == EtchTone.Remote ? EtchPanelLookCore.ToneColor(_palette, EtchTone.Remote) : _palette.Subtle,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        TextRenderer.DrawText(g, Title, EtchPanelTheme.Bold, new Rectangle(20, 0, Math.Max(0, rect.Width - 24 - noteWidth), rect.Height), _palette.HeaderText,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

/// <summary>A panel painted without flicker (section headers).</summary>
internal sealed class BufferedPanel : Panel
{
    internal BufferedPanel() { DoubleBuffered = true; ResizeRedraw = true; }
}

/// <summary>One status line with a coloured dot in front, like Altium's status indicators.</summary>
internal sealed class EtchStatusLine : Control, IEtchThemed
{
    private EtchPalette _palette = EtchPanelLookCore.Light;
    private EtchTone? _tone;

    internal EtchStatusLine()
    {
        Dock = DockStyle.Top;
        Height = EtchPanelLookCore.LineHeight;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    /// <summary>Null: no dot, the text is indented like the dotted lines.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal EtchTone? Tone { get => _tone; set { if (_tone != value) { _tone = value; Invalidate(); } } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Faded { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Link { get; set; }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

    public void Apply(EtchPalette palette) { _palette = palette; BackColor = palette.Body; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(_palette.Body);
        if (_tone is { } tone)
            EtchGlyphs.Dot(e.Graphics, new Rectangle(0, 0, 12, Height), EtchPanelLookCore.ToneColor(_palette, tone));
        var color = Link ? _palette.Accent : Faded ? _palette.Subtle : _palette.Text;
        TextRenderer.DrawText(e.Graphics, Text, EtchPanelTheme.Font, new Rectangle(18, 0, Math.Max(0, Width - 18), Height), color,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); if (Link) Cursor = Cursors.Hand; }
}

/// <summary>A flat toolbar button in Altium's style: no border at rest, a soft fill on hover and press, an optional
/// glyph. With <see cref="Toggle"/> it shows a selected state (segmented filter).</summary>
internal sealed class EtchFlatButton : Control, IEtchThemed
{
    private EtchPalette _palette = EtchPanelLookCore.Light;
    private bool _hover;
    private bool _pressed;
    private bool _selected;
    private readonly Action<Graphics, Rectangle, Color>? _glyph;

    internal EtchFlatButton(string text, Action<Graphics, Rectangle, Color>? glyph = null)
    {
        Text = text;
        _glyph = glyph;
        Height = 24;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Width = PreferredWidth();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Toggle { get; init; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Selected { get => _selected; set { if (_selected != value) { _selected = value; Invalidate(); } } }

    internal int PreferredWidth()
    {
        var text = Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, EtchPanelTheme.Font).Width;
        return (_glyph is null ? 0 : 20) + text + (Text.Length == 0 ? 6 : 12);
    }

    public void Apply(EtchPalette palette) { _palette = palette; BackColor = palette.Body; Invalidate(); }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(_palette.Body);
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        var fill = !Enabled ? (Color?)null : _pressed ? _palette.Pressed : _selected ? _palette.Selection : _hover ? _palette.Hover : null;
        if (fill is { } color)
        {
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, rect);
        }
        if (Toggle || _hover)
        {
            using var pen = new Pen(_selected ? _palette.Accent : _palette.Border);
            g.DrawRectangle(pen, rect);
        }
        var text = !Enabled ? _palette.Disabled : _selected ? _palette.SelectionText : _palette.Text;
        var x = 6;
        if (_glyph is not null)
        {
            _glyph(g, new Rectangle(x - 2, 0, 18, Height), text);
            x += 18;
        }
        if (Text.Length > 0)
            TextRenderer.DrawText(g, Text, EtchPanelTheme.Font, new Rectangle(x, 0, Math.Max(0, Width - x - 4), Height), text,
                (_glyph is null ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left) | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

/// <summary>A flat check box: a square box in the field colour with the theme border, the tick in the accent colour.</summary>
internal sealed class EtchCheckBox : CheckBox, IEtchThemed
{
    private EtchPalette _palette = EtchPanelLookCore.Light;
    private bool _hover;

    internal EtchCheckBox()
    {
        Height = EtchPanelLookCore.LineHeight + 2;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Strong { get; init; }

    /// <summary>The input that caused the latest toggle: "mouse" or "keyboard" (set just before Checked changes), or
    /// null after a change from code. Read once by the CheckedChanged handler, which then clears it.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string? PendingInput { get; set; }

    public void Apply(EtchPalette palette) { _palette = palette; BackColor = palette.Body; ForeColor = palette.Text; Invalidate(); }

    protected override void OnMouseEnter(EventArgs eventargs) { base.OnMouseEnter(eventargs); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs eventargs) { base.OnMouseLeave(eventargs); _hover = false; Invalidate(); }

    // A click toggles in OnClick (mouse up or Space key up); remember which input it was so the change can be logged.
    protected override void OnMouseUp(MouseEventArgs mevent) { PendingInput = "mouse"; base.OnMouseUp(mevent); PendingInput = null; }
    protected override void OnKeyUp(KeyEventArgs kevent) { PendingInput = "keyboard"; base.OnKeyUp(kevent); PendingInput = null; }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.Clear(_palette.Body);
        var box = new Rectangle(1, (Height - 13) / 2, 12, 12);
        using (var fill = new SolidBrush(Checked ? _palette.Accent : _palette.Field))
            g.FillRectangle(fill, box);
        using (var border = new Pen(Checked ? _palette.Accent : _hover || Focused ? _palette.Accent : _palette.Border))
            g.DrawRectangle(border, box);
        if (Checked)
        {
            using var tick = new Pen(_palette.IsDark ? _palette.Body : Color.White, 1.8f);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawLines(tick, new PointF[] { new(box.X + 2.5f, box.Y + 6), new(box.X + 5, box.Y + 8.5f), new(box.X + 9.5f, box.Y + 3.5f) });
            g.SmoothingMode = SmoothingMode.Default;
        }
        TextRenderer.DrawText(g, Text, Strong ? EtchPanelTheme.Bold : EtchPanelTheme.Font, new Rectangle(20, 0, Math.Max(0, Width - 20), Height),
            Enabled ? _palette.Text : _palette.Disabled, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

/// <summary>A flat text field: a borderless TextBox in a 1 px theme border (accent while focused). With a placeholder
/// and a magnifier glyph it is the search box in Altium's panel style.</summary>
internal sealed class EtchField : Panel, IEtchThemed
{
    private readonly Label _placeholder = new() { AutoSize = false, Cursor = Cursors.IBeam };
    private readonly bool _search;
    private EtchPalette _palette = EtchPanelLookCore.Light;

    internal EtchField(bool search, bool multiline, string placeholder = "")
    {
        _search = search;
        Box = new TextBox { BorderStyle = BorderStyle.None, Multiline = multiline, ReadOnly = !search, WordWrap = multiline };
        if (multiline) Box.ScrollBars = ScrollBars.Vertical;
        Padding = new Padding(search ? 24 : 6, multiline ? 4 : 4, 4, multiline ? 3 : 2);
        Height = 24;
        Box.Dock = DockStyle.Fill;
        Controls.Add(Box);
        _placeholder.Text = placeholder;
        _placeholder.Visible = placeholder.Length > 0;
        _placeholder.Click += (_, _) => Box.Focus();
        Box.Controls.Add(_placeholder);
        _placeholder.Dock = DockStyle.Fill;
        Box.TextChanged += (_, _) => _placeholder.Visible = placeholder.Length > 0 && Box.TextLength == 0;
        Box.GotFocus += (_, _) => Invalidate();
        Box.LostFocus += (_, _) => Invalidate();
        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    internal TextBox Box { get; }

    public void Apply(EtchPalette palette)
    {
        _palette = palette;
        BackColor = palette.Field;
        Box.BackColor = palette.Field;
        Box.ForeColor = palette.Text;
        Box.Font = EtchPanelTheme.Font;
        _placeholder.BackColor = palette.Field;
        _placeholder.ForeColor = palette.Subtle;
        _placeholder.Font = EtchPanelTheme.Font;
        if (Box.Multiline) EtchPanelTheme.ApplyScrollBars(Box, palette.IsDark);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Box.Focused ? _palette.Accent : _palette.Border);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        if (_search)
            EtchGlyphs.Magnifier(e.Graphics, new Rectangle(4, 0, 18, Height), _palette.Subtle);
    }
}

/// <summary>
/// The access-log grid drawn like Altium's panel lists (Messages, Components): flat header in the header colour,
/// 22 px rows, theme selection and hover colours, a status dot in the result column, no 3D borders. The second-to-last
/// column stretches so the header always spans the full width.
/// </summary>
internal sealed class EtchLogView : ListView, IEtchThemed
{
    private EtchPalette _palette = EtchPanelLookCore.Light;
    private int _hoverIndex = -1;
    private readonly ImageList _rowHeight = new() { ImageSize = new Size(1, EtchPanelLookCore.RowHeight) };

    internal EtchLogView()
    {
        View = View.Details;
        FullRowSelect = true;
        HideSelection = false;
        MultiSelect = false;
        OwnerDraw = true;
        BorderStyle = BorderStyle.None;
        HeaderStyle = ColumnHeaderStyle.Nonclickable;
        SmallImageList = _rowHeight;   // the only way to set a ListView row height
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    /// <summary>Index of the column that shows the result dot (-1: none).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int ResultColumn { get; set; } = -1;
    /// <summary>Index of the column that takes the spare width.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int StretchColumn { get; set; } = -1;
    /// <summary>Columns hidden first (in this order) when the panel is too narrow for all of them.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int[] HideOrder { get; set; } = [];
    /// <summary>Per column: below this width the column is dropped rather than shown truncated (hideable columns only).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int[] MinReadable { get; set; } = [];
    /// <summary>Takes the spare width when <see cref="StretchColumn"/> is hidden.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal int FallbackStretch { get; set; } = -1;
    /// <summary>Per-row dot tones, parallel to Items.</summary>
    internal List<EtchTone> Tones { get; } = [];

    public void Apply(EtchPalette palette)
    {
        _palette = palette;
        BackColor = palette.List;
        ForeColor = palette.Text;
        Font = EtchPanelTheme.Font;
        EtchPanelTheme.ApplyScrollBars(this, palette.IsDark);
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); EtchPanelTheme.ApplyScrollBars(this, _palette.IsDark); Stretch(); }
    protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); Stretch(); }

    /// <summary>Fits the columns to the width, like Altium's panel grids: no horizontal scroll bar. Wide: the stretch
    /// column takes the spare width. Narrow: every column shrinks in proportion to its designed width (Tag).</summary>
    internal void Stretch()
    {
        if (Columns.Count == 0 || ClientSize.Width <= 0) return;
        var designed = new int[Columns.Count];
        for (var i = 0; i < Columns.Count; i++)
        {
            Columns[i].Tag ??= Columns[i].Width;
            designed[i] = (int)Columns[i].Tag!;
        }
        var minimum = MinReadable.Length == designed.Length ? MinReadable : new int[designed.Length];
        var widths = EtchPanelLookCore.FitColumns(designed, minimum, HideOrder, StretchColumn, FallbackStretch, ClientSize.Width - 1);
        var same = true;
        for (var i = 0; i < widths.Length; i++) same &= Columns[i].Width == widths[i];
        if (same) return;
        BeginUpdate();
        try
        {
            for (var i = 0; i < widths.Length; i++)
                if (Columns[i].Width != widths[i]) Columns[i].Width = widths[i];
        }
        finally { EndUpdate(); }
    }

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        var g = e.Graphics;
        using (var back = new SolidBrush(_palette.Header))
            g.FillRectangle(back, e.Bounds);
        using (var line = new Pen(_palette.Border))
        {
            g.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            if (e.ColumnIndex < Columns.Count - 1)
                g.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 5);
        }
        TextRenderer.DrawText(g, e.Header?.Text ?? "", EtchPanelTheme.Font, Rectangle.Inflate(e.Bounds, -6, 0), _palette.Subtle,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void OnDrawItem(DrawListViewItemEventArgs e) { e.DrawDefault = false; }

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        if (e.Item is null || e.SubItem is null) return;
        var g = e.Graphics;
        var selected = e.Item.Selected;
        var back = selected ? _palette.Selection : e.ItemIndex == _hoverIndex ? _palette.Hover : _palette.List;
        using (var brush = new SolidBrush(back))
            g.FillRectangle(brush, e.Bounds);
        var text = selected ? _palette.SelectionText : e.Item.ForeColor == Color.Empty || e.Item.ForeColor == ForeColor ? _palette.Text : e.Item.ForeColor;
        var bounds = Rectangle.Inflate(e.Bounds, -6, 0);
        if (e.ColumnIndex == ResultColumn && e.ItemIndex >= 0 && e.ItemIndex < Tones.Count)
        {
            EtchGlyphs.Dot(g, new Rectangle(bounds.X - 2, bounds.Y, 12, bounds.Height), EtchPanelLookCore.ToneColor(_palette, Tones[e.ItemIndex]));
            bounds = new Rectangle(bounds.X + 14, bounds.Y, Math.Max(0, bounds.Width - 14), bounds.Height);
        }
        TextRenderer.DrawText(g, e.SubItem.Text, EtchPanelTheme.Font, bounds, text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var index = GetItemAt(e.X, e.Y)?.Index ?? -1;
        if (index == _hoverIndex) return;
        InvalidateRow(_hoverIndex);
        _hoverIndex = index;
        InvalidateRow(_hoverIndex);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        InvalidateRow(_hoverIndex);
        _hoverIndex = -1;
    }

    private void InvalidateRow(int index)
    {
        if (index >= 0 && index < Items.Count)
            Invalidate(Items[index].Bounds);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _rowHeight.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>The documents list drawn like the log rows: 22 px rows, a state dot, theme selection and hover.</summary>
internal sealed class EtchListBox : ListBox, IEtchThemed
{
    private EtchPalette _palette = EtchPanelLookCore.Light;
    private int _hoverIndex = -1;

    internal EtchListBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        ItemHeight = EtchPanelLookCore.RowHeight;
        BorderStyle = BorderStyle.None;
        IntegralHeight = false;
    }

    internal List<EtchTone?> Tones { get; } = [];

    public void Apply(EtchPalette palette)
    {
        _palette = palette;
        BackColor = palette.List;
        ForeColor = palette.Text;
        Font = EtchPanelTheme.Font;
        ItemHeight = EtchPanelLookCore.RowHeight;
        EtchPanelTheme.ApplyScrollBars(this, palette.IsDark);
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); EtchPanelTheme.ApplyScrollBars(this, _palette.IsDark); }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        var selected = (e.State & DrawItemState.Selected) != 0;
        var back = selected ? _palette.Selection : e.Index == _hoverIndex ? _palette.Hover : _palette.List;
        using (var brush = new SolidBrush(back))
            e.Graphics.FillRectangle(brush, e.Bounds);
        var x = e.Bounds.X + 6;
        if (e.Index < Tones.Count && Tones[e.Index] is { } tone)
        {
            EtchGlyphs.Dot(e.Graphics, new Rectangle(x - 2, e.Bounds.Y, 12, e.Bounds.Height), EtchPanelLookCore.ToneColor(_palette, tone));
            x += 14;
        }
        TextRenderer.DrawText(e.Graphics, Items[e.Index]?.ToString() ?? "", EtchPanelTheme.Font,
            new Rectangle(x, e.Bounds.Y, Math.Max(0, e.Bounds.Right - x - 4), e.Bounds.Height), selected ? _palette.SelectionText : _palette.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var index = IndexFromPoint(e.Location);
        if (index == _hoverIndex) return;
        Redraw(_hoverIndex);
        _hoverIndex = index;
        Redraw(_hoverIndex);
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Redraw(_hoverIndex); _hoverIndex = -1; }

    private void Redraw(int index)
    {
        if (index >= 0 && index < Items.Count) Invalidate(GetItemRectangle(index));
    }
}
