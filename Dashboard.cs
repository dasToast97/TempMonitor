using System.Drawing.Drawing2D;
using System.Drawing.Text;
using LibreHardwareMonitor.Hardware;

namespace TempMonitor;

// ===========================================================================
// Verlauf aller Sensoren (bis 1 Stunde). Bleibt erhalten, wenn Ansichten neu aufgebaut werden.
// ===========================================================================
sealed class HistoryStore
{
    /// Höchstens 1 Stunde (1 Wert pro Sekunde) im Speicher
    public const int Capacity = 3600;
    public static readonly int[] WindowChoices = { 1, 5, 15, 30, 60 };
    /// Angezeigter Zeitraum in Punkten (Sekunden), einstellbar in der Übersicht
    public static int MaxPoints => Math.Clamp(UiState.Instance.TileMinutes, 1, 60) * 60;
    readonly object _lock = new();

    /// Ringspeicher: wächst nur bis zur gefüllten Stunde und verschiebt nie etwas
    sealed class Ring
    {
        float[] _d = new float[256];
        int _head;
        public int Count { get; private set; }
        public long Total { get; private set; }
        public void Add(float v)
        {
            if (Count == _d.Length && _d.Length < Capacity)
            {
                var n = new float[Math.Min(Capacity, _d.Length * 2)];
                Tail(Count).CopyTo(n, 0);
                _d = n;
                _head = Count;
            }
            _d[_head % _d.Length] = v;
            _head = (_head + 1) % _d.Length;
            if (Count < _d.Length) Count++;
            Total++;
        }
        public float[] Tail(int n)
        {
            n = Math.Min(n, Count);
            var r = new float[n];
            int start = ((_head - n) % _d.Length + _d.Length) % _d.Length, first = Math.Min(n, _d.Length - start);
            Array.Copy(_d, start, r, 0, first);
            Array.Copy(_d, 0, r, first, n - first);
            return r;
        }
        public float Mean(int n)
        {
            n = Math.Min(n, Count);
            float sum = 0;
            for (int i = 1; i <= n; i++) sum += _d[((_head - i) % _d.Length + _d.Length) % _d.Length];
            return sum / n;
        }
    }

    readonly Dictionary<string, Ring> _byId = new();
    readonly Dictionary<ISensor, Ring> _bySensor = new(ReferenceEqualityComparer.Instance);
    ISensor[] _sensors = Array.Empty<ISensor>();
    int _age;

    Ring? For(ISensor s, bool create)
    {
        // Die Kennung als Text zu bilden ist teuer -> nur einmal je Sensor
        if (_bySensor.TryGetValue(s, out var r)) return r;
        string id = s.Identifier.ToString();
        if (!_byId.TryGetValue(id, out r))
        {
            if (!create) return null;
            _byId[id] = r = new Ring();
        }
        return _bySensor[s] = r;
    }

    /// Wird bei jeder Messung im Hintergrund aufgerufen
    public void Record(IComputer computer)
    {
        // Sensorliste nur ab und zu neu einsammeln (neue Laufwerke, Sensoren, die erst später erscheinen)
        if (_age++ % 15 == 0) _sensors = computer.Hardware.SelectMany(MainForm.AllSensors).ToArray();
        lock (_lock)
        {
            foreach (var s in _sensors)
                if (s.Value is float v && !float.IsNaN(v)) For(s, create: true)!.Add(v);
        }
    }

    /// Werte + Anzahl aller bisherigen Messungen (damit Abschnitte fest an der Zeit hängen)
    public (float[] Data, long Total) GetWithTotal(ISensor? s)
    {
        if (s == null) return (Array.Empty<float>(), 0);
        lock (_lock)
            return For(s, create: false) is Ring r ? (r.Tail(MaxPoints), r.Total) : (Array.Empty<float>(), 0);
    }

    public float[] Get(ISensor? s) => GetWithTotal(s).Data;

    /// Mittel der letzten n Werte
    public float? Mean(ISensor s, int n)
    {
        lock (_lock) return For(s, create: false) is { Count: > 0 } r ? r.Mean(n) : null;
    }

    public static string WindowText(int min) => min >= 60 ? "1 Std" : $"{min} Min";
}

// ===========================================================================
// Kacheln der Übersicht (gespeichert in ui.json)
// ===========================================================================
enum TileSize { Small, Medium, Large }

sealed class TileConfig
{
    public string Kind { get; set; } = "hw";   // "hw" = ganzes Bauteil, "sensor" = einzelner Sensor
    public string Id { get; set; } = "";
    public TileSize Size { get; set; } = TileSize.Medium;
}

static class TileSizes
{
    public static string Name(TileSize s) => s switch { TileSize.Small => "Klein", TileSize.Large => "Groß", _ => "Mittel" };
}

// ===========================================================================
// Hilfen rund um Hardware & Sensoren
// ===========================================================================
static class Hw
{
    public static IHardware? Find(IComputer c, string id) =>
        c.Hardware.FirstOrDefault(h => h.Identifier.ToString() == id);

    public static (ISensor Sensor, IHardware Top)? FindSensor(IComputer c, string id)
    {
        foreach (var hw in c.Hardware)
            foreach (var s in MainForm.AllSensors(hw))
                if (s.Identifier.ToString() == id) return (s, hw);
        return null;
    }

    public static string Category(IHardware hw) => MainForm.Category(hw.HardwareType);

    /// Wichtigster Wert eines Bauteils: Haupttemperatur, sonst Auslastung, sonst erster Wert
    public static ISensor? Main(IHardware hw)
    {
        var temps = MainForm.AllSensors(hw).Where(MainForm.IsUsefulTemp).ToList();
        if (temps.Count > 0) return MainForm.PickMain(hw, temps);
        return MainForm.MainLoad(hw) ?? MainForm.AllSensors(hw).FirstOrDefault(s => s.Value.HasValue);
    }

    /// Passende Auslastung zu einem Wert: gleicher Name (z. B. "CPU Core #3") oder Gesamtlast
    public static ISensor? LoadFor(IComputer c, IHardware hw, ISensor s)
    {
        if (s.SensorType == SensorType.Load) return null;
        var same = MainForm.AllSensors(hw).FirstOrDefault(x => x.SensorType == SensorType.Load && x.Name == s.Name);
        if (same != null) return same;
        if (hw.HardwareType == HardwareType.Motherboard)
            return c.Hardware.Where(h => h.HardwareType == HardwareType.Cpu).Select(MainForm.MainLoad).FirstOrDefault();
        return MainForm.MainLoad(hw);
    }

    public static string SensorLabel(ISensor s) =>
        s.SensorType is SensorType.Fan or SensorType.Control ? FanNaming.Label(s) : s.Name;

    public static bool IsEmptyFanPort(ISensor s) => FanNaming.Hidden.Contains(s.Identifier.ToString());

