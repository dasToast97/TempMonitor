using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace TempMonitor;

// ===========================================================================
// Bausteine der Oberfläche: Schalter, Auswahl, Zahlenfeld, Knopf – alle selbst gezeichnet, dunkel und scharf
// ===========================================================================
static class Ui
{
    public static NumericUpDown Number(float value, int min, int max, Point location, float k) => new NumberBox
    {
        Minimum = min,
        Maximum = max,
        Value = (decimal)Math.Clamp(value, min, max),
        Width = (int)(62 * k),
        Location = location,
        BackColor = Theme.CardHero,
        ForeColor = Theme.Text,
        BorderStyle = BorderStyle.FixedSingle,
        TextAlign = HorizontalAlignment.Right,
    };

    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    /// Mausrad an die Seite weitergeben
    public static void ScrollPage(Control c, MouseEventArgs e)
    {
        for (var p = c.Parent; p != null; p = p.Parent)
            if (p is PagePanel) { SendMessage(p.Handle, 0x20A, (IntPtr)(e.Delta << 16), IntPtr.Zero); return; }
    }

    /// Breite eines einzeiligen Textes
    public static int TextWidth(Graphics g, string text, Font f) =>
        TextRenderer.MeasureText(g, text, f, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;

    /// Farbe hinter einem Steuerelement (Kacheln haben außen die Seitenfarbe, innen die Kartenfarbe)
    public static Color BackOf(Control c) => c.Parent is not Control p ? Theme.Background : p is IFillTile or IGridTile ? Theme.Card : p.BackColor;

    /// Ein Hinweis-Fenster für alle (früher hatte jede Karte mehrere eigene – kostet Fenster-Objekte)
    static readonly ToolTip _tip = new() { AutoPopDelay = 20000, InitialDelay = 400 };
    public static void Tip(Control c, string text)
    {
        _tip.SetToolTip(c, text);
        c.Disposed += (_, _) => { try { _tip.SetToolTip(c, null); } catch { } };
    }
}

/// Schalter statt Häkchen
sealed class Toggle : CheckBox
{
    bool _hover;
    public Toggle()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        UseMnemonic = false;
    }

    public static int TextOffset(float k) => (int)(44 * k);