    /// Standard-Übersicht: CPU, GPU, Mainboard mittel, Rest klein
    public static List<TileConfig> DefaultTiles(IComputer c)
    {
        var list = new List<TileConfig>();
        foreach (var hw in c.Hardware.OrderBy(h => MainForm.Order(h.HardwareType)))
        {
            if (!MainForm.AllSensors(hw).Any(MainForm.IsUsefulTemp)) continue;
            bool big = hw.HardwareType is HardwareType.Cpu or HardwareType.Motherboard
                or HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
            list.Add(new TileConfig { Kind = "hw", Id = hw.Identifier.ToString(), Size = big ? TileSize.Medium : TileSize.Small });
        }
        if (FanController.Current is { Channels.Count: > 0 })
            list.Insert(Math.Min(3, list.Count), new TileConfig { Kind = "fans", Id = "fans", Size = TileSize.Large });
        return list;
    }
}

// ===========================================================================
// Eine Kachel: Bauteil oder einzelner Sensor, in drei Größen
// ===========================================================================
sealed class SensorTile : Control, IGridTile
{
    Font TitleM => Dpi.F("Segoe UI Semibold", 10.5f, this);
    Font SubFont => Dpi.F("Segoe UI", 8.5f, this);
    Font ValueS => Dpi.F("Segoe UI Semibold", 20f, this);
    Font ValueM => Dpi.F("Segoe UI Semibold", 28f, this);
    Font BadgeFont => Dpi.F("Segoe UI Semibold", 8.5f, this);
    Font TinyFont => Dpi.F("Segoe UI", 7.5f, this);

    readonly HistoryStore _hist;
    readonly string _title, _subtitle;
    readonly Color _accent;
    readonly bool _component;
    bool _hover;

    public ISensor Sensor { get; }
    public ISensor? Load { get; }
    public TileSize TileSize { get; }
    public bool Dimmed { get; set; }
    public bool Clickable { get; set; }
    public event Action? Opened;

    public SensorTile(HistoryStore hist, ISensor sensor, ISensor? load, string title, string subtitle,
                      Color accent, TileSize size, bool component)
    {
        _hist = hist;
        Sensor = sensor;
        Load = load;
        _title = title;
        _subtitle = subtitle;
        _accent = accent;
        TileSize = size;
        _component = component;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
    }

    float K => Dpi.K(this);
    int S(float px) => (int)(px * K);

    public (int Cols, int Rows) Span(int maxCols) => TileSize switch
    {
        TileSize.Small => (1, 1),
        TileSize.Large => (2, 2),
        _ => (1, 2),
    };

    protected override void OnCreateControl() { base.OnCreateControl(); Cursor = Clickable ? Cursors.Hand : Cursors.Default; }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && Clickable) Opened?.Invoke();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (!Clickable) { Sensor.ResetMin(); Sensor.ResetMax(); Invalidate(); }
    }

    bool IsTemp => Sensor.SensorType == SensorType.Temperature;
    bool IsPercent => Sensor.SensorType is SensorType.Load or SensorType.Control or SensorType.Level;

    /// Mainboard hat keine eigene Last -> dort wird die CPU-Last gezeigt und so beschriftet
    string LoadLabel => Load != null && Load.Hardware.HardwareType == HardwareType.Cpu
                        && Sensor.Hardware.HardwareType != HardwareType.Cpu ? "CPU-Last" : "Last";

    string ValueText(float v, bool compact) => IsTemp
        ? (compact ? $"{v:0}°" : $"{v:0}°")
        : SensorFormat.Value(Sensor.SensorType, v);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = K;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Theme.Background);

        TileArt.Card(g, this, _hover && Clickable, _accent, k);

        const TextFormatFlags L = TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        const TextFormatFlags R = TextFormatFlags.NoPrefix | TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;

        float? cur = Display();
        var valCol = cur is float c && IsTemp ? Theme.ForTemp(c, Sensor) : Theme.Text;
        bool small = TileSize == TileSize.Small;
        int x = S(16), w = Width - S(32);

        // Zeile 1: Farbpunkt, Name, rechts die Auslastung
        string load = Load?.Value is float ld ? $"{LoadLabel} {ld:0} %" : "";
        int lw = load.Length > 0 ? Ui.TextWidth(g, load, SubFont) + S(4) : 0;
        TileArt.Dot(g, _accent, x, S(18), k);
        TextRenderer.DrawText(g, small && _component ? _subtitle : _title, TitleM, new Rectangle(x + S(14), S(10), w - S(18) - lw, S(22)), Theme.Text, L);
        if (lw > 0) TextRenderer.DrawText(g, load, SubFont, new Rectangle(x + w - lw, S(11), lw, S(20)), Theme.Muted, R);

        string mm = Sensor.Min is not float mn || Sensor.Max is not float mx ? ""
            : IsTemp ? $"min {mn:0}°  ·  max {mx:0}°"
            : $"min {SensorFormat.Value(Sensor.SensorType, mn)}  ·  max {SensorFormat.Value(Sensor.SensorType, mx)}";
        string val = cur is float v ? ValueText(v, small) : "–";

        if (small)
        {
            int vw = Math.Min(w, Ui.TextWidth(g, val, ValueS) + S(6));
            TextRenderer.DrawText(g, val, ValueS, new Rectangle(x, S(33), vw, S(42)), valCol, L);
            var right = new Rectangle(x + vw, S(38), w - vw, S(16));
            TextRenderer.DrawText(g, _component ? _title : _subtitle, SubFont, right, Theme.Muted, R);
            right.Y += S(16);
            TextRenderer.DrawText(g, mm, TinyFont, right, Theme.Muted, R);
            if (IsTemp && cur is float t1) TileArt.Scale(g, new Rectangle(x, S(84), w, S(6)), t1, TempScales.KeyFor(Sensor), k);
            else if (cur is float p1 && IsPercent) TileArt.Bar(g, new Rectangle(x, S(84), w, S(6)), p1, _accent);
        }
        else
        {
            TextRenderer.DrawText(g, _subtitle, SubFont, new Rectangle(x, S(31), w, S(16)), Theme.Muted, L);
            TextRenderer.DrawText(g, val, ValueM, new Rectangle(x - S(1), S(48), w - S(110), S(46)), valCol, L);
            if (cur is float vv && IsTemp)
                TextRenderer.DrawText(g, Theme.Status(vv, Sensor), BadgeFont, new Rectangle(x + w - S(110), S(54), S(110), S(18)), valCol, R);
            TextRenderer.DrawText(g, mm, TinyFont, new Rectangle(x + w - S(170), S(73), S(170), S(16)), Theme.Muted, R);
            if (IsTemp && cur is float t2) TileArt.Scale(g, new Rectangle(x, S(99), w, S(6)), t2, TempScales.KeyFor(Sensor), k);
            else if (cur is float p2 && IsPercent) TileArt.Bar(g, new Rectangle(x, S(99), w, S(6)), p2, _accent);
            DrawGraph(g, new Rectangle(x, S(120), w, Height - S(134)), _accent, k);
        }

        if (Dimmed)
        {
            using var dim = new SolidBrush(Color.FromArgb(150, Theme.Background));
            g.FillRectangle(dim, 0, 0, Width, Height);
            TextRenderer.DrawText(g, "ausgeblendet", BadgeFont, new Rectangle(0, 0, Width, Height), Theme.Muted,
                TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    /// Gleitender Mittelwert: nimmt das Sekunden-Rauschen der Sensoren raus
    static float[] Smooth(float[] d, int window)
    {
        if (d.Length == 0 || window <= 1) return d;
        var r = new float[d.Length];
        double sum = 0;
        for (int i = 0; i < d.Length; i++)
        {
            sum += d[i];
            if (i >= window) sum -= d[i - window];
            r[i] = (float)(sum / Math.Min(i + 1, window));
        }
        return r;
    }

    /// Verdichten in Abschnitte, die fest an der Zeit hängen: Abschnitt = (Messung Nr.) / step.
    /// So bleibt die Kurve stabil und nur das Stück ganz rechts bewegt sich.
    static (float[] Values, float[] Pos) Bucket(float[] d, long total, int step)
    {
        if (step <= 1) return (d, Enumerable.Range(0, d.Length).Select(i => (float)i).ToArray());
        var vals = new List<float>();
        var pos = new List<float>();
        long first = total - d.Length;
        long cur = long.MinValue;
        float sum = 0, psum = 0;
        int n = 0;
        for (int i = 0; i < d.Length; i++)
        {
            long b = (first + i) / step;
            if (b != cur && n > 0)
            {
                vals.Add(sum / n);
                pos.Add(psum / n);
                sum = psum = 0;
                n = 0;
            }
            cur = b;
            sum += d[i];
            psum += i;
            n++;
        }
        if (n > 0)
        {
            vals.Add(sum / n);
            pos.Add(d.Length - 1);   // letzter Punkt immer ganz rechts ("jetzt")
        }
        return (vals.ToArray(), pos.ToArray());
    }

    float? _lo, _hi;   // Skala mit Trägheit

    /// Wert für die große Zahl: Mittel der letzten 3 Sekunden (flackert nicht)
    float? Display() => _hist.Mean(Sensor, 3) ?? Sensor.Value;

    void DrawGraph(Graphics g, Rectangle gr, Color col, float k)
    {
        var (raw, total) = _hist.GetWithTotal(Sensor);
        if (raw.Length < 2 || gr.Width < 20 || gr.Height < 20) return;

        int step = Math.Max(1, (int)Math.Ceiling(HistoryStore.MaxPoints / (gr.Width / Math.Max(2f, 3 * k))));
        var (data, pos) = Bucket(Smooth(raw, 5), total, step);

        // ----- Skala: in 10er-Stufen, ändert sich nur, wenn Werte herauslaufen oder viel Platz frei ist -----
        float lo, hi;
        string type = Sensor.SensorType.ToString();
        if (type is "Load" or "Control" or "Level" or "Humidity") { lo = 0; hi = 100; }
        else
        {
            float dMin = data.Min(), dMax = data.Max();
            float needLo, needHi;
            if (IsTemp)
            {
                needLo = (float)Math.Floor((dMin - 3) / 10f) * 10f;
                needHi = (float)Math.Ceiling((dMax + 3) / 10f) * 10f;
                if (needLo < 0 && dMin >= 0) needLo = 0;
                if (needHi - needLo < 20) needHi = needLo + 20;
            }
            else
            {
                float pad = Math.Max((dMax - dMin) * 0.2f, Math.Abs(dMax) * 0.03f + 0.001f);
                needLo = dMin - pad; needHi = dMax + pad;
                if (needLo < 0 && dMin >= 0) needLo = 0;
            }
            bool outside = _lo is null || dMin < _lo || dMax > _hi;
            bool tooLoose = _lo is float l0 && _hi is float h0 && (h0 - l0) > (needHi - needLo) * 1.8f;
            if (outside || tooLoose) { _lo = needLo; _hi = needHi; }
            lo = _lo!.Value; hi = _hi!.Value;
        }

        // ----- Hilfslinien -----
        using (var gridPen = new Pen(Color.FromArgb(70, Theme.Grid)) { DashStyle = DashStyle.Dot })
        {
            g.DrawLine(gridPen, gr.Left, gr.Top, gr.Right, gr.Top);
            g.DrawLine(gridPen, gr.Left, gr.Top + gr.Height / 2f, gr.Right, gr.Top + gr.Height / 2f);
        }
        using (var basePen = new Pen(Theme.Grid))
            g.DrawLine(basePen, gr.Left, gr.Bottom, gr.Right, gr.Bottom);
        // Zeitraum der Kurve (oben rechts), damit klar ist, wie weit sie zurückreicht
        TextRenderer.DrawText(g, $"−{HistoryStore.WindowText(UiState.Instance.TileMinutes)}", TinyFont,
            new Rectangle(gr.Right - (int)(62 * k), gr.Top + (int)(2 * k), (int)(60 * k), (int)(13 * k)), Theme.Muted,
            TextFormatFlags.NoPrefix | TextFormatFlags.Right | TextFormatFlags.Top | TextFormatFlags.NoPadding);

        float dx = gr.Width / (float)(HistoryStore.MaxPoints - 1);

        // ----- Auslastung: ruhige Fläche im Hintergrund (0–100 % der Höhe) -----
        var (loadRaw, loadTotal) = _hist.GetWithTotal(Load);
        if (loadRaw.Length >= 2)
        {
            var (ld, lpos) = Bucket(Smooth(loadRaw, 8), loadTotal, step);
            var lp = new List<PointF>(ld.Length + 2);
            for (int i = 0; i < ld.Length; i++)
                lp.Add(new PointF(gr.Right - (loadRaw.Length - 1 - lpos[i]) * dx,
                                  gr.Bottom - Math.Clamp(ld[i], 0, 100) / 100f * gr.Height));
            if (lp.Count >= 2)
            {
                using var path = new GraphicsPath();
                path.AddLines(lp.ToArray());
                path.AddLine(lp[^1].X, lp[^1].Y, lp[^1].X, gr.Bottom);
                path.AddLine(lp[^1].X, gr.Bottom, lp[0].X, gr.Bottom);
                path.CloseFigure();
                using (var lf = new SolidBrush(Color.FromArgb(34, Theme.Accent))) g.FillPath(lf, path);
                using var edge = new Pen(Color.FromArgb(80, Theme.Accent), 1f * k) { LineJoin = LineJoin.Round };
                g.DrawLines(edge, lp.ToArray());
            }
        }

        // ----- Wert als Linie davor -----
        var pts = new PointF[data.Length];
        for (int i = 0; i < data.Length; i++)
            pts[i] = new PointF(gr.Right - (raw.Length - 1 - pos[i]) * dx,
                                gr.Bottom - Math.Clamp((data[i] - lo) / (hi - lo), 0, 1) * gr.Height);

        if (pts.Length >= 2)
        {
            using var line = new GraphicsPath();
            line.AddCurve(pts, 0.35f);
            using (var fillPath = (GraphicsPath)line.Clone())
            {
                fillPath.AddLine(pts[^1].X, pts[^1].Y, pts[^1].X, gr.Bottom);
                fillPath.AddLine(pts[^1].X, gr.Bottom, pts[0].X, gr.Bottom);
                fillPath.CloseFigure();
                using var fill = new LinearGradientBrush(new Rectangle(gr.X, gr.Y - 1, gr.Width, gr.Height + 2),
                    Color.FromArgb(55, col), Color.FromArgb(0, col), LinearGradientMode.Vertical);
                g.FillPath(fill, fillPath);
            }
            using var pen = new Pen(col, 2f * k) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawPath(pen, line);
        }
        var p = pts[^1];
        using (var dot = new SolidBrush(col))
            g.FillEllipse(dot, p.X - 3.5f * k, p.Y - 3.5f * k, 7f * k, 7f * k);

        // ----- Skala-Werte, klein in der Ecke -----
        if (IsTemp)
        {
            var f = TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, $"{hi:0}°", TinyFont, new Point(gr.Left + 2, gr.Top + 2), Theme.Muted, f);
            TextRenderer.DrawText(g, $"{lo:0}°", TinyFont, new Point(gr.Left + 2, gr.Bottom - (int)(14 * k)), Theme.Muted, f);
        }
    }
}