    public override Size GetPreferredSize(Size proposed)
    {
        float k = Dpi.K(this);
        var t = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        return new Size(t.Width + TextOffset(k) + (int)(4 * k), Math.Max(t.Height, (int)(20 * k)) + (int)(2 * k));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = Dpi.K(this);
        g.Clear(Ui.BackOf(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int w = (int)(34 * k), h = (int)(18 * k), y = (Height - h) / 2;
        var track = new Rectangle(1, y, w, h);
        var on = Enabled ? Theme.Accent : Theme.Grid;
        using (var p = Gfx.RoundRect(track, h / 2))
        using (var b = new SolidBrush(Checked ? on : _hover ? Theme.Border : Theme.Grid)) g.FillPath(b, p);
        float d = h - 6 * k, x = Checked ? track.Right - d - 3 * k : track.X + 3 * k;
        using (var b = new SolidBrush(Checked ? (Enabled ? Theme.AccentInk : Theme.Muted) : Enabled ? Theme.Muted : Theme.Border))
            g.FillEllipse(b, x, y + 3 * k, d, d);
        if (Focused && ShowFocusCues)
            using (var pen = new Pen(Theme.Accent, k)) using (var p = Gfx.RoundRect(Rectangle.Inflate(track, 1, (int)(2 * k)), h / 2)) g.DrawPath(pen, p);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(TextOffset(k), 0, Width - TextOffset(k), Height), Enabled ? ForeColor : Theme.Border,
            TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }
}

/// Zahlenfeld: dunkle Pfeile; das Mausrad ändert den Wert nur, wenn man das Feld vorher selbst angeklickt hat –
/// sonst verstellte man beim Scrollen über die Seite unbemerkt Grenzwerte
sealed class NumberBox : NumericUpDown
{
    bool _clicked;

    public NumberBox()
    {
        if (Controls.Count > 0) Controls[0].Paint += PaintArrows;
        foreach (Control c in Controls) c.MouseDown += (_, _) => _clicked = true;
    }

    void PaintArrows(object? s, PaintEventArgs e)
    {
        var c = (Control)s!;
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = c.Width, h = c.Height, a = Math.Max(2.5f, w * 0.2f);
        using var b = new SolidBrush(Enabled ? Theme.Muted : Theme.Border);
        g.FillPolygon(b, new[] { new PointF(w / 2 - a, h * 0.36f), new PointF(w / 2 + a, h * 0.36f), new PointF(w / 2, h * 0.36f - a) });
        g.FillPolygon(b, new[] { new PointF(w / 2 - a, h * 0.64f), new PointF(w / 2 + a, h * 0.64f), new PointF(w / 2, h * 0.64f + a) });
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var p = new Pen(ContainsFocus ? Theme.Accent : Theme.Border);
        e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
    }
    protected override void OnEnter(EventArgs e) { base.OnEnter(e); Invalidate(); }
    protected override void OnLeave(EventArgs e) { base.OnLeave(e); _clicked = false; Invalidate(); }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (_clicked && ContainsFocus) { base.OnMouseWheel(e); return; }
        if (e is HandledMouseEventArgs h) h.Handled = true;
        Ui.ScrollPage(this, e);
    }
}

/// Auswahlliste im dunklen Design
sealed class DarkCombo : ComboBox
{
    public DarkCombo()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        DropDownStyle = ComboBoxStyle.DropDownList;
        FlatStyle = FlatStyle.Flat;
        BackColor = Theme.CardHero;
        ForeColor = Theme.Text;
        DarkMode.Use(this);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ItemHeight = (int)(20 * Dpi.K(this));
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        bool sel = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
        using (var b = new SolidBrush(sel ? Theme.Border : BackColor)) e.Graphics.FillRectangle(b, e.Bounds);
        if (e.Index < 0) return;
        float k = Dpi.K(this);
        var r = e.Bounds; r.X += (int)(4 * k); r.Width -= (int)(4 * k);
        TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, r, Enabled ? ForeColor : Theme.Muted,
            TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != 0xF || !IsHandleCreated) return;   // WM_PAINT: Rahmen und Pfeil darüber
        using var g = Graphics.FromHwnd(Handle);
        float k = Dpi.K(this);
        int bw = (int)(20 * k);
        using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, Width - bw, 0, bw, Height);
        using (var p = new Pen(Theme.Border)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float cx = Width - bw / 2f - k, cy = Height / 2f, a = 3.5f * k;
        using var pen = new Pen(Enabled ? Theme.Muted : Theme.Border, 1.5f * k);
        g.DrawLines(pen, new[] { new PointF(cx - a, cy - a / 2), new PointF(cx, cy + a / 2), new PointF(cx + a, cy - a / 2) });
    }

    /// Das Mausrad blättert nur in der aufgeklappten Liste. Sonst machte Scrollen über die Seite aus einem
    /// Lüfter unbemerkt eine Pumpe oder aus „automatisch“ einen Helfer.
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (DroppedDown) { base.OnMouseWheel(e); return; }
        if (e is HandledMouseEventArgs h) h.Handled = true;   // beim Scrollen nichts verstellen
        Ui.ScrollPage(this, e);
    }
}

/// Abgerundeter Knopf
sealed class FlatBtn : Button
{
    bool _hover, _down;
    public FlatBtn()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        BackColor = Theme.CardHero;
        ForeColor = Theme.Text;
        Cursor = Cursors.Hand;
        UseMnemonic = false;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = Dpi.K(this);
        g.Clear(Ui.BackOf(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool plain = BackColor == Ui.BackOf(this) && FlatAppearance.BorderSize == 0;   // Aufklapp-Zeile
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var p = Gfx.RoundRect(r, (int)(8 * k)))
        {
            var bg = !Enabled ? Theme.Card : _hover ? Blend(BackColor, Theme.Text, _down ? 0.14f : 0.07f) : BackColor;
            using (var b = new SolidBrush(bg)) g.FillPath(b, p);
            if (!plain)
                using (var pen = new Pen(Focused && ShowFocusCues ? Theme.Accent : Theme.Border)) g.DrawPath(pen, p);
        }
        int pad = (int)(8 * k);
        var left = TextAlign is ContentAlignment.MiddleLeft;
        TextRenderer.DrawText(g, Text, Font, new Rectangle(pad, 0, Width - 2 * pad, Height), Enabled ? ForeColor : Theme.Muted,
            TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding |
            (left ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter));
    }