// ===========================================================================
// Lüfter-Kachel: alle Lüfter/Pumpen mit Drehzahl, Leistung und kleinem Verlauf
// ===========================================================================
sealed class FansTile : Control, IGridTile
{
    Font TitleM => Dpi.F("Segoe UI Semibold", 10.5f, this);
    Font SubFont => Dpi.F("Segoe UI", 8.5f, this);
    Font NameFont => Dpi.F("Segoe UI", 9f, this);
    Font RpmFont => Dpi.F("Segoe UI Semibold", 10f, this);
    Font ValueS => Dpi.F("Segoe UI Semibold", 20f, this);
    static readonly Color Accent = Color.FromArgb(56, 189, 248);

    readonly HistoryStore _hist;
    readonly FanController _ctl;
    bool _hover;

    public TileSize TileSize { get; }
    public event Action? Opened;

    public FansTile(HistoryStore hist, FanController ctl, TileSize size)
    {
        _hist = hist;
        _ctl = ctl;
        TileSize = size;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
        Cursor = Cursors.Hand;
    }

    float K => Dpi.K(this);
    int S(float px) => (int)(px * K);

    /// Eine Zeile je Lüfter; so viele halbe Kachelhöhen, wie dafür nötig sind
    public (int Cols, int Rows) Span(int maxCols)
    {
        if (TileSize == TileSize.Small) return (1, 1);
        bool wide = TileSize == TileSize.Large && maxCols > 1;
        int need = 54 + _ctl.Channels.Count * (wide ? 29 : 38) + 8;
        return (wide ? 2 : 1, Math.Max(2, (need + 12 + 119) / 120));
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left) Opened?.Invoke();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = K;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Theme.Background);

        TileArt.Card(g, this, _hover, Accent, k);

        const TextFormatFlags L = TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
        const TextFormatFlags R = TextFormatFlags.NoPrefix | TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        var chans = _ctl.Channels;
        int x = S(16), w = Width - S(32);
        string profile = Profiles.Get(_ctl.Profile).Title;
        int pw = Math.Min(w / 2, Ui.TextWidth(g, profile, SubFont) + S(4));
        TileArt.Dot(g, Accent, x, S(18), k);
        TextRenderer.DrawText(g, "Lüfter & Pumpen", TitleM, new Rectangle(x + S(14), S(10), w - S(18) - pw, S(22)), Theme.Text, L);
        TextRenderer.DrawText(g, profile, SubFont, new Rectangle(x + w - pw, S(11), pw, S(20)), Theme.Muted, R);

        if (TileSize == TileSize.Small)
        {
            var fans = chans.Where(c => c.Kind == FanKind.Fan && c.Rpm?.Value is float).ToList();
            string big = fans.Count > 0 ? $"Ø {fans.Average(c => c.Rpm!.Value ?? 0):N0}" : "–";
            TextRenderer.DrawText(g, big, ValueS, new Rectangle(x, S(36), w, S(44)), Theme.Text, L);
            TextRenderer.DrawText(g, "U/min", SubFont, new Rectangle(x + w - S(60), S(52), S(60), S(18)), Theme.Muted, R);
            return;
        }

        bool wide = Width >= S(480);
        int y = S(44), rowH = Math.Clamp((Height - S(54)) / Math.Max(1, chans.Count), wide ? S(26) : S(36), wide ? S(36) : S(48));
        foreach (var ch in chans)
        {
            float? rpm = ch.Rpm?.Value;
            float pct = ch.Output >= 0 ? ch.Output : (ch.Readback ?? 0);
            string name = ch.DisplayName + (ch.Kind == FanKind.Pump && !ch.DisplayName.Contains("Pumpe", StringComparison.OrdinalIgnoreCase) ? "  ·  Pumpe" : "");
            string speed = rpm is float r ? $"{r:N0} U/min" : "–";
            if (wide)
            {
                int nameW = (int)(w * 0.28f), sparkW = (int)(w * 0.2f), rpmW = S(96), pctW = S(44);
                int barX = x + nameW + S(10), barW = w - nameW - sparkW - rpmW - pctW - S(34);
                TextRenderer.DrawText(g, name, NameFont, new Rectangle(x, y, nameW, rowH), Theme.Text, L);
                TileArt.Bar(g, new Rectangle(barX, y + rowH / 2 - S(4), barW, S(7)), pct, Accent);
                TextRenderer.DrawText(g, $"{pct:0} %", SubFont, new Rectangle(barX + barW + S(2), y, pctW, rowH), Theme.Muted, R);
                DrawSpark(g, new Rectangle(x + w - rpmW - sparkW, y + S(5), sparkW, rowH - S(11)), ch.Rpm, k);
                TextRenderer.DrawText(g, speed, RpmFont, new Rectangle(x + w - rpmW, y, rpmW, rowH), Theme.Text, R);
            }
            else
            {
                TextRenderer.DrawText(g, name, NameFont, new Rectangle(x, y, w - S(92), S(18)), Theme.Text, L);
                TextRenderer.DrawText(g, speed, RpmFont, new Rectangle(x + w - S(90), y, S(90), S(18)), Theme.Text, R);
                int barW = (int)(w * 0.32f);
                TileArt.Bar(g, new Rectangle(x, y + S(23), barW, S(6)), pct, Accent);
                TextRenderer.DrawText(g, $"{pct:0} %", SubFont, new Rectangle(x + barW + S(8), y + S(18), S(40), S(16)), Theme.Muted, L);
                DrawSpark(g, new Rectangle(x + barW + S(54), y + S(19), w - barW - S(54), S(14)), ch.Rpm, k);
            }
            y += rowH;
        }
    }

    void DrawSpark(Graphics g, Rectangle r, ISensor? sensor, float k)
    {
        var d = _hist.Get(sensor);
        if (d.Length < 2 || r.Width < 20) return;
        // auf ~1 Punkt je 3 px verdichten
        int step = Math.Max(1, (int)Math.Ceiling(HistoryStore.MaxPoints / (r.Width / 3f)));
        var vals = new List<float>();
        for (int i = d.Length % step; i < d.Length; i += step)
        {
            int end = Math.Min(d.Length, i + step);
            float sum = 0;
            for (int j = i; j < end; j++) sum += d[j];
            vals.Add(sum / (end - i));
        }
        if (vals.Count < 2) return;
        float max = Math.Max(vals.Max() * 1.1f, 100);
        float dx = r.Width / (float)(HistoryStore.MaxPoints / step - 1);
        var pts = new PointF[vals.Count];
        for (int i = 0; i < vals.Count; i++)
            pts[i] = new PointF(r.Right - (vals.Count - 1 - i) * dx, r.Bottom - vals[i] / max * r.Height);
        var poly = new List<PointF>(pts) { new(pts[^1].X, r.Bottom), new(pts[0].X, r.Bottom) };
        using (var f = new SolidBrush(Color.FromArgb(40, Accent))) g.FillPolygon(f, poly.ToArray());
        using var pen = new Pen(Accent, 1.4f * k) { LineJoin = LineJoin.Round };
        g.DrawLines(pen, pts);
    }
}

/// Gemeinsames Aussehen der Kacheln
static class TileArt
{
    public static void Card(Graphics g, Control c, bool hover, Color accent, float k)
    {
        using var path = Gfx.RoundRect(new Rectangle(0, 0, c.Width - 1, c.Height - 1), (int)(12 * k));
        using var bg = new SolidBrush(hover ? FlatBtn.Blend(Theme.Card, Theme.CardHero, 0.6f) : Theme.Card);
        g.FillPath(bg, path);
        using var border = new Pen(hover ? FlatBtn.Blend(Theme.Border, accent, 0.5f) : Theme.Border);
        g.DrawPath(border, path);
    }

    public static void Dot(Graphics g, Color c, int x, int y, float k)
    {
        using var b = new SolidBrush(c);
        g.FillEllipse(b, x, y, 8 * k, 8 * k);
    }

    public static void Bar(Graphics g, Rectangle r, float pct, Color col)
    {
        using (var p = Gfx.RoundRect(r, r.Height / 2)) using (var b = new SolidBrush(Theme.Grid)) g.FillPath(b, p);
        int w = (int)(r.Width * Math.Clamp(pct, 0, 100) / 100f);
        if (w < r.Height) return;
        using (var p = Gfx.RoundRect(new Rectangle(r.X, r.Y, w, r.Height), r.Height / 2)) using (var b = new SolidBrush(col)) g.FillPath(b, p);
    }

    /// Temperatur-Leiste mit den vier Bereichen kühl / normal / warm / heiß und einer Marke beim aktuellen Wert
    public static void Scale(Graphics g, Rectangle r, float t, string key, float k)
    {
        var s = TempScales.Get(key);
        float span = Math.Max(10, s.Hot - s.Normal), lo = Math.Max(0, s.Normal - span * 0.9f), hi = s.Hot + span * 0.4f;
        float X(float v) => r.X + Math.Clamp((v - lo) / (hi - lo), 0, 1) * r.Width;
        var stops = new[] { lo, s.Normal, s.Warm, s.Hot, hi };
        int level = TempScales.Level(t, key);
        float gap = 1.5f * k;
        for (int i = 0; i < 4; i++)
        {
            float a = X(stops[i]) + (i > 0 ? gap : 0), b = X(stops[i + 1]) - (i < 3 ? gap : 0);
            if (b - a < 2) continue;
            using var br = new SolidBrush(Color.FromArgb(i == level ? 190 : 75, TempScales.Color(i)));
            using var p = Gfx.RoundRect(new Rectangle((int)a, r.Y, (int)(b - a), r.Height), r.Height / 2);
            g.FillPath(br, p);
        }
        float x = Math.Clamp(X(t), r.X + 2 * k, r.Right - 2 * k);
        using var mark = new SolidBrush(Theme.Text);
        using var mp = Gfx.RoundRect(new Rectangle((int)(x - 2 * k), (int)(r.Y - 4 * k), (int)(4 * k), (int)(r.Height + 8 * k)), (int)(2 * k));
        g.FillPath(mark, mp);
    }
}

static class PageBar
{
    public static Button Button(string text, float k, int width = 180) => new FlatBtn
    {
        Text = text,
        Width = (int)(width * k),
        BackColor = Theme.CardHero,
    };
}

// ===========================================================================
// Übersicht: frei zusammenstellbare Kacheln
// ===========================================================================
sealed class DashboardView : PagePanel
{
    readonly IComputer _computer;
    readonly HistoryStore _hist;
    readonly Action<IHardware> _open;
    readonly Func<Control?> _banner;
    readonly List<Control> _tiles = new();
    readonly List<SensorTable> _tables = new();

    float K => Dpi.K(this);
    int S(float px) => (int)(px * K);

    /// Klick auf die Lüfter-Kachel: zum Reiter "Lüfter" wechseln
    public Action? OpenFans { get; set; }

    public DashboardView(IComputer computer, HistoryStore hist, Action<IHardware> open, Func<Control?> banner)
    {
        _computer = computer;
        _hist = hist;
        _open = open;
        _banner = banner;

        var ui = UiState.Instance;
        if (!ui.TilesInitialized)
        {
            ui.Tiles = Hw.DefaultTiles(computer);
            ui.TilesInitialized = true;
            ui.FansTileOffered = true;
            ui.Save();
        }
        else if (!ui.FansTileOffered)
        {
            // Bestehende Übersicht: Lüfter-Kachel einmalig dazulegen
            if (FanController.Current is { Channels.Count: > 0 } && !ui.Tiles.Any(t => t.Kind == "fans"))
                ui.Tiles.Insert(Math.Min(3, ui.Tiles.Count), new TileConfig { Kind = "fans", Id = "fans", Size = TileSize.Medium });
            ui.FansTileOffered = true;
            ui.Save();
        }
        Rebuild();
    }

    public override void BuildHead(PageHead head)
    {
        head.Subtitle = "Kachel anklicken: Details  ·  Rechtsklick: Größe, Position, entfernen";
        var window = PageBar.Button($"Verlauf: {HistoryStore.WindowText(UiState.Instance.TileMinutes)} ▾", K, 130);
        window.Click += (_, _) =>
        {
            var m = new ContextMenuStrip();
            foreach (int min in HistoryStore.WindowChoices)
            {
                int mm = min;
                var it = new ToolStripMenuItem($"Letzte {HistoryStore.WindowText(min)}") { Checked = UiState.Instance.TileMinutes == min };
                it.Click += (_, _) =>
                {
                    UiState.Instance.TileMinutes = mm; UiState.Instance.Save();
                    window.Text = $"Verlauf: {HistoryStore.WindowText(mm)} ▾";
                    foreach (var t in _tiles) t.Invalidate();
                };
                m.Items.Add(it);
            }
            m.Closed += (_, _) => BeginInvoke(m.Dispose);
            m.Show(window, new Point(0, window.Height));
        };
        head.AddRight(window);
        var customize = PageBar.Button("Übersicht anpassen …", K, 160);
        customize.Click += (_, _) => Customize();
        head.AddRight(customize);
    }

    public void Rebuild() => Refill(Build);

    void Build()
    {
        _tiles.Clear();
        _tables.Clear();

        if (_banner() is Control b) AddFull(b);

        var tiles = UiState.Instance.Tiles;
        foreach (var cfg in tiles.ToList())
        {
            var tile = CreateTile(cfg);
            if (tile == null) continue;
            tile.ContextMenuStrip = TileMenu(cfg, tile);
            _tiles.Add(tile);
            Controls.Add(tile);
        }

        if (_tiles.Count == 0)
        {
            var hint = new Label
            {
                Text = "Die Übersicht ist leer. Über „Übersicht anpassen …“ legst du fest, was hier angezeigt wird.",
                ForeColor = Theme.Muted,
                AutoSize = true,
                Font = new Font("Segoe UI", 10.5f),
                Margin = new Padding(S(10), S(16), 0, 0),
            };
            Controls.Add(hint);
        }

        // ----- Sensor-Bereiche der ausgewählten Bauteile -----
        var sections = UiState.Instance.DashboardSections;
        foreach (var hw in _computer.Hardware.OrderBy(h => MainForm.Order(h.HardwareType))
                                             .Where(h => sections.Contains(h.Identifier.ToString())))
            AddSensorSection(hw);
    }