    public static Color Blend(Color a, Color b, float f) =>
        Color.FromArgb((int)(a.R + (b.R - a.R) * f), (int)(a.G + (b.G - a.G) * f), (int)(a.B + (b.B - a.B) * f));
}

// ===========================================================================
// Seite: ordnet ihre Inhalte selbst an (statt FlowLayoutPanel) und kann in Unterreiter aufgeteilt sein
//   - AddFull:   über die ganze Breite
//   - IGridTile: Kacheln im Raster, füllen die Breite, kleine stapeln sich neben großen
//   - IFillTile: gleich breite Karten, so viele Spalten wie passen
// Inhalte nicht gewählter Unterreiter bekommen gar kein Fenster – die Seiten öffnen dadurch sofort.
// ===========================================================================
interface IGridTile { (int Cols, int Rows) Span(int maxCols); }
interface IFillTile { int MinTileWidth { get; } }

class PagePanel : Panel
{
    readonly HashSet<Control> _full = new();
    readonly Dictionary<Control, string> _tabOf = new();
    readonly HashSet<Control> _folded = new();
    readonly List<string> _tabs = new();
    string _adding = "";
    bool _laying;

    public IReadOnlyList<string> Tabs => _tabs;
    public string Tab { get; private set; } = "";
    /// Unterreiter haben sich geändert (hinzugekommen, verschwunden, gewechselt)
    public event Action? TabsChanged;

    public PagePanel()
    {
        AutoScroll = true;
        DoubleBuffered = true;
        BackColor = Theme.Background;
        float k = Dpi.K(this);
        Padding = new Padding((int)(18 * k), (int)(4 * k), (int)(8 * k), (int)(16 * k));
        DarkMode.Use(this);
    }

    /// Alles ab hier gehört zu diesem Unterreiter
    protected void BeginTab(string name)
    {
        _adding = name;
        if (!_tabs.Contains(name)) _tabs.Add(name);
        if (Tab.Length == 0) Tab = name;
    }

    public void AddFull(Control c)
    {
        _full.Add(c);
        Controls.Add(c);
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        var c = e.Control!;
        _tabOf[c] = _adding;
        c.Visible = Shown(c);
        base.OnControlAdded(e);
    }

    protected override void OnControlRemoved(ControlEventArgs e)
    {
        var c = e.Control!;
        _full.Remove(c); _tabOf.Remove(c); _folded.Remove(c);
        base.OnControlRemoved(e);
    }

    bool Shown(Control c) => !_folded.Contains(c) && (_tabOf.GetValueOrDefault(c, "") is var t && (t.Length == 0 || t == Tab));

    /// Zugeklappt (unabhängig vom Unterreiter)
    public static void SetFolded(Control c, bool folded)
    {
        if (c.Parent is PagePanel p)
        {
            if (folded) p._folded.Add(c); else p._folded.Remove(c);
            c.Visible = p.Shown(c);
        }
        else c.Visible = !folded;
    }

    public void ShowTab(string name)
    {
        if (name == Tab || !_tabs.Contains(name)) return;
        Tab = name;
        SuspendLayout();
        AutoScrollPosition = Point.Empty;
        foreach (Control c in Controls) c.Visible = Shown(c);
        ResumeLayout();
        TabsChanged?.Invoke();
    }