    void AddSensorSection(IHardware hw)
    {
        string cat = Hw.Category(hw);
        var accent = Theme.ForCategory(cat);
        string hid = hw.Identifier.ToString();
        var all = MainForm.AllSensors(hw)
            .Where(s => s.Value.HasValue && !Hw.IsEmptyFanPort(s) && !UiState.Instance.IsHidden(s.Identifier.ToString()))
            .ToList();
        if (all.Count == 0) return;

        var header = new CollapsibleHeader($"{cat}  ·  {hw.Name}", $"{all.Count} Werte", accent, "dash|" + hid, defaultExpanded: true)
        {
            Height = S(42),
            Margin = new Padding(S(6), S(14), S(6), S(4)),
        };
        var hm = new ContextMenuStrip();
        hm.Items.Add("Detailseite öffnen", null, (_, _) => BeginInvoke(() => _open(hw)));
        hm.Items.Add("Aus der Übersicht entfernen", null, (_, _) => Change(() => UiState.Instance.DashboardSections.Remove(hid)));
        header.ContextMenuStrip = hm;
        AddFull(header);

        // Temperatur-Graphen
        foreach (var s in all.Where(x => x is DeltaSensor || MainForm.IsUsefulTemp(x)))
        {
            string sub = s.Hardware.Name != hw.Name ? s.Hardware.Name : cat;
            var tile = new SensorTile(_hist, s, Hw.LoadFor(_computer, hw, s), s.Name, sub, accent, TileSize.Medium, component: false);
            var sensor = s;
            var m = new ContextMenuStrip();
            m.Items.Add("Ausblenden", null, (_, _) => Change(() => UiState.Instance.ToggleHidden(sensor.Identifier.ToString())));
            m.Items.Add("Als eigene Kachel anheften", null, (_, _) => BeginInvoke(() => AddSensorTile(sensor)));
            m.Items.Add("Min/Max zurücksetzen", null, (_, _) => { sensor.ResetMin(); sensor.ResetMax(); });
            tile.ContextMenuStrip = m;
            _tiles.Add(tile);
            Controls.Add(tile);
            header.AddContent(tile);
        }

        // Alle Werte
        var table = new SensorTable(hw, all, accent) { IsHidden = s => UiState.Instance.IsHidden(s.Identifier.ToString()) };
        table.HideToggled += s => Change(() => UiState.Instance.ToggleHidden(s.Identifier.ToString()));
        table.Pinned += s => AddSensorTile(s);
        _tables.Add(table);
        AddFull(table);
        header.AddContent(table);

        header.ApplyVisibility(true);
    }

    Control? CreateTile(TileConfig cfg)
    {
        if (cfg.Kind == "fans")
        {
            if (FanController.Current is not { } fc || fc.Channels.Count == 0) return null;
            var ft = new FansTile(_hist, fc, cfg.Size);
            ft.Opened += () => OpenFans?.Invoke();
            return ft;
        }
        if (cfg.Kind == "hw")
        {
            var hw = Hw.Find(_computer, cfg.Id);
            if (hw == null || Hw.Main(hw) is not ISensor main) return null;
            string cat = Hw.Category(hw);
            var t = new SensorTile(_hist, main, Hw.LoadFor(_computer, hw, main), cat, hw.Name,
                Theme.ForCategory(cat), cfg.Size, component: true) { Clickable = true };
            t.Opened += () => _open(hw);
            return t;
        }
        else
        {
            var found = Hw.FindSensor(_computer, cfg.Id);
            if (found is null) return null;
            var (s, top) = found.Value;
            string cat = Hw.Category(top);
            var load = s.SensorType == SensorType.Temperature ? Hw.LoadFor(_computer, top, s) : null;
            var t = new SensorTile(_hist, s, load, Hw.SensorLabel(s), $"{cat} · {top.Name}",
                Theme.ForCategory(cat), cfg.Size, component: false) { Clickable = true };
            t.Opened += () => _open(top);
            return t;
        }
    }

    ContextMenuStrip TileMenu(TileConfig cfg, Control tile)
    {
        var m = new ContextMenuStrip();
        var size = new ToolStripMenuItem("Größe");
        foreach (var sz in new[] { TileSize.Small, TileSize.Medium, TileSize.Large })
        {
            var item = new ToolStripMenuItem(TileSizes.Name(sz)) { Checked = cfg.Size == sz };
            item.Click += (_, _) => Change(() => cfg.Size = sz);
            size.DropDownItems.Add(item);
        }
        m.Items.Add(size);
        m.Items.Add("Nach vorne", null, (_, _) => Change(() => Move(cfg, -1)));
        m.Items.Add("Nach hinten", null, (_, _) => Change(() => Move(cfg, +1)));
        m.Items.Add("Aus der Übersicht entfernen", null, (_, _) => Change(() => UiState.Instance.Tiles.Remove(cfg)));
        m.Items.Add(new ToolStripSeparator());
        if (cfg.Kind == "hw")
        {
            var secs = UiState.Instance.DashboardSections;
            var show = new ToolStripMenuItem("Sensoren in der Übersicht anzeigen") { Checked = secs.Contains(cfg.Id) };
            show.Click += (_, _) => Change(() => { if (!secs.Remove(cfg.Id)) secs.Add(cfg.Id); });
            m.Items.Add(show);
        }
        m.Items.Add(cfg.Kind == "fans" ? "Lüfter-Reiter öffnen" : "Detailseite öffnen", null, (_, _) => tile.BeginInvoke(() =>
        {
            if (cfg.Kind == "fans") OpenFans?.Invoke();
            else if (cfg.Kind == "hw" && Hw.Find(_computer, cfg.Id) is IHardware h) _open(h);
            else if (Hw.FindSensor(_computer, cfg.Id) is { } f) _open(f.Top);
        }));
        m.Items.Add("Übersicht anpassen …", null, (_, _) => BeginInvoke(Customize));
        return m;
    }

    static void Move(TileConfig cfg, int dir)
    {
        var list = UiState.Instance.Tiles;
        int i = list.IndexOf(cfg), j = i + dir;
        if (i < 0 || j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
    }

    void Change(Action a)
    {
        a();
        UiState.Instance.Save();
        BeginInvoke(Rebuild);   // erst nach dem Schließen des Menüs neu aufbauen
    }

    void Customize()
    {
        using var dlg = new CustomizeDialog(_computer);
        if (dlg.ShowDialog(FindForm()) == DialogResult.OK) Rebuild();
    }

    public void AddSensorTile(ISensor s)
    {
        var tiles = UiState.Instance.Tiles;
        string id = s.Identifier.ToString();
        if (!tiles.Any(t => t.Kind == "sensor" && t.Id == id))
            tiles.Add(new TileConfig { Kind = "sensor", Id = id, Size = TileSize.Small });
        UiState.Instance.Save();
        Rebuild();
    }

    public void RefreshValues()
    {
        foreach (var t in _tiles) if (t.Visible) t.Invalidate();
        foreach (var t in _tables) if (t.Visible) t.Invalidate();
    }
}

// ===========================================================================
// Detailseite eines Bauteils: nur dessen Graphen und Werte
// ===========================================================================
sealed class ComponentPage : PagePanel
{
    readonly IComputer _computer;
    readonly IHardware _hw;
    readonly HistoryStore _hist;
    readonly Action _back;
    readonly Action<ISensor> _pin;
    readonly List<SensorTile> _tiles = new();
    PageHead? _head;
    LinkLabel? _link;
    SensorTable? _table;
    bool _showHidden;

    float K => Dpi.K(this);
    int S(float px) => (int)(px * K);

    public IHardware Hardware => _hw;

    public ComponentPage(IComputer computer, IHardware hw, HistoryStore hist, Action back, Action<ISensor> pin)
    {
        _computer = computer;
        _hw = hw;
        _hist = hist;
        _back = back;
        _pin = pin;
        Refill(Build);
    }

    public override void BuildHead(PageHead head)
    {
        _head = head;
        head.Subtitle = _hw.Name;
        var back = PageBar.Button("←  Übersicht", K, 110);
        back.Click += (_, _) => _back();
        head.SetLeft(back);
        // Nur wenn etwas ausgeblendet ist: gut lesbarer Link zum Ein-/Ausblenden
        _link = new LinkLabel
        {
            LinkColor = Theme.Accent,
            ActiveLinkColor = Theme.Text,
            LinkBehavior = LinkBehavior.HoverUnderline,
            TextAlign = ContentAlignment.MiddleRight,
            Width = S(230),
            UseMnemonic = false,
        };
        _link.Click += (_, _) => { _showHidden = !_showHidden; BeginInvoke(() => Refill(Build)); };
        head.AddRight(_link);
        UpdateLink();
    }

    int _hiddenCount;
    void UpdateLink()
    {
        if (_link == null || _head == null) return;
        _link.Text = _showHidden ? "Ausgeblendete wieder verstecken" : $"{_hiddenCount} ausgeblendete einblenden";
        _head.ShowRight(_link, _hiddenCount > 0 || _showHidden);
    }

    static bool Hidden(ISensor s) => UiState.Instance.IsHidden(s.Identifier.ToString());

    void ToggleHidden(ISensor s)
    {
        UiState.Instance.ToggleHidden(s.Identifier.ToString());
        BeginInvoke(() => Refill(Build));
    }

    void Build()
    {
        _tiles.Clear();
        _table = null;

        string cat = Hw.Category(_hw);
        var accent = Theme.ForCategory(cat);
        var all = MainForm.AllSensors(_hw).Where(s => s.Value.HasValue && !Hw.IsEmptyFanPort(s)).ToList();
        _hiddenCount = all.Count(Hidden);
        UpdateLink();

        // ----- Temperatur-Graphen -----
        var temps = all.Where(x => x is DeltaSensor || MainForm.IsUsefulTemp(x)).Where(s => _showHidden || !Hidden(s)).ToList();
        if (temps.Count > 0)
        {
            AddFull(new SectionHeader("Temperaturen", accent) { Height = S(36), Margin = new Padding(S(6), S(8), S(6), S(2)) });
            foreach (var s in temps)
            {
                string sub = s.Hardware.Name != _hw.Name ? s.Hardware.Name : cat;
                var tile = new SensorTile(_hist, s, Hw.LoadFor(_computer, _hw, s), s.Name, sub, accent, TileSize.Medium, component: false)
                {
                    Dimmed = Hidden(s),
                };
                var sensor = s;
                var m = new ContextMenuStrip();
                m.Items.Add(Hidden(s) ? "Einblenden" : "Ausblenden", null, (_, _) => ToggleHidden(sensor));
                m.Items.Add("In der Übersicht anheften", null, (_, _) => _pin(sensor));
                m.Items.Add("Min/Max zurücksetzen", null, (_, _) => { sensor.ResetMin(); sensor.ResetMax(); });
                tile.ContextMenuStrip = m;
                _tiles.Add(tile);
                Controls.Add(tile);
            }
        }

        // ----- Alle Werte -----
        var rows = all.Where(s => _showHidden || !Hidden(s)).ToList();
        AddFull(new SectionHeader("Alle Werte", accent) { Height = S(36), Margin = new Padding(S(6), S(12), S(6), S(2)) });
        if (rows.Count > 0)
        {
            _table = new SensorTable(_hw, rows, accent) { IsHidden = Hidden };
            _table.HideToggled += ToggleHidden;
            _table.Pinned += s => _pin(s);
            AddFull(_table);
        }

    }

    public void RefreshValues()
    {
        foreach (var t in _tiles) t.Invalidate();
        _table?.Invalidate();
    }
}

// ===========================================================================
// Dialog "Übersicht anpassen": links alles zum Anhaken, rechts Reihenfolge & Größe
// ===========================================================================
sealed class CustomizeDialog : Form
{
    readonly IComputer _computer;
    readonly List<TileConfig> _tiles;
    readonly TreeView _tree;
    readonly ListBox _list;
    readonly ComboBox _size;
    readonly CheckedListBox _sections;
    readonly List<string> _sectionIds = new();
    bool _sync;