    /// Seite leeren und neu füllen; Unterreiter und Rollposition bleiben
    protected void Refill(Action build)
    {
        var pos = AutoScrollPosition;
        bool was = IsHandleCreated && Visible;
        if (was) SendMessage(Handle, 0x0B, 0, 0);   // WM_SETREDRAW aus: kein Flackern beim Umbau
        SuspendLayout();
        try
        {
            var old = Controls.Cast<Control>().ToList();
            Controls.Clear();
            foreach (var c in old) c.Dispose();
            _tabs.Clear();
            _adding = "";
            string keep = Tab;
            Tab = keep;
            build();
            if (!_tabs.Contains(Tab)) Tab = _tabs.FirstOrDefault() ?? "";
            foreach (Control c in Controls) c.Visible = Shown(c);
        }
        finally
        {
            ResumeLayout();
            AutoScrollPosition = new Point(0, -pos.Y);
            if (was) { SendMessage(Handle, 0x0B, 1, 0); Invalidate(true); }
        }
        TabsChanged?.Invoke();
    }

    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, int w, int l);

    /// Knöpfe und Untertitel im Seitenkopf
    public virtual void BuildHead(PageHead head) { }

    /// Nutzbare Breite; der Platz für den Rollbalken bleibt immer frei, damit beim Erscheinen nichts springt
    public int ContentWidth => Math.Max(100, Width - Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);

    protected override void OnLayout(LayoutEventArgs e)
    {
        if (_laying) return;
        _laying = true;
        try
        {
            int h = Arrange();
            if (AutoScrollMinSize.Height != h) AutoScrollMinSize = new Size(0, h);
        }
        finally { _laying = false; }
        base.OnLayout(e);
    }

    protected override Point ScrollToControl(Control activeControl) => DisplayRectangle.Location;   // beim Anklicken nicht springen

    int Arrange()
    {
        float k = Dpi.K(this);
        int gap = (int)(12 * k), left = Padding.Left, w = ContentWidth;
        int off = AutoScrollPosition.Y, y = Padding.Top;
        var list = Controls.Cast<Control>().Where(Shown).ToList();
        for (int i = 0; i < list.Count;)
        {
            var c = list[i];
            if (_full.Contains(c))
            {
                y += c.Margin.Top;
                c.SetBounds(left, y + off, w, c.Height);
                y += c.Height + c.Margin.Bottom;   // Höhe nach dem Setzen: manche Karten passen sie an die Breite an
                i++;
                continue;
            }
            int n = i;
            if (c is IGridTile)
            {
                while (n < list.Count && list[n] is IGridTile && !_full.Contains(list[n])) n++;
                y = Masonry(list.GetRange(i, n - i), left, y, off, w, gap, k);
            }
            else if (c is IFillTile f)
            {
                int min = f.MinTileWidth;
                while (n < list.Count && list[n] is IFillTile g && g.MinTileWidth == min) n++;
                int cols = Math.Clamp((w + gap) / (min + gap), 1, 6);
                // schmale Karten (Profile): gleich volle Zeilen statt einer einzelnen übrig gebliebenen Karte
                if (min < 300 * k) for (cols = Math.Min(cols, n - i); cols > 1 && (n - i) % cols != 0;) cols--;
                for (int j = i; j < n; j += cols)
                {
                    int rowH = 0;
                    for (int m = j; m < Math.Min(n, j + cols); m++)
                    {
                        int q = m - j, x0 = q * (w + gap) / cols, x1 = (q + 1) * (w + gap) / cols - gap;
                        list[m].SetBounds(left + x0, y + off, x1 - x0, list[m].Height);
                        rowH = Math.Max(rowH, list[m].Height);
                    }
                    y += rowH + gap;
                }
            }
            else
            {
                // normale Größe, nebeneinander mit Umbruch
                int x = 0, rowH = 0;
                while (n < list.Count && !_full.Contains(list[n]) && list[n] is not (IGridTile or IFillTile))
                {
                    var t = list[n];
                    int tw = t.Width + t.Margin.Horizontal;
                    if (x > 0 && x + tw > w) { y += rowH; x = rowH = 0; }
                    t.Location = new Point(left + x + t.Margin.Left, y + off + t.Margin.Top);
                    x += tw;
                    rowH = Math.Max(rowH, t.Height + t.Margin.Vertical);
                    n++;
                }
                y += rowH;
            }
            i = n;
        }
        return y + Padding.Bottom;
    }

    /// Raster: jede Kachel an den ersten freien Platz (von oben links), zwei halbe Höhen = eine normale Kachel
    static int Masonry(List<Control> tiles, int left, int y, int off, int w, int gap, float k)
    {
        int cols = Math.Clamp((int)((w + gap) / (292 * k + gap)), 1, 8);
        int unit = (int)(108 * k);
        var used = new List<bool[]>();
        bool Free(int r, int c, int cs, int rs)
        {
            for (int a = r; a < r + rs; a++)
            {
                while (used.Count <= a) used.Add(new bool[cols]);
                for (int b = c; b < c + cs; b++) if (used[a][b]) return false;
            }
            return true;
        }
        int bottom = 0;
        foreach (var t in tiles)
        {
            var (cs, rs) = ((IGridTile)t).Span(cols);
            cs = Math.Clamp(cs, 1, cols);
            bool placed = false;
            for (int r = 0; !placed; r++)
                for (int c = 0; c + cs <= cols && !placed; c++)
                {
                    if (!Free(r, c, cs, rs)) continue;
                    for (int a = r; a < r + rs; a++) for (int b = c; b < c + cs; b++) used[a][b] = true;
                    int x0 = c * (w + gap) / cols, x1 = (c + cs) * (w + gap) / cols - gap;
                    t.SetBounds(left + x0, y + off + r * (unit + gap), x1 - x0, rs * unit + (rs - 1) * gap);
                    bottom = Math.Max(bottom, r + rs);
                    placed = true;
                }
        }
        return y + bottom * (unit + gap);
    }
}

// ===========================================================================
// Kopf einer Seite: Titel und Unterreiter
// ===========================================================================
sealed class PageHead : Control
{
    readonly PagePanel _page;
    readonly List<Rectangle> _hit = new();
    readonly List<Control> _right = new();
    int _hover = -1, _titleX, _rightX;
    Control? _left;
    public string Subtitle { get; set; } = "";
    Font TitleFont => Dpi.F("Segoe UI Semibold", 17f, this);
    Font TabFont => Dpi.F("Segoe UI Semibold", 9.5f, this);

    public PageHead(string title, PagePanel page)
    {
        Text = title;
        _page = page;
        BackColor = Theme.Background;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        page.TabsChanged += () => { if (!IsDisposed) { Fit(); Invalidate(); } };
    }

    /// Knopf rechts im Kopf (zuletzt hinzugefügt = ganz rechts)
    public void AddRight(Control c)
    {
        c.BackColor = c is Button ? Theme.CardHero : Theme.Background;
        _right.Add(c);
        Controls.Add(c);
        c.SizeChanged += (_, _) => Fit();
        c.VisibleChanged += (_, _) => Fit();
        Fit();
    }

    /// Zurück-Knopf links vor dem Titel
    public void SetLeft(Control c) { _left = c; Controls.Add(c); Fit(); }

    void PlaceButtons(float k)
    {
        int y = (int)(13 * k), h = (int)(32 * k), x = Width - (int)(8 * k) - SystemInformation.VerticalScrollBarWidth;
        for (int i = _right.Count - 1; i >= 0; i--)
        {
            var c = _right[i];
            if (!GetState(c)) continue;
            x -= c.Width;
            c.SetBounds(x, y, c.Width, h);
            x -= (int)(8 * k);
        }
        _rightX = x;
        _titleX = (int)(18 * k);
        if (_left != null) { _left.SetBounds(_titleX, y, _left.Width, h); _titleX = _left.Right + (int)(14 * k); }
    }

    // Control.Visible liefert false, solange die Seite verborgen ist – hier zählt, ob der Knopf selbst ausgeblendet wurde
    readonly HashSet<Control> _hidden = new();
    bool GetState(Control c) => !_hidden.Contains(c);
    public void ShowRight(Control c, bool show)
    {
        if (show) _hidden.Remove(c); else _hidden.Add(c);
        c.Visible = show;
        Fit();
    }