    public CustomizeDialog(IComputer computer)
    {
        _computer = computer;
        _tiles = UiState.Instance.Tiles.Select(t => new TileConfig { Kind = t.Kind, Id = t.Id, Size = t.Size }).ToList();

        float k = Dpi.K(this);
        int S(float px) => (int)(px * k);

        Text = "Übersicht anpassen";
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Header;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(S(900), S(684));
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        ShowInTaskbar = false;
        MinimizeBox = false;

        var leftTitle = new Label
        {
            Text = "Was soll in der Übersicht stehen?  (Bauteil = große Kachel mit Haupttemperatur, darunter einzelne Sensoren)",
            ForeColor = Theme.Muted, AutoSize = false,
            Bounds = new Rectangle(S(16), S(12), S(470), S(36)),
        };
        _tree = new TreeView
        {
            CheckBoxes = true,
            BackColor = Theme.Card,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.None,
            LineColor = Theme.Border,
            ShowLines = false,
            FullRowSelect = true,
            ItemHeight = S(24),
            Bounds = new Rectangle(S(16), S(52), S(470), S(570)),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left,
        };

        var rightTitle = new Label
        {
            Text = "Reihenfolge & Größe",
            ForeColor = Theme.Muted, AutoSize = false,
            Bounds = new Rectangle(S(504), S(12), S(380), S(36)),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        };
        _list = new ListBox
        {
            BackColor = Theme.Card,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.None,
            IntegralHeight = false,
            ItemHeight = S(22),
            Bounds = new Rectangle(S(504), S(52), S(380), S(300)),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
        };

        Button Btn(string t, int x, int y, int w)
        {
            var b = PageBar.Button(t, k, w);
            b.Location = new Point(x, y);
            b.Height = S(30);
            b.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            Controls.Add(b);
            return b;
        }

        int by = S(362);
        var up = Btn("▲  Nach vorne", S(504), by, 120);
        var down = Btn("▼  Nach hinten", S(630), by, 120);
        var remove = Btn("Entfernen", S(756), by, 128);
        var sizeLbl = new Label { Text = "Größe:", ForeColor = Theme.Muted, AutoSize = true, Location = new Point(S(504), by + S(46)), Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        _size = new DarkCombo
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Card,
            ForeColor = Theme.Text,
            Bounds = new Rectangle(S(560), by + S(42), S(120), S(26)),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
        };
        _size.Items.AddRange(new object[] { "Klein", "Mittel", "Groß" });
        var secLbl = new Label
        {
            Text = "Sensoren dieser Bauteile in der Übersicht zeigen (unter den Kacheln, aufklappbar):",
            ForeColor = Theme.Muted, AutoSize = false,
            Bounds = new Rectangle(S(504), S(452), S(380), S(36)),
        };
        _sections = new CheckedListBox
        {
            BackColor = Theme.Card,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.None,
            CheckOnClick = true,
            IntegralHeight = false,
            Bounds = new Rectangle(S(504), S(490), S(380), S(132)),
        };
        foreach (var hw in computer.Hardware.OrderBy(h => MainForm.Order(h.HardwareType)))
        {
            if (!MainForm.AllSensors(hw).Any(s => s.Value.HasValue)) continue;
            string id = hw.Identifier.ToString();
            _sectionIds.Add(id);
            _sections.Items.Add($"{Hw.Category(hw)} · {hw.Name}", UiState.Instance.DashboardSections.Contains(id));
        }
        Controls.Add(secLbl);
        Controls.Add(_sections);

        var reset = Btn("Standard wiederherstellen", S(16), S(638), 200);
        var ok = Btn("Übernehmen", S(668), S(638), 110);
        var cancel = Btn("Abbrechen", S(784), S(638), 100);
        reset.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        ok.Anchor = cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        ok.BackColor = Theme.Accent;
        ok.ForeColor = Theme.AccentInk;

        Controls.AddRange(new Control[] { leftTitle, _tree, rightTitle, _list, sizeLbl, _size });

        up.Click += (_, _) => MoveSelected(-1);
        down.Click += (_, _) => MoveSelected(+1);
        remove.Click += (_, _) =>
        {
            if (_list.SelectedIndex < 0) return;
            _tiles.RemoveAt(_list.SelectedIndex);
            RefreshAll();
        };
        _size.SelectedIndexChanged += (_, _) =>
        {
            if (_sync || _list.SelectedIndex < 0 || _size.SelectedIndex < 0) return;
            _tiles[_list.SelectedIndex].Size = (TileSize)_size.SelectedIndex;
            RefreshList(_list.SelectedIndex);
        };
        _list.SelectedIndexChanged += (_, _) =>
        {
            _sync = true;
            _size.SelectedIndex = _list.SelectedIndex >= 0 ? (int)_tiles[_list.SelectedIndex].Size : -1;
            _sync = false;
        };
        _tree.AfterCheck += (_, e) =>
        {
            if (_sync || e.Node?.Tag is not TileConfig tag) return;
            int idx = _tiles.FindIndex(t => t.Kind == tag.Kind && t.Id == tag.Id);
            if (e.Node.Checked && idx < 0) _tiles.Add(new TileConfig { Kind = tag.Kind, Id = tag.Id, Size = tag.Size });
            else if (!e.Node.Checked && idx >= 0) _tiles.RemoveAt(idx);
            RefreshList(_tiles.Count - 1);
        };
        reset.Click += (_, _) =>
        {
            _tiles.Clear();
            _tiles.AddRange(Hw.DefaultTiles(_computer));
            RefreshAll();
        };
        ok.Click += (_, _) =>
        {
            UiState.Instance.Tiles = _tiles;
            UiState.Instance.DashboardSections = _sections.CheckedIndices.Cast<int>().Select(i => _sectionIds[i]).ToList();
            UiState.Instance.TilesInitialized = true;
            UiState.Instance.Save();
            DialogResult = DialogResult.OK;
            Close();
        };
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        AcceptButton = ok;
        CancelButton = cancel;

        DarkMode.TitleBar(this);
        DarkMode.Use(_tree);
        DarkMode.Use(_list);
        DarkMode.Use(_sections);

        BuildTree();
        RefreshList(-1);
    }

    void BuildTree()
    {
        _sync = true;
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        if (FanController.Current is { Channels.Count: > 0 })
        {
            _tree.Nodes.Add(new TreeNode("Lüfter & Pumpen · Drehzahlen aller Lüfter")
            {
                Tag = new TileConfig { Kind = "fans", Id = "fans", Size = TileSize.Medium },
                Checked = _tiles.Any(t => t.Kind == "fans"),
            });
        }
        foreach (var hw in _computer.Hardware.OrderBy(h => MainForm.Order(h.HardwareType)))
        {
            var sensors = MainForm.AllSensors(hw).Where(s => s.Value.HasValue && !Hw.IsEmptyFanPort(s)).ToList();
            if (sensors.Count == 0) continue;
            string hid = hw.Identifier.ToString();
            var hn = new TreeNode($"{Hw.Category(hw)} · {hw.Name}")
            {
                Tag = new TileConfig { Kind = "hw", Id = hid, Size = TileSize.Medium },
                Checked = _tiles.Any(t => t.Kind == "hw" && t.Id == hid),
            };
            foreach (var s in sensors.OrderBy(s => SensorFormat.Rank(s.SensorType)).ThenBy(s => s.Index))
            {
                string sid = s.Identifier.ToString();
                hn.Nodes.Add(new TreeNode($"{SensorFormat.Label(s.SensorType)}:  {Hw.SensorLabel(s)}")
                {
                    Tag = new TileConfig { Kind = "sensor", Id = sid, Size = TileSize.Small },
                    Checked = _tiles.Any(t => t.Kind == "sensor" && t.Id == sid),
                });
            }
            _tree.Nodes.Add(hn);
        }
        _tree.EndUpdate();
        _sync = false;
    }

    string Describe(TileConfig t)
    {
        string name;
        if (t.Kind == "fans") name = "Lüfter & Pumpen";
        else if (t.Kind == "hw") name = Hw.Find(_computer, t.Id) is IHardware h ? $"{Hw.Category(h)} · {h.Name}" : "(nicht gefunden)";
        else name = Hw.FindSensor(_computer, t.Id) is { } f ? $"{Hw.SensorLabel(f.Sensor)}  ({Hw.Category(f.Top)})" : "(nicht gefunden)";
        return $"{TileSizes.Name(t.Size),-7}  {name}";
    }

    void RefreshList(int select)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var t in _tiles) _list.Items.Add(Describe(t));
        _list.EndUpdate();
        if (select >= 0 && select < _list.Items.Count) _list.SelectedIndex = select;
    }

    void RefreshAll()
    {
        BuildTree();
        RefreshList(-1);
    }

    void MoveSelected(int dir)
    {
        int i = _list.SelectedIndex, j = i + dir;
        if (i < 0 || j < 0 || j >= _tiles.Count) return;
        (_tiles[i], _tiles[j]) = (_tiles[j], _tiles[i]);
        RefreshList(j);
    }
}