    /// Unterreiter brechen bei schmalem Fenster in eine zweite Zeile um
    void Fit()
    {
        float k = Dpi.K(this);
        PlaceButtons(k);
        _hit.Clear();
        int x = (int)(18 * k), y = (int)(54 * k), h = (int)(32 * k);
        foreach (var t in _page.Tabs)
        {
            int w = TextRenderer.MeasureText(t, TabFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + (int)(24 * k);
            if (x + w > Width - (int)(12 * k) && x > (int)(18 * k)) { x = (int)(18 * k); y += h + (int)(4 * k); }
            _hit.Add(new Rectangle(x, y, w, h));
            x += w + (int)(4 * k);
        }
        int want = _hit.Count > 0 ? _hit[^1].Bottom + (int)(8 * k) : (int)(58 * k);
        if (Height != want) Height = want;
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Fit(); }
    protected override void OnSizeChanged(EventArgs e) { Fit(); base.OnSizeChanged(e); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = _hit.FindIndex(r => r.Contains(e.Location));
        if (h != _hover) { _hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        base.OnMouseMove(e);
    }
    protected override void OnMouseLeave(EventArgs e) { _hover = -1; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        int h = _hit.FindIndex(r => r.Contains(e.Location));
        if (h >= 0 && h < _page.Tabs.Count) _page.ShowTab(_page.Tabs[h]);
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = Dpi.K(this);
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        const TextFormatFlags tf = TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        int space = Math.Max(0, _rightX - _titleX);
        int tw = Math.Min(space, Ui.TextWidth(g, Text, TitleFont) + (int)(4 * k));
        TextRenderer.DrawText(g, Text, TitleFont, new Rectangle(_titleX, (int)(10 * k), tw, (int)(38 * k)), Theme.Text, tf);
        if (Subtitle.Length > 0)
            TextRenderer.DrawText(g, Subtitle, Dpi.F("Segoe UI", 9f, this), new Rectangle(_titleX + tw + (int)(12 * k), (int)(14 * k), Math.Max(0, space - tw - (int)(12 * k)), (int)(38 * k)), Theme.Muted, tf);
        for (int i = 0; i < _hit.Count && i < _page.Tabs.Count; i++)
        {
            bool sel = _page.Tabs[i] == _page.Tab;
            if (sel || i == _hover)
                using (var p = Gfx.RoundRect(_hit[i], (int)(8 * k)))
                using (var b = new SolidBrush(sel ? Theme.CardHero : Theme.Card)) g.FillPath(b, p);
            TextRenderer.DrawText(g, _page.Tabs[i], TabFont, _hit[i], sel ? Theme.Accent : i == _hover ? Theme.Text : Theme.Muted,
                TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }
}

/// Kopf + Seite als ein Bereich im Hauptfenster
sealed class PageFrame : Panel
{
    public PagePanel Page { get; }
    public PageFrame(string title, PagePanel page)
    {
        Page = page;
        Dock = DockStyle.Fill;
        Visible = false;
        BackColor = Theme.Background;
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
        var head = new PageHead(title, page) { Dock = DockStyle.Top, Height = (int)((page.Tabs.Count > 0 ? 94 : 58) * Dpi.K(this)) };
        Controls.Add(head);
        page.BuildHead(head);
    }
}

// ===========================================================================
// Leiste links: Bereiche, Lüfterprofile zum Schnellwechsel, Schutz-Anzeige, Version
// ===========================================================================
sealed class SideRail : Control
{
    public sealed record Nav(int Id, string Text, Func<string?>? Count = null);

    enum Hit { None, Nav, Profile, Safety, Update, TopMost }

    string _shown = "";
    /// Jede Sekunde aufgerufen: neu gezeichnet wird nur, wenn sich wirklich etwas geändert hat
    public void Sync()
    {
        string now = Fans is { } f ? $"{f.SafetyState()}|{f.Profile}|{f.Override}|{string.Join(',', Items.Select(i => i.Count?.Invoke()))}" : "";
        if (now == _shown) return;
        _shown = now;
        Invalidate();
    }

    readonly List<(Rectangle R, Hit Kind, int Index)> _zones = new();
    (Hit Kind, int Index) _hover;
    public List<Nav> Items { get; } = new();
    public int Selected { get; set; }
    public FanController? Fans { get; set; }
    public Image? Logo { get; set; }
    public bool TopMostOn { get; private set; }
    public string UpdateText { get; set; } = "Nach Updates suchen";

    public event Action<int>? Navigate;
    public event Action<FanProfile>? Profile;
    public event Action? Safety, CheckUpdate;
    public event Action<bool>? TopMostChanged;

    Font BrandFont => Dpi.F("Segoe UI Semibold", 11.5f, this);
    Font NavFont => Dpi.F("Segoe UI Semibold", 10f, this);
    Font TextFont => Dpi.F("Segoe UI", 9f, this);
    Font SmallFont => Dpi.F("Segoe UI", 8.25f, this);
    Font SmallBold => Dpi.F("Segoe UI Semibold", 9f, this);

    public SideRail()
    {
        BackColor = Theme.Header;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    (Hit, int) At(Point p)
    {
        foreach (var z in _zones) if (z.R.Contains(p)) return (z.Kind, z.Index);
        return (Hit.None, 0);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var h = At(e.Location);
        if (h != _hover) { _hover = h; Cursor = h.Item1 == Hit.None ? Cursors.Default : Cursors.Hand; Invalidate(); }
        base.OnMouseMove(e);
    }
    protected override void OnMouseLeave(EventArgs e) { _hover = default; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var (kind, i) = At(e.Location);
        switch (kind)
        {
            case Hit.Nav: Navigate?.Invoke(i); break;
            case Hit.Profile: Profile?.Invoke(Profiles.All[i].Profile); break;
            case Hit.Safety: Safety?.Invoke(); break;
            case Hit.Update: CheckUpdate?.Invoke(); break;
            case Hit.TopMost: TopMostOn = !TopMostOn; TopMostChanged?.Invoke(TopMostOn); Invalidate(); break;
        }
    }

    const TextFormatFlags L = TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = Dpi.K(this);
        int S(float v) => (int)(v * k);
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        _zones.Clear();
        int pad = S(10), w = Width - 2 * pad - 1;

        void Round(Rectangle r, Color c, int rad = 8)
        {
            using var p = Gfx.RoundRect(r, S(rad));
            using var b = new SolidBrush(c);
            g.FillPath(b, p);
        }

        // Marke
        int y = S(18);
        if (Logo != null) g.DrawImage(Logo, new Rectangle(S(18), y, S(26), S(26)));
        else Round(new Rectangle(S(18), y + S(2), S(22), S(22)), Theme.Accent, 6);
        TextRenderer.DrawText(g, "Toast Temperatur", BrandFont, new Rectangle(S(52), y, Width - S(56), S(26)), Theme.Text, L);
        y += S(42);

        // Bereiche
        foreach (var it in Items)
        {
            var r = new Rectangle(pad, y, w, S(34));
            bool sel = it.Id == Selected, hov = _hover == (Hit.Nav, it.Id);
            if (sel) Round(r, Theme.Accent); else if (hov) Round(r, Theme.CardHero);
            TextRenderer.DrawText(g, it.Text, NavFont, new Rectangle(r.X + S(12), r.Y, r.Width - S(50), r.Height), sel ? Theme.AccentInk : hov ? Theme.Text : Theme.Muted, L);
            if (it.Count?.Invoke() is string n)
                TextRenderer.DrawText(g, n, NavFont, new Rectangle(r.Right - S(46), r.Y, S(36), r.Height), sel ? Theme.AccentInk : Theme.Muted,
                    TextFormatFlags.NoPrefix | TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            _zones.Add((r, Hit.Nav, it.Id));
            y += S(37);
        }

        // unten: von unten nach oben aufbauen, damit bei wenig Höhe zuerst die Profile entfallen
        int b0 = Height - S(12);
        var top = new Rectangle(pad, b0 - S(28), w, S(28));
        if (_hover.Kind == Hit.TopMost) Round(top, Theme.CardHero);
        int tw = S(28), th = S(15);
        var tr = new Rectangle(top.X + S(10), top.Y + (top.Height - th) / 2, tw, th);
        Round(tr, TopMostOn ? Theme.Accent : Theme.Grid, 20);
        float d = th - 5 * k;
        using (var b = new SolidBrush(TopMostOn ? Theme.AccentInk : Theme.Muted)) g.FillEllipse(b, TopMostOn ? tr.Right - d - 2.5f * k : tr.X + 2.5f * k, tr.Y + 2.5f * k, d, d);
        TextRenderer.DrawText(g, "Immer im Vordergrund", SmallFont, new Rectangle(tr.Right + S(8), top.Y, top.Right - tr.Right - S(8), top.Height), Theme.Muted, L);
        _zones.Add((top, Hit.TopMost, 0));

        var up = new Rectangle(pad, top.Y - S(28), w, S(28));
        if (_hover.Kind == Hit.Update) Round(up, Theme.CardHero);
        TextRenderer.DrawText(g, $"v{Updater.CurrentVersion.ToString(3)}  ·  {UpdateText}", SmallFont, new Rectangle(up.X + S(10), up.Y, up.Width - S(12), up.Height),
            _hover.Kind == Hit.Update ? Theme.Text : Theme.Muted, L);
        _zones.Add((up, Hit.Update, 0));

        int limit = up.Y - S(8);
        if (Fans is { Channels.Count: > 0 } f)
        {
            // Schutz-Anzeige
            var (level, title, text) = f.SafetyState();
            var col = level switch { 0 => Theme.Cool, 1 => Theme.Warm, _ => Theme.Hot };
            var inner = new Size(w - S(20), 1000);
            const TextFormatFlags wrap = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
            int lines = Math.Min(S(46), TextRenderer.MeasureText(g, text, SmallFont, inner, wrap).Height);
            var box = new Rectangle(pad, limit - lines - S(38), w, lines + S(38));
            if (box.Y > y + S(4))
            {
                using (var p = Gfx.RoundRect(box, S(10)))
                {
                    using var b = new SolidBrush(_hover.Kind == Hit.Safety ? Theme.CardHero : level == 2 ? FlatBtn.Blend(Theme.Card, Theme.Hot, 0.18f) : Theme.Card);
                    g.FillPath(b, p);
                    using var pen = new Pen(level == 2 ? Theme.Hot : Theme.Border);
                    g.DrawPath(pen, p);
                }
                using (var b = new SolidBrush(col)) g.FillEllipse(b, box.X + S(10), box.Y + S(14), S(8), S(8));
                TextRenderer.DrawText(g, title, SmallBold, new Rectangle(box.X + S(24), box.Y + S(8), w - S(32), S(20)), col, L);
                TextRenderer.DrawText(g, text, SmallFont, new Rectangle(box.X + S(10), box.Y + S(29), w - S(20), lines), Theme.Muted, wrap | TextFormatFlags.EndEllipsis);
                _zones.Add((box, Hit.Safety, 0));
                limit = box.Y - S(8);
            }

            // Profile zum Schnellwechsel
            int need = S(32) + Profiles.All.Length * S(29);
            y += S(10);
            if (y + need <= limit)
            {
                TextRenderer.DrawText(g, "Lüfterprofil" + (f.Override != null ? " (automatisch)" : ""), SmallFont, new Rectangle(pad + S(12), y, w - S(12), S(22)), Theme.Muted, L);
                y += S(26);
                for (int i = 0; i < Profiles.All.Length; i++)
                {
                    var p = Profiles.All[i];
                    var r = new Rectangle(pad, y, w, S(28));
                    bool sel = f.Profile == p.Profile, hov = _hover == (Hit.Profile, i);
                    if (sel || hov) Round(r, sel ? Theme.CardHero : Theme.Card);
                    using (var b = new SolidBrush(ProfileButton.ColorFor(p.Profile))) g.FillEllipse(b, r.X + S(12), r.Y + S(10), S(8), S(8));
                    TextRenderer.DrawText(g, p.Title, sel ? SmallBold : TextFont, new Rectangle(r.X + S(28), r.Y, r.Width - S(32), r.Height), sel || hov ? Theme.Text : Theme.Muted, L);
                    _zones.Add((r, Hit.Profile, i));
                    y += S(29);
                }
            }
        }
        using var line = new Pen(Theme.Border);
        g.DrawLine(line, Width - 1, 0, Width - 1, Height);
    }
}
