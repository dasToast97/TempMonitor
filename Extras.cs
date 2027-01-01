using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO.Compression;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace TempMonitor;

// ===========================================================================
// Fehler-Logbuch: %AppData%\TempMonitor\fehler.log
// ===========================================================================
static class ErrorLog
{
    public static readonly string FilePath = Path.Combine(
        AppPaths.Config, "fehler.log");

    static readonly object Lock = new();

    public static void Write(string context, Exception? ex = null)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                // nicht endlos wachsen lassen
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1_000_000)
                    File.Move(FilePath, FilePath + ".alt", overwrite: true);
                File.AppendAllText(FilePath,
                    $"[{DateTime.Now:dd.MM.yyyy HH:mm:ss}] v{Updater.CurrentVersion.ToString(3)} · {context}" +
                    (ex != null ? Environment.NewLine + ex : "") + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }
    }

    public static int Count()
    {
        try { return File.Exists(FilePath) ? File.ReadLines(FilePath).Count(l => l.StartsWith("[")) : 0; }
        catch { return 0; }
    }

    public static void Open()
    {
        try
        {
            if (!File.Exists(FilePath)) Write("Logbuch angelegt");
            Process.Start(new ProcessStartInfo(FilePath) { UseShellExecute = true });
        }
        catch { }
    }
}

// ===========================================================================
// Die wichtigsten Werte an einem Ort (Infobereich, Overlay, Warnungen)
// ===========================================================================
sealed class KeySensors
{
    public ISensor? Cpu, Gpu, Hotspot, Board, CpuLoad, GpuLoad;
    public List<(string Name, ISensor Sensor)> SsdLife { get; } = new();

    public static KeySensors From(IComputer c)
    {
        var k = new KeySensors();
        foreach (var hw in c.Hardware)
        {
            var temps = MainForm.AllSensors(hw).Where(MainForm.IsUsefulTemp).ToList();
            switch (hw.HardwareType)
            {
                case HardwareType.Cpu when k.Cpu == null:
                    if (temps.Count > 0) k.Cpu = MainForm.PickMain(hw, temps);
                    k.CpuLoad = MainForm.MainLoad(hw);
                    break;
                case HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel when k.Gpu == null:
                    if (temps.Count > 0) k.Gpu = MainForm.PickMain(hw, temps);
                    k.GpuLoad = MainForm.MainLoad(hw);
                    k.Hotspot = temps.FirstOrDefault(DeltaSensor.IsHotspot)
                                ?? temps.FirstOrDefault(t => t.Name.Contains("Junction", StringComparison.OrdinalIgnoreCase));
                    break;
                case HardwareType.Motherboard when k.Board == null:
                    if (temps.Count > 0) k.Board = MainForm.PickMain(hw, temps);
                    break;
                case HardwareType.Storage:
                    // Restlebensdauer (SATA) bzw. "Percentage Used" (NVMe)
                    var life = MainForm.AllSensors(hw).FirstOrDefault(s => s.SensorType == SensorType.Level
                        && (s.Name.Contains("Remaining Life", StringComparison.OrdinalIgnoreCase)
                            || s.Name.Contains("Percentage Used", StringComparison.OrdinalIgnoreCase)));
                    if (life != null) k.SsdLife.Add((hw.Name, life));
                    break;
            }
        }
        return k;
    }

    public float? Value(string source) => source switch
    {
        "GPU" => Gpu?.Value,
        "Hotspot" => Hotspot?.Value ?? Gpu?.Value,
        "Max" => Higher(Cpu?.Value, Gpu?.Value),
        _ => Cpu?.Value,
    };

    static float? Higher(float? a, float? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}

// ===========================================================================
// Berechneter Wert: ΔT Grafikkarte (Hot Spot − Kern) – zeigt, wie gut der Kühler die Wärme abnimmt
// ===========================================================================
sealed class DeltaSensor : ISensor
{
    static readonly Dictionary<string, DeltaSensor?> _cache = new();
    readonly ISensor _hot, _core;
    float? _min, _max;

    /// Heißester Punkt des Grafikchips (nicht der Grafikspeicher: „Memory Junction“ ist VRAM)
    public static bool IsHotspot(ISensor t) =>
        t.SensorType == SensorType.Temperature
        && !t.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase)
        && (t.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase)
            || t.Name.Contains("Hotspot", StringComparison.OrdinalIgnoreCase)
            || t.Name.Contains("Junction", StringComparison.OrdinalIgnoreCase));

    public static DeltaSensor? For(IHardware hw)
    {
        if (hw.HardwareType is not (HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel)) return null;
        string key = hw.Identifier.ToString();
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var d) && (d != null || hw.Sensors.Length == 0)) return d;
            var hot = hw.Sensors.FirstOrDefault(IsHotspot);
            var core = hw.Sensors.FirstOrDefault(t => t.SensorType == SensorType.Temperature
                && (t.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) || t.Name.Equals("Core", StringComparison.OrdinalIgnoreCase)
                    || t.Name.Equals("GPU Temperature", StringComparison.OrdinalIgnoreCase)));
            d = hot != null && core != null && hot != core ? new DeltaSensor(hw, hot, core) : null;
            _cache[key] = d;
            return d;
        }
    }

    DeltaSensor(IHardware hw, ISensor hot, ISensor core)
    {
        Hardware = hw; _hot = hot; _core = core;
        Identifier = new Identifier(hw.Identifier, "temperature", "delta-hotspot");
    }

    public float? Value
    {
        get
        {
            if (_hot.Value is not float h || _core.Value is not float c) return null;
            float v = h - c;
            if (_min is null || v < _min) _min = v;
            if (_max is null || v > _max) _max = v;
            return v;
        }
    }

    public string Name { get => "ΔT Hot Spot − Kern"; set { } }
    public IHardware Hardware { get; }
    public Identifier Identifier { get; }
    public SensorType SensorType => SensorType.Temperature;
    public float? Min => _min;
    public float? Max => _max;
    public int Index => 999;
    public bool IsDefaultHidden => false;
    public IControl Control => null!;
    public IReadOnlyList<IParameter> Parameters => Array.Empty<IParameter>();
    public IEnumerable<SensorValue> Values => Array.Empty<SensorValue>();
    public TimeSpan ValuesTimeWindow { get; set; }
    public void ResetMin() => _min = null;
    public void ResetMax() => _max = null;
    public void ClearValues() { }
    public void Accept(IVisitor visitor) { }
    public void Traverse(IVisitor visitor) { }
}

// ===========================================================================
// Warnungen als Windows-Benachrichtigung (mit Pause, damit nichts nervt)
// ===========================================================================
sealed class WarningMonitor
{
    readonly Dictionary<string, DateTime> _last = new();
    readonly Dictionary<FanChannel, int> _stopTicks = new();

    public void Check(KeySensors k, FanController? fans, NotifyIcon tray)
    {
        var s = AppSettings.Instance;
        if (!s.WarnEnabled) return;

        void Temp(string key, string name, ISensor? sensor, float limit)
        {
            if (sensor?.Value is float v && v >= limit)
                Notify(key, $"{name} ist heiß: {v:0} °C", $"Grenze: {limit:0} °C. Toast Temperatur beobachtet weiter.", tray);
        }
        Temp("cpu", "CPU", k.Cpu, s.WarnCpu);
        Temp("gpu", "Grafikkarte", k.Gpu, s.WarnGpu);
        Temp("hotspot", "GPU-Hot-Spot", k.Hotspot, s.WarnHotspot);
        Temp("board", "Mainboard", k.Board, s.WarnBoard);

        if (s.WarnFanStop && fans != null && fans.Profile != FanProfile.Bios)
        {
            foreach (var ch in fans.Channels)
            {
                bool stopped = ch.Output >= 40 && ch.Rpm?.Value is float r && r < 50;
                _stopTicks[ch] = stopped ? _stopTicks.GetValueOrDefault(ch) + 1 : 0;
                if (_stopTicks[ch] == 15)
                    Notify("stop|" + ch.Id, $"{ch.DisplayName} steht still",
                        $"Der Lüfter soll mit {ch.Output:0} % laufen, dreht aber nicht. Bitte prüfen.", tray);
            }
        }

        // Externe Geräte (z. B. XMG Oasis: Durchfluss gestört) – immer melden
        if (fans != null)
            foreach (var ch in fans.Channels)
                if (ch.Ext?.Alarm is string al)
                    Notify("ext|" + ch.Id, ch.DisplayName, al, tray);

        if (s.WarnSsd)
        {
            foreach (var (name, sensor) in k.SsdLife)
            {
                if (sensor.Value is not float v) continue;
                bool used = sensor.Name.Contains("Used", StringComparison.OrdinalIgnoreCase);
                float remaining = used ? 100 - v : v;
                if (remaining <= 10)
                    Notify("ssd|" + name, $"{name}: nur noch {remaining:0} % Lebensdauer",
                        "Die SSD nähert sich dem Ende ihrer Lebensdauer. Wichtige Daten sichern.", tray, hours: 24);
            }
        }
    }

    void Notify(string key, string title, string text, NotifyIcon tray, int hours = 0)
    {
        var pause = hours > 0 ? TimeSpan.FromHours(hours) : TimeSpan.FromMinutes(Math.Max(1, AppSettings.Instance.WarnCooldownMinutes));
        if (_last.TryGetValue(key, out var t) && DateTime.Now - t < pause) return;
        _last[key] = DateTime.Now;
        try { tray.ShowBalloonTip(8000, title, text, ToolTipIcon.Warning); } catch { }
        ErrorLog.Write("Warnung: " + title);
    }
}

// ===========================================================================
// Symbol im Infobereich mit Temperatur als Zahl
// ===========================================================================
static class TrayIconPainter
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

    static IntPtr _lastHandle;
    static string _lastText = "";

    public static Icon? Render(float? value, Icon fallback)
    {
        if (value is not float v) return null;
        string text = $"{v:0}";
        if (text == _lastText && _lastHandle != IntPtr.Zero) return null;   // unverändert

        int size = Math.Max(16, System.Windows.Forms.SystemInformation.SmallIconSize.Width);
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            var col = Theme.ForTemp(v, AppSettings.Instance.TrayTempSource switch { "CPU" => "cpu", "GPU" => "gpu", "Hotspot" => "hotspot", _ => "default" });
            using (var path = Gfx.RoundRect(new Rectangle(0, 0, size - 1, size - 1), size / 4))
            using (var b = new SolidBrush(Color.FromArgb(235, 20, 22, 28)))
                g.FillPath(b, path);
            using (var bar = new SolidBrush(col))
                g.FillRectangle(bar, 0, size - Math.Max(2, size / 8), size, Math.Max(2, size / 8));
            float fs = size * (text.Length >= 3 ? 0.42f : 0.58f);
            using var font = new Font("Segoe UI Semibold", fs, GraphicsUnit.Pixel);
            var sz = g.MeasureString(text, font);
            using var tb = new SolidBrush(col);
            g.DrawString(text, font, tb, (size - sz.Width) / 2f + 0.5f, (size - sz.Height) / 2f - size * 0.04f);
        }
        IntPtr h = bmp.GetHicon();
        var icon = Icon.FromHandle(h);
        if (_lastHandle != IntPtr.Zero) DestroyIcon(_lastHandle);
        _lastHandle = h;
        _lastText = text;
        return icon;
    }

    public static void Reset() { _lastText = ""; }
}

// ===========================================================================
// Overlay: kleines Fenster, immer obenauf, verschiebbar
// ===========================================================================
sealed class OverlayForm : Form
{
    Font LabelFont => Dpi.F("Segoe UI", 9f * OvScale, this);
    Font ValueFont => Dpi.F("Segoe UI Semibold", 11f * OvScale, this);
    static float OvScale => Math.Clamp(AppSettings.Instance.OverlayScale, 70, 200) / 100f;

    readonly Func<KeySensors?> _keys;
    readonly Func<FanController?> _fans;
    readonly Func<IComputer?> _computer;
    Point _dragStart;
    bool _dragging;

    /// Feste Einträge (immer verfügbar) – dazu kann jeder einzelne Sensor kommen ("s:" + Kennung)
    public static readonly (string Id, string Name)[] Builtin =
    {
        ("cpu", "CPU-Temperatur + Auslastung"), ("gpu", "GPU-Temperatur + Auslastung"), ("hotspot", "GPU-Hot-Spot"),
        ("board", "Mainboard-Temperatur"), ("fans", "Lüfter Ø (Mainboard)"), ("gpufan", "GPU-Lüfter"),
        ("pump", "Pumpe"), ("profile", "Lüfter-Profil"), ("time", "Uhrzeit"),
    };
    public static readonly List<string> Defaults = new() { "cpu", "gpu", "hotspot", "fans", "gpufan" };

    public OverlayForm(Func<KeySensors?> keys, Func<FanController?> fans, Func<IComputer?>? computer = null)
    {
        _keys = keys;
        _fans = fans;
        _computer = computer ?? (() => null);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Header;
        DoubleBuffered = true;
        float k = Dpi.K(this);
        Size = new Size((int)(210 * k), (int)(126 * k));
        Opacity = Math.Clamp(AppSettings.Instance.OverlayOpacity, 30, 100) / 100.0;

        var s = AppSettings.Instance;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Location = s.OverlayX >= 0 && s.OverlayY >= 0 && System.Windows.Forms.SystemInformation.VirtualScreen.Contains(new Point(s.OverlayX, s.OverlayY))
            ? new Point(s.OverlayX, s.OverlayY)
            : new Point(wa.Right - Width - 20, wa.Top + 20);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Werte auswählen …", null, (_, _) => OverlayPicker.Show(this, _computer()));
        var size = new ToolStripMenuItem("Größe");
        foreach (int pct in new[] { 80, 100, 125, 150, 200 })
        {
            int p = pct;
            var it = new ToolStripMenuItem($"{pct} %") { Checked = s.OverlayScale == pct };
            it.Click += (_, _) => { AppSettings.Instance.OverlayScale = p; AppSettings.Instance.Save(); Invalidate(); };
            size.DropDownItems.Add(it);
        }
        menu.Items.Add(size);
        menu.Items.Add("Overlay ausblenden", null, (_, _) =>
        {
            AppSettings.Instance.OverlayEnabled = false;
            AppSettings.Instance.Save();
            Close();
        });
        ContextMenuStrip = menu;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80;   // WS_EX_TOOLWINDOW: nicht in Alt+Tab
            return cp;
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { _dragging = true; _dragStart = e.Location; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging) Location = new Point(Location.X + e.X - _dragStart.X, Location.Y + e.Y - _dragStart.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_dragging) return;
        _dragging = false;
        AppSettings.Instance.OverlayX = Location.X;
        AppSettings.Instance.OverlayY = Location.Y;
        AppSettings.Instance.Save();
    }

    /// Kurze Beschriftung eines Sensors fürs Overlay (eigener Name, sonst Bauteil + Sensorname)
    public static string ShortLabel(ISensor s, IHardware top)
    {
        if (AppSettings.Instance.OverlayNames.TryGetValue("s:" + s.Identifier, out var n) && n.Length > 0) return n;
        string cat = top.HardwareType switch
        {
            HardwareType.Cpu => "CPU", HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel => "GPU",
            HardwareType.Motherboard or HardwareType.SuperIO => "Board", HardwareType.Memory => "RAM", HardwareType.Storage => "SSD",
            HardwareType.Network => "Netz", _ => "",
        };
        string name = Hw.SensorLabel(s);
        return cat.Length > 0 && !name.StartsWith(cat, StringComparison.OrdinalIgnoreCase) ? $"{cat} {name}" : name;
    }

    List<(string Label, string Value, Color Col)> Rows()
    {
        var rows = new List<(string, string, Color)>();
        var keys = _keys();
        var fc = _fans();
        var items = AppSettings.Instance.OverlayItems is { Count: > 0 } l ? l : Defaults;
        foreach (var id in items)
        {
            switch (id)
            {
                case "cpu": Temp("CPU", keys?.Cpu, keys?.CpuLoad); break;
                case "gpu": Temp("GPU", keys?.Gpu, keys?.GpuLoad); break;
                case "hotspot": Temp("Hot Spot", keys?.Hotspot, null); break;
                case "board": Temp("Board", keys?.Board, null); break;
                case "fans":
                    var rpms = fc?.Channels.Where(c => c.Kind == FanKind.Fan && !c.IsGpu && c.Rpm?.Value is float).Select(c => c.Rpm!.Value ?? 0).ToList();
                    if (rpms is { Count: > 0 }) rows.Add(("Lüfter Ø", $"{rpms.Average():N0} U/min", Theme.Text));
                    break;
                case "gpufan":
                    if (fc?.Channels.FirstOrDefault(c => c.IsGpu)?.Rpm?.Value is float gf) rows.Add(("GPU-Lüfter", $"{gf:N0} U/min", Theme.Text));
                    break;
                case "pump":
                    if (fc?.Channels.FirstOrDefault(c => c.Kind == FanKind.Pump)?.Rpm?.Value is float pr) rows.Add(("Pumpe", $"{pr:N0} U/min", pr < 300 ? Theme.Hot : Theme.Text));
                    break;
                case "profile":
                    if (fc != null) rows.Add(("Profil", Profiles.Get(fc.Profile).Title, Theme.Text));
                    break;
                case "time": rows.Add(("Uhrzeit", DateTime.Now.ToString("HH:mm"), Theme.Text)); break;
                default:
                    if (id.StartsWith("s:") && _computer() is IComputer comp && Hw.FindSensor(comp, id[2..]) is { } f && f.Sensor.Value is float v)
                    {
                        var col = f.Sensor.SensorType == SensorType.Temperature ? Theme.ForTemp(v, f.Sensor) : Theme.Text;
                        string val = f.Sensor.SensorType == SensorType.Temperature ? $"{v:0}°" : SensorFormat.Value(f.Sensor.SensorType, v);
                        rows.Add((ShortLabel(f.Sensor, f.Top), val, col));
                    }
                    break;
            }
        }
        return rows;

        void Temp(string label, ISensor? t, ISensor? load)
        {
            if (t?.Value is not float v) return;
            string val = $"{v:0}°" + (load?.Value is float ld ? $"  ·  {ld:0} %" : "");
            rows.Add((label, val, Theme.ForTemp(v, t)));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = Dpi.K(this) * OvScale;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Theme.Header);
        using (var border = new Pen(Theme.Border)) g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        var rows = Rows();
        if (rows.Count == 0) rows.Add(("Overlay", "Rechtsklick → Werte auswählen", Theme.Muted));
        int labelW = rows.Max(r => TextRenderer.MeasureText(r.Label, LabelFont).Width);
        int valueW = rows.Max(r => TextRenderer.MeasureText(r.Value, ValueFont).Width);
        int pad = (int)(10 * k), gap = (int)(14 * k), rh = (int)(22 * k);
        int y = (int)(8 * k);
        foreach (var (label, value, col) in rows)
        {
            TextRenderer.DrawText(g, label, LabelFont, new Rectangle(pad, y, labelW + 2, rh), Theme.Muted,
                TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, value, ValueFont, new Rectangle(pad + labelW + gap, y, valueW + 2, rh), col,
                TextFormatFlags.NoPrefix | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            y += rh;
        }
        int wantH = y + (int)(6 * k), wantW = pad * 2 + labelW + gap + valueW + 4;
        if (Math.Abs(Height - wantH) > 2 || Math.Abs(Width - wantW) > 2)
        {
            // rechte Kante festhalten, wenn das Overlay rechts am Bildschirm sitzt
            var wa = Screen.FromControl(this).WorkingArea;
            bool rightAligned = Right >= wa.Right - 60;
            int right = Right;
            Size = new Size(wantW, wantH);
            if (rightAligned) Left = right - Width;
        }
    }
}

/// Auswahl der Overlay-Werte: feste Einträge + jeder Sensor, Reihenfolge per ▲ ▼, eigener Name per Doppelklick
static class OverlayPicker
{
    public static void Show(IWin32Window? owner, IComputer? computer)
    {
        var s = AppSettings.Instance;
        float k = owner is Control oc ? Dpi.K(oc) : 1f;
        int S(float px) => (int)(px * k);
        using var f = new Form
        {
            Text = "Overlay – Werte auswählen", StartPosition = FormStartPosition.CenterScreen, BackColor = Theme.Background, ForeColor = Theme.Text,
            Size = new Size(S(560), S(620)), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, Font = new Font("Segoe UI", 9f),
        };
        DarkMode.TitleBar(f);
        var hint = new Label
        {
            Text = "Haken = wird angezeigt. Reihenfolge mit ▲ ▼. Doppelklick auf einen Sensor = eigenen Namen vergeben.",
            Dock = DockStyle.Top, Height = S(40), ForeColor = Theme.Muted, Padding = new Padding(S(8), S(6), S(8), 0),
        };
        var list = new CheckedListBox { Dock = DockStyle.Fill, BackColor = Theme.Card, ForeColor = Theme.Text, BorderStyle = BorderStyle.None, CheckOnClick = true, IntegralHeight = false };
        DarkMode.Use(list);

        // Einträge: zuerst die gewählten in ihrer Reihenfolge, dann alle übrigen
        var all = new List<(string Id, string Text)>();
        foreach (var (id, name) in OverlayForm.Builtin) all.Add((id, name));
        if (computer != null)
            foreach (var hw in computer.Hardware.OrderBy(h => MainForm.Order(h.HardwareType)))
                foreach (var sen in MainForm.AllSensors(hw).Where(x => x.Value.HasValue && x.SensorType is SensorType.Temperature or SensorType.Load
                             or SensorType.Fan or SensorType.Power or SensorType.Clock or SensorType.Control or SensorType.Voltage or SensorType.Throughput
                             or SensorType.Data or SensorType.SmallData or SensorType.Flow or SensorType.Level))
                {
                    if (Hw.IsEmptyFanPort(sen)) continue;
                    string own = s.OverlayNames.TryGetValue("s:" + sen.Identifier, out var on) ? $"  „{on}“" : "";
                    all.Add(("s:" + sen.Identifier, $"{hw.Name} · {Hw.SensorLabel(sen)} ({SensorFormat.Label(sen.SensorType)}){own}"));
                }
        var chosen = s.OverlayItems is { Count: > 0 } l ? l.ToList() : OverlayForm.Defaults.ToList();
        var ordered = chosen.Select(id => all.FirstOrDefault(a => a.Id == id)).Where(a => a.Id != null).ToList();
        ordered.AddRange(all.Where(a => !chosen.Contains(a.Id)));
        var ids = new List<string>();
        foreach (var (id, text) in ordered) { ids.Add(id); list.Items.Add(text, chosen.Contains(id)); }

        void Move(int dir)
        {
            int i = list.SelectedIndex, j = i + dir;
            if (i < 0 || j < 0 || j >= list.Items.Count) return;
            var txt = list.Items[i]; bool chk = list.GetItemChecked(i);
            list.Items.RemoveAt(i); list.Items.Insert(j, txt); list.SetItemChecked(j, chk);
            (ids[i], ids[j]) = (ids[j], ids[i]);
            list.SelectedIndex = j;
        }
        list.DoubleClick += (_, _) =>
        {
            int i = list.SelectedIndex;
            if (i < 0 || !ids[i].StartsWith("s:")) return;
            string cur = s.OverlayNames.GetValueOrDefault(ids[i], "");
            string? name = Prompt(f, "Eigener Name im Overlay (leer = automatisch):", cur);
            if (name == null) return;
            if (name.Trim().Length == 0) s.OverlayNames.Remove(ids[i]); else s.OverlayNames[ids[i]] = name.Trim();
            string t = list.Items[i]!.ToString()!;
            int q = t.IndexOf("  „", StringComparison.Ordinal);
            if (q >= 0) t = t[..q];
            list.Items[i] = name.Trim().Length > 0 ? $"{t}  „{name.Trim()}“" : t;
        };

        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = S(44), FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(S(6)), BackColor = Theme.Background };
        Button B(string text, Action a) { var b = PageBar.Button(text, k, 110); b.Click += (_, _) => a(); bar.Controls.Add(b); return b; }
        B("Übernehmen", () =>
        {
            s.OverlayItems = Enumerable.Range(0, list.Items.Count).Where(list.GetItemChecked).Select(i => ids[i]).ToList();
            s.Save();
            f.DialogResult = DialogResult.OK;
        });
        B("Standard", () =>
        {
            for (int i = 0; i < list.Items.Count; i++) list.SetItemChecked(i, OverlayForm.Defaults.Contains(ids[i]));
        });
        B("▼", () => Move(1));
        B("▲", () => Move(-1));
        f.Controls.Add(list);
        f.Controls.Add(hint);
        f.Controls.Add(bar);
        f.ShowDialog(owner);
    }

    static string? Prompt(IWin32Window owner, string text, string value)
    {
        using var f = new Form
        {
            Text = "Name", StartPosition = FormStartPosition.CenterParent, BackColor = Theme.Background, ForeColor = Theme.Text,
            Size = new Size(380, 150), FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
        };
        DarkMode.TitleBar(f);
        var l = new Label { Text = text, AutoSize = true, Location = new Point(12, 12), ForeColor = Theme.Muted };
        var tb = new TextBox { Text = value, Location = new Point(12, 36), Width = 340, BackColor = Theme.CardHero, ForeColor = Theme.Text };
        var ok = new FlatBtn { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(196, 70), Width = 75 };
        var cancel = new FlatBtn { Text = "Abbrechen", DialogResult = DialogResult.Cancel, Location = new Point(277, 70), Width = 75 };
        f.Controls.AddRange(new Control[] { l, tb, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        return f.ShowDialog(owner) == DialogResult.OK ? tb.Text : null;
    }
}

/// Karte mit abgerundetem Rahmen
class CardPanel : Panel
{
    public CardPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Card;
        Margin = new Padding(0, 0, 0, (int)(12 * Dpi.K(this)));
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var p = Gfx.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), (int)(12 * Dpi.K(this)));
        using var b = new SolidBrush(BackColor);
        g.FillPath(b, p);
        using var pen = new Pen(Theme.Border);
        g.DrawPath(pen, p);
    }
}

// ===========================================================================
// Reiter "Einstellungen"
// ===========================================================================
sealed class SettingsCard : CardPanel
{
    readonly float _k;
    int _y;
    int S(float px) => (int)(px * _k);

    public SettingsCard(float k)
    {
        _k = k;
        _y = S(14);
        Height = S(28);
        Margin = new Padding(0, 0, 0, S(12));
    }

    void Grow(int h) { Row(_y, h); _y += h; Reflow(); }

    // Zeilen mit ihren Steuerelementen: bei schmalem Fenster bricht Text um und Felder rutschen in die nächste Zeile
    readonly List<(int Top, int Height, List<(Control C, Rectangle B)> Items)> _rows = new();
    int _seen;

    void Row(int top, int h)
    {
        var items = Controls.Cast<Control>().Skip(_seen).Select(c => (c, new Rectangle(c.Left, c.Top - top, c.Width, c.Height))).ToList();
        _seen = Controls.Count;
        _rows.Add((top, h, items));
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); if (!_flowing) Reflow(); }
    bool _flowing;

    void Reflow()
    {
        if (_rows == null) return;
        _flowing = true;
        SuspendLayout();
        int y = S(14), w = Width <= S(60) ? S(900) : Width - S(28);
        foreach (var (_, h, items) in _rows)
        {
            if (items.Count == 1 && items[0].C is Label { AutoSize: true } note && note.MaximumSize.Width > 0)
            {
                note.MaximumSize = new Size(Math.Min(w, S(900)), 0);
                note.Location = new Point(S(14), y);
                y += note.PreferredHeight + S(8);
                continue;
            }
            int shift = 0, extra = 0, next = 0, free = 0;
            foreach (var (c, b) in items)
            {
                // Beschriftung (Label) zusammen mit dem folgenden Feld umbrechen
                int need = b.Width;
                if (c is Label && next + 1 < items.Count) need = items[next + 1].B.Right - b.X;
                if (b.X - shift + need > w + S(14) && b.X - shift > S(14)) { shift = b.X - S(14); extra += h; free = 0; }
                if (b.X - shift < free) shift = b.X - free;   // Beschriftung breiter als berechnet: nach rechts schieben statt überdecken
                int cw = c is Toggle ? Math.Min(c.PreferredSize.Width, w) : c.Width;
                c.SetBounds(b.X - shift, y + b.Y + extra, cw, 0, BoundsSpecified.Location);
                free = b.X - shift + (c is Label ? c.PreferredSize.Width : cw) + S(5);
                next++;
            }
            y += h + extra;
        }
        if (Height != y + S(8)) Height = y + S(8);
        ResumeLayout();
        _flowing = false;
    }

    public Label Note(string text, bool muted = true)
    {
        var l = new Label
        {
            Text = text, ForeColor = muted ? Theme.Muted : Theme.Text, AutoSize = true, UseMnemonic = false,
            Location = new Point(S(14), _y), MaximumSize = new Size(S(900), 0),
        };
        Controls.Add(l);
        Grow(l.PreferredHeight + S(8));
        return l;
    }

    public CheckBox Check(string text, bool value, Action<bool> set)
    {
        var c = new Toggle { Text = text, Checked = value, ForeColor = Theme.Text, AutoSize = true, UseMnemonic = false, Location = new Point(S(14), _y) };
        c.CheckedChanged += (_, _) => set(c.Checked);
        Controls.Add(c);
        Grow(S(28));
        return c;
    }

    /// Kleiner Zustandstext rechts neben der letzten Zeile
    public Label SideNote(string text)
    {
        var (top, h, items) = _rows[^1];
        var last = items[^1];
        int x = last.B.X + Math.Max(last.C.PreferredSize.Width, last.B.Width) + S(18);
        var l = new Label { Text = text, ForeColor = Theme.Muted, AutoSize = true, UseMnemonic = false, Location = new Point(x, top + S(3)) };
        Controls.Add(l);
        _seen = Controls.Count;
        items.Add((l, new Rectangle(x, S(3), S(190), S(20))));
        return l;
    }

    /// Mehrere Zahlenfelder in einer Zeile: (Beschriftung, Wert, Min, Max, Einheit, Setzen)
    /// Schrittweite der folgenden Zahlenfelder (kleiner als 1 = mit Nachkommastelle)
    public decimal Step { get; set; } = 1;
    /// Breite der folgenden Zahlenfelder (0 = Standard)
    public int NumberWidth { get; set; }

    public List<NumericUpDown> Numbers(params (string Label, float Value, int Min, int Max, string Unit, Action<float> Set)[] items)
    {
        var list = new List<NumericUpDown>();
        int x = S(14);
        foreach (var it in items)
        {
            var lbl = new Label { Text = it.Label, ForeColor = Theme.Muted, AutoSize = true, Location = new Point(x, _y + S(3)) };
            Controls.Add(lbl);
            x += TextRenderer.MeasureText(it.Label, lbl.Font).Width + S(6);
            var n = Ui.Number(it.Value, it.Min, it.Max, new Point(x, _y), _k);
            if (Step < 1)
            {
                // feine Werte: eine Nachkommastelle, Pfeile in „Step“-Schritten
                n.DecimalPlaces = 1;
                n.Increment = Step;
                n.Value = Math.Clamp(Math.Round((decimal)it.Value, 1), n.Minimum, n.Maximum);
                n.Width = S(68);
            }
            if (NumberWidth > 0) n.Width = S(NumberWidth);
            var set = it.Set;
            n.ValueChanged += (_, _) => set((float)n.Value);
            Controls.Add(n);
            list.Add(n);
            x += n.Width + S(4);
            if (it.Unit.Length > 0)
            {
                var u = new Label { Text = it.Unit, ForeColor = Theme.Muted, AutoSize = true, Location = new Point(x, _y + S(3)) };
                Controls.Add(u);
                x += TextRenderer.MeasureText(it.Unit, u.Font).Width + S(4);
            }
            x += S(22);
        }
        Grow(S(32));
        return list;
    }

    public void Buttons(params (string Text, Action Click)[] items)
    {
        int x = S(14);
        foreach (var (text, click) in items)
        {
            var b = PageBar.Button(text, _k, Math.Max(150, TextRenderer.MeasureText(text, Font).Width / (int)Math.Max(1, _k) + 40));
            b.Location = new Point(x, _y);
            b.Height = S(30);
            b.Click += (_, _) => click();
            Controls.Add(b);
            x += b.Width + S(10);
        }
        Grow(S(40));
    }

    public ComboBox Combo(string label, string[] items, int selected, Action<int> set)
    {
        var lbl = new Label { Text = label, ForeColor = Theme.Muted, AutoSize = true, Location = new Point(S(14), _y + S(4)) };
        Controls.Add(lbl);
        int x = S(14) + TextRenderer.MeasureText(label, lbl.Font).Width + S(8);
        var c = new DarkCombo
        {
            DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
            BackColor = Theme.CardHero, ForeColor = Theme.Text, Location = new Point(x, _y), Width = S(220),
        };
        c.Items.AddRange(items);
        c.SelectedIndex = Math.Clamp(selected, 0, items.Length - 1);
        c.SelectedIndexChanged += (_, _) => set(c.SelectedIndex);
        Controls.Add(c);
        Grow(S(34));
        return c;
    }

    /// Eine Zeile: feste Beschriftung, Namensfeld, Auswahl (z. B. Kanal · eigener Name · Gruppe)
    public (TextBox Name, ComboBox Box) NameCombo(string label, int labelWidth, string name, string placeholder, Action<string> setName,
        string[] items, int selected, Action<int> set, int? count = null, Action<int>? setCount = null)
    {
        var lbl = new Label { Text = label, ForeColor = Theme.Muted, AutoSize = false, AutoEllipsis = true,
            Location = new Point(S(14), _y + S(4)), Size = new Size(S(labelWidth), S(20)) };
        Controls.Add(lbl);
        int x = S(14) + S(labelWidth) + S(8);
        var tb = new TextBox
        {
            Text = name, PlaceholderText = placeholder, BackColor = Theme.CardHero, ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle, Location = new Point(x, _y), Width = S(170),
        };
        string last = name;
        void Commit() { if (tb.Text.Trim() != last) { last = tb.Text.Trim(); setName(last); } }
        tb.Leave += (_, _) => Commit();
        tb.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Commit(); } };
        Controls.Add(tb);
        x += tb.Width + S(10);
        if (count is int cnt && setCount != null)
        {
            var nl = new Label { Text = "Lüfter", ForeColor = Theme.Muted, AutoSize = true, Location = new Point(x, _y + S(4)) };
            Controls.Add(nl);
            x += TextRenderer.MeasureText("Lüfter", nl.Font).Width + S(4);
            var n = Ui.Number(cnt, 1, 20, new Point(x, _y), _k);
            n.Width = S(52);
            n.ValueChanged += (_, _) => setCount((int)n.Value);
            Controls.Add(n);
            x += n.Width + S(10);
        }
        var c = new DarkCombo
        {
            DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
            BackColor = Theme.CardHero, ForeColor = Theme.Text, Location = new Point(x, _y), Width = S(170),
        };
        c.Items.AddRange(items);
        c.SelectedIndex = Math.Clamp(selected, 0, items.Length - 1);
        c.SelectedIndexChanged += (_, _) => set(c.SelectedIndex);
        Controls.Add(c);
        Grow(S(34));
        return (tb, c);
    }

    public void Space(int px) => Grow(S(px));
}

sealed class SettingsView : PagePanel
{
    readonly Action _overlayChanged;
    readonly Action _restart;
    float K => Dpi.K(this);
    int S(float px) => (int)(px * K);

    /// Sensoren für die Overlay-Auswahl
    public static Func<IComputer?>? OverlayComputer;

    /// Weitere Abschnitte (z. B. Automatik, Gesundheit) hängen sich hier ein
    public static event Action<SettingsView>? Extend;

    public SettingsView(Action overlayChanged, Action restart)
    {
        _overlayChanged = overlayChanged;
        _restart = restart;
        Refill(Build);
    }

    public void AddSection(string title, Color accent)
    {
        BeginTab(title);
    }

    public SettingsCard AddCard()
    {
        var c = new SettingsCard(K);
        AddFull(c);
        return c;
    }

    public void AddFullControl(Control c) => AddFull(c);

    static void OpenDir(string d)
    {
        try { Directory.CreateDirectory(d); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{d}\"") { UseShellExecute = true }); } catch { }
    }

    string? PickFolder(string title, string current)
    {
        using var dlg = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = true };
        if (current.Length > 0 && Directory.Exists(current)) dlg.InitialDirectory = current;
        return dlg.ShowDialog(FindForm()) == DialogResult.OK ? dlg.SelectedPath : null;
    }

    /// Seite neu aufbauen (nach geändertem Speicherort)
    void RebuildPage() => BeginInvoke(() => Refill(Build));

    void ChangeDataFolder()
    {
        var s = AppSettings.Instance;
        if (PickFolder("Ordner für die Aufzeichnungen (CSV) wählen", DataLogger.Folder) is not string d) return;
        string old = DataLogger.Folder;
        if (string.Equals(Path.GetFullPath(d).TrimEnd('\\'), Path.GetFullPath(old).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        var files = Directory.Exists(old) ? Directory.GetFiles(old, "Toast-Temperatur_*.csv") : Array.Empty<string>();
        if (files.Length > 0)
        {
            var r = MessageBox.Show(FindForm(), $"{files.Length} bisherige Aufzeichnungen in den neuen Ordner verschieben?\n\n" +
                "Ja = verschieben (Verlauf bleibt vollständig) · Nein = alte Dateien bleiben, wo sie sind", "Aufzeichnungen",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            if (r == DialogResult.Yes)
            {
                try
                {
                    Directory.CreateDirectory(d);
                    foreach (var f in files)
                    {
                        string dst = Path.Combine(d, Path.GetFileName(f));
                        if (!File.Exists(dst)) File.Move(f, dst);
                    }
                }
                catch (Exception ex) { MessageBox.Show(FindForm(), "Verschieben teilweise fehlgeschlagen: " + ex.Message, "Aufzeichnungen"); }
            }
        }
        s.DataFolder = d;
        s.Save();
        RebuildPage();
    }

    void Build()
    {
        var s = AppSettings.Instance;
        void Save() => s.Save();

        // ----- Warnungen -----
        AddSection("Warnungen", Theme.Hot);
        var w = AddCard();
        w.Check("Windows-Benachrichtigung, wenn etwas zu heiß wird oder ausfällt", s.WarnEnabled, v => { s.WarnEnabled = v; Save(); });
        w.Numbers(
            ("CPU ab", s.WarnCpu, 40, 110, "°C", (Action<float>)(v => { s.WarnCpu = v; Save(); })),
            ("GPU ab", s.WarnGpu, 40, 110, "°C", (Action<float>)(v => { s.WarnGpu = v; Save(); })),
            ("Hot Spot ab", s.WarnHotspot, 40, 120, "°C", (Action<float>)(v => { s.WarnHotspot = v; Save(); })),
            ("Mainboard ab", s.WarnBoard, 30, 100, "°C", (Action<float>)(v => { s.WarnBoard = v; Save(); })));
        w.Check("Warnen, wenn ein gesteuerter Lüfter stehen bleibt", s.WarnFanStop, v => { s.WarnFanStop = v; Save(); });
        w.Check("Warnen, wenn eine SSD das Ende ihrer Lebensdauer erreicht (unter 10 %)", s.WarnSsd, v => { s.WarnSsd = v; Save(); });
        w.Numbers(("Dieselbe Warnung höchstens alle", (float)s.WarnCooldownMinutes, 1, 240, "Minuten", (Action<float>)(v => { s.WarnCooldownMinutes = (int)v; Save(); })));

        // ----- Infobereich & Overlay -----
        // ----- Temperatur-Farben -----
        AddSection("Farben", Theme.Warm);
        var tc = AddCard();
        tc.Note("Ab welcher Temperatur ein Wert als normal, warm oder heiß gilt – je Bauteil. Gilt überall: Übersicht, Detailseiten, Overlay, Infobereich.");
        void ColorRow()
        {
            tc.Buttons(Enumerable.Range(0, 4).Select(i => (TempScales.LevelNames[i], (Action)(() =>
            {
                using var dlg = new ColorDialog { Color = TempScales.Color(i), FullOpen = true };
                if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                var cols = s.TempColors.Count == 4 ? s.TempColors : TempScales.DefaultColors.ToList();
                cols[i] = dlg.Color.ToArgb();
                s.TempColors = cols;
                Save();
                RebuildPage();
            }))).Append(("Standard-Farben", (Action)(() => { s.TempColors = new(); Save(); RebuildPage(); }))).ToArray());
            var btns = tc.Controls.OfType<Button>().TakeLast(5).Take(4).ToList();
            for (int i = 0; i < btns.Count; i++)
            {
                var c = TempScales.Color(i);
                btns[i].BackColor = c;
                btns[i].ForeColor = c.GetBrightness() > 0.55f ? Color.Black : Color.White;
            }
        }
        ColorRow();
        tc.Note("Grenzen in °C („normal ab“ / „warm ab“ / „heiß ab“ – darunter gilt „kühl“):", muted: false);
        foreach (var d in TempScales.Defs)
        {
            var sc = TempScales.Get(d.Key);
            string key = d.Key;
            var nums = tc.Numbers(
                ($"{d.Name}:  normal ab", sc.Normal, -20, 150, "", (Action<float>)(v => { TempScales.Edit(key).Normal = v; Save(); })),
                ("warm ab", sc.Warm, -20, 150, "", (Action<float>)(v => { TempScales.Edit(key).Warm = v; Save(); })),
                ("heiß ab", sc.Hot, -20, 150, "°C", (Action<float>)(v => { TempScales.Edit(key).Hot = v; Save(); })));
        }
        tc.Buttons(("Alle Grenzen auf Standard", () => { s.TempScales = new(); Save(); RebuildPage(); }));

        AddSection("Infobereich & Overlay", Theme.Accent);
        var t = AddCard();
        string[] sources = { "CPU", "GPU", "Hotspot", "Max" };
        t.Check("Temperatur als Zahl im Symbol unten rechts (Infobereich) anzeigen", s.TrayShowTemp, v => { s.TrayShowTemp = v; TrayIconPainter.Reset(); Save(); });
        t.Combo("Angezeigter Wert:", new[] { "CPU", "Grafikkarte", "GPU-Hot-Spot", "Höchster Wert von CPU und GPU" },
            Array.IndexOf(sources, s.TrayTempSource), i => { s.TrayTempSource = sources[i]; TrayIconPainter.Reset(); Save(); });
        t.Space(6);
        t.Check("Overlay anzeigen: kleines Fenster mit den wichtigsten Werten, immer im Vordergrund (verschiebbar)",
            s.OverlayEnabled, v => { s.OverlayEnabled = v; Save(); _overlayChanged(); });
        t.Numbers(("Deckkraft", (float)s.OverlayOpacity, 30, 100, "%", (Action<float>)(v => { s.OverlayOpacity = (int)v; Save(); _overlayChanged(); })),
                  ("Größe", (float)s.OverlayScale, 70, 200, "%", (Action<float>)(v => { s.OverlayScale = (int)v; Save(); _overlayChanged(); })));
        t.Buttons(("Overlay-Werte auswählen …", () => { OverlayPicker.Show(FindForm(), OverlayComputer?.Invoke()); _overlayChanged(); }));
        t.Note("Auch per Rechtsklick auf das Overlay. Jeder Sensor ist wählbar, Reihenfolge und Namen frei.");

        // ----- Aufzeichnung & Autostart -----
        AddSection("Aufzeichnung & Start", Color.FromArgb(45, 212, 191));
        var a = AddCard();
        a.Check("Werte im Hintergrund aufzeichnen (CSV-Datei pro Tag in Dokumente\\Toast Temperatur)", s.LogEnabled, v => { s.LogEnabled = v; Save(); });
        a.Numbers(("Abstand zwischen zwei Messungen", (float)s.LogIntervalSeconds, 1, 60, "Sekunden", (Action<float>)(v => { s.LogIntervalSeconds = (int)v; Save(); })));
        a.Check("Sparmodus: Laufwerke & Netzwerk seltener abfragen, im Hintergrund ohne Lüftersteuerung nur alle 2 Sekunden messen",
            s.PowerSave, v => { s.PowerSave = v; Save(); });
        a.Check("Automatisch nach Updates suchen (jede Minute; aus = nur beim Start und per Knopf)", s.AutoUpdateCheck,
            v => { s.AutoUpdateCheck = v; Save(); });
        a.Check("Erinnern, wenn die Kühlung nachlässt (Staub / Wärmeleitpaste, höchstens alle 30 Tage)", s.CareReminder,
            v => { s.CareReminder = v; Save(); });
        bool auto = Autostart.IsEnabled;
        a.Check("Mit Windows starten (unsichtbar im Hintergrund)", auto, v =>
        {
            bool ok = v ? Autostart.Enable() : Autostart.Disable();
            if (!ok) MessageBox.Show(FindForm(), "Autostart konnte nicht geändert werden.", "Autostart");
        });
        a.Buttons(("Aufzeichnungen öffnen", DataLogger.OpenFolder));

        // ----- Weitere Abschnitte (Automatik, Gesundheit, Kühlungs-Test …) -----
        if (Extend != null)
            foreach (Action<SettingsView> h in Extend.GetInvocationList())
            {
                try { h(this); }
                catch (Exception ex) { ErrorLog.Write("Einstellungen erweitern", ex); }
            }

        // ----- Speicherorte -----
        AddSection("Speicherorte", Color.FromArgb(56, 189, 248));
        var sp = AddCard();
        string installDir = Path.GetDirectoryName(Environment.ProcessPath ?? Application.ExecutablePath) ?? "";
        sp.Note("Programm installiert in:  " + installDir, muted: false);
        sp.Note("Anderen Installationsordner: Setup (TempMonitor-Setup.exe von GitHub) erneut ausführen – es fragt nach dem Ordner, " +
                "Einstellungen bleiben erhalten. Updates landen danach automatisch im neuen Ordner.");
        sp.Buttons(("Programmordner öffnen", () => OpenDir(installDir)));
        sp.Space(6);
        sp.Note("Aufzeichnungen (CSV):  " + DataLogger.Folder, muted: false);
        sp.Buttons(("Ändern …", () => ChangeDataFolder()), ("Standard", () => { if (s.DataFolder.Length > 0) { s.DataFolder = ""; Save(); RebuildPage(); } }),
                   ("Öffnen", DataLogger.OpenFolder));
        sp.Space(6);
        sp.Note("Diagnose-Paket & Sicherungen:  " + (s.ExportFolder.Length > 0 ? s.ExportFolder : "Desktop bzw. Dokumente (Standard)"), muted: false);
        sp.Buttons(("Ändern …", () =>
        {
            if (PickFolder("Ordner für Diagnose-Paket und Sicherungen wählen", s.ExportFolder) is string d) { s.ExportFolder = d; Save(); RebuildPage(); }
        }), ("Standard", () => { if (s.ExportFolder.Length > 0) { s.ExportFolder = ""; Save(); RebuildPage(); } }));
        sp.Space(6);
        sp.Note("Einstellungen & Protokolle:  " + AppPaths.Config, muted: false);
        sp.Buttons(("Ändern …", () =>
        {
            if (PickFolder("Neuer Ordner für Einstellungen und Protokolle", AppPaths.Config) is not string d) return;
            if (MessageBox.Show(FindForm(), $"Einstellungen und Protokolle nach\n{d}\nkopieren und künftig dort speichern?\n\n" +
                    "Toast Temperatur startet danach neu. Der alte Ordner bleibt als Sicherung erhalten.\n" +
                    "Ist der Ordner später nicht erreichbar (z. B. Laufwerk fehlt), nimmt Toast Temperatur wieder den Standard.",
                    "Speicherort ändern", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try { AppPaths.MoveConfig(d); _restart(); }
            catch (Exception ex)
            {
                SafeFile.Frozen = false;
                MessageBox.Show(FindForm(), "Geht nicht: " + ex.Message, "Speicherort ändern", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }), ("Standard", () =>
        {
            if (AppPaths.Config == AppPaths.Default) return;
            try { AppPaths.MoveConfig(AppPaths.Default); _restart(); }
            catch (Exception ex) { SafeFile.Frozen = false; MessageBox.Show(FindForm(), "Geht nicht: " + ex.Message, "Speicherort ändern"); }
        }), ("Öffnen", () => OpenDir(AppPaths.Config)));
        // ----- Sicherung & Diagnose -----
        AddSection("Sicherung & Diagnose", Color.FromArgb(129, 140, 248));
        var bk = AddCard();
        bk.Note("Alle Einstellungen (Lüfter, Pumpen, Profile, RGB, Ansicht) in eine Datei sichern – z. B. vor einer Windows-Neuinstallation " +
                "oder um sie auf einen anderen PC zu übertragen. Das Diagnose-Paket sammelt alle Protokolle für die Fehlersuche.");
        bk.Buttons(("Einstellungen sichern …", () => BackupTools.Export(FindForm())),
                   ("Einstellungen laden …", () => BackupTools.Import(FindForm())),
                   ("Diagnose-Paket erstellen", () => BackupTools.Diagnose(FindForm())));

        // ----- Fehler-Logbuch -----
        var f = AddCard();
        f.Note("Fehler-Logbuch", muted: false);
        int n = ErrorLog.Count();
        f.Note(n == 0 ? "Bisher keine Einträge." : $"{n} Einträge. Bei Problemen die Datei öffnen und den Inhalt mitschicken.");
        f.Buttons(("Logbuch öffnen", ErrorLog.Open));
    }
}

/// Aufklappbarer Bereich „Erweiterte Einstellungen“ (selten gebrauchtes, damit die Seiten übersichtlich bleiben)
static class Fold
{
    public static Button Header(string text, bool open, float k)
    {
        var b = new FlatBtn
        {
            Text = (open ? "▾" : "▸") + "  " + text,
            FlatStyle = FlatStyle.Flat, ForeColor = Theme.Muted, BackColor = Theme.Background,
            TextAlign = ContentAlignment.MiddleLeft, Height = (int)(36 * k),
            Margin = new Padding((int)(6 * k), (int)(14 * k), (int)(6 * k), (int)(2 * k)),
            Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 10.5f), UseMnemonic = false,
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }

    /// Alles, was nach dem Kopf eingefügt wurde, ein-/ausblenden (ohne die Seite neu aufzubauen)
    public static void Bind(Button header, string text, List<Control> content, bool open, Action<bool> save)
    {
        foreach (var c in content) PagePanel.SetFolded(c, !open);
        header.Click += (_, _) =>
        {
            open = !open;
            header.Text = (open ? "▾" : "▸") + "  " + text;
            header.Parent?.SuspendLayout();
            foreach (var c in content) PagePanel.SetFolded(c, !open);
            header.Parent?.ResumeLayout();
            save(open);
        };
    }
}

/// Einstellungen sicher speichern: erst in eine Zwischendatei schreiben (auf die Platte durchgeschrieben),
/// dann austauschen – die vorherige Version bleibt als .bak. So geht bei Absturz/Stromausfall/Herunterfahren
/// während des Speicherns nichts verloren.
static class SafeFile
{
    static readonly object Gate = new();

    /// Nach einem Import: nichts mehr speichern, bis neu gestartet ist (sonst überschreibt der alte Stand den Import)
    public static volatile bool Frozen;

    public static void Write(string path, string text)
    {
        if (Frozen) return;
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true); }
                catch { File.Copy(path, path + ".bak", true); File.Move(tmp, path, true); }
            }
            else File.Move(tmp, path, true);
        }
    }

    /// Text einer gültigen JSON-Datei (Hauptdatei, sonst Sicherung) – null, wenn keine lesbar ist
    public static string? ReadJson<T>(string path) where T : class =>
        Read(path, t => System.Text.Json.JsonSerializer.Deserialize<T>(t) != null ? t : null);

    /// Liest die Datei; ist sie leer/kaputt (parse wirft), wird die Sicherung (.bak) versucht
    public static T? Read<T>(string path, Func<string, T?> parse) where T : class
    {
        foreach (var p in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(p)) continue;
                var text = File.ReadAllText(p);
                if (string.IsNullOrWhiteSpace(text) || text.Trim('\0').Length == 0) continue;
                var v = parse(text);
                if (v != null)
                {
                    if (p != path) ErrorLog.Write($"Einstellungen aus Sicherung wiederhergestellt: {Path.GetFileName(path)}");
                    return v;
                }
            }
            catch { }
        }
        return null;
    }
}

/// Einstellungen sichern/laden und Diagnose-Paket
static class BackupTools
{
    static readonly string Dir = Path.Combine(AppPaths.Config);

    public static void Export(IWin32Window? owner)
    {
        try
        {
            using var dlg = new SaveFileDialog
            {
                Title = "Einstellungen sichern",
                Filter = "Toast-Temperatur-Sicherung (*.zip)|*.zip",
                FileName = $"ToastTemperatur-Einstellungen_{DateTime.Now:yyyy-MM-dd}.zip",
                InitialDirectory = AppPaths.Export(desktop: false),
            };
            if (dlg.ShowDialog(owner) != DialogResult.OK) return;
            // aktuellen Stand erst auf die Platte schreiben
            try { AppSettings.Instance.Save(); UiState.Instance.Save(); FanController.Current?.Save(); } catch { }
            if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
            using (var zip = System.IO.Compression.ZipFile.Open(dlg.FileName, System.IO.Compression.ZipArchiveMode.Create))
                foreach (var f in Directory.GetFiles(Dir, "*.json"))
                    zip.CreateEntryFromFile(f, Path.GetFileName(f));
            MessageBox.Show(owner, "Gesichert:\n" + dlg.FileName, "Einstellungen sichern", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(owner, "Sichern fehlgeschlagen: " + ex.Message, "Einstellungen sichern", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    public static void Import(IWin32Window? owner)
    {
        try
        {
            using var dlg = new OpenFileDialog { Title = "Einstellungen laden", Filter = "Toast-Temperatur-Sicherung (*.zip)|*.zip" };
            if (dlg.ShowDialog(owner) != DialogResult.OK) return;
            using var zip = System.IO.Compression.ZipFile.OpenRead(dlg.FileName);
            var entries = zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && e.FullName == e.Name).ToList();
            if (entries.Count == 0) { MessageBox.Show(owner, "Die Datei enthält keine Einstellungen von Toast Temperatur.", "Einstellungen laden"); return; }
            // Jede Datei vorher prüfen: lesbares JSON?
            foreach (var e in entries)
            {
                using var r = new StreamReader(e.Open());
                System.Text.Json.JsonDocument.Parse(r.ReadToEnd()).Dispose();
            }
            if (MessageBox.Show(owner, $"{entries.Count} Einstellungsdateien laden und die jetzigen ersetzen?\n\n" +
                    "Die jetzigen Einstellungen werden vorher gesichert (Ordner „vor-import“). Toast Temperatur startet danach neu.",
                    "Einstellungen laden", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            SafeFile.Frozen = true;   // der laufende Stand darf den Import nicht mehr überschreiben
            string old = Path.Combine(Dir, "vor-import", DateTime.Now.ToString("yyyy-MM-dd_HHmmss"));
            Directory.CreateDirectory(old);
            foreach (var f in Directory.GetFiles(Dir, "*.json")) File.Copy(f, Path.Combine(old, Path.GetFileName(f)), true);
            foreach (var e in entries) e.ExtractToFile(Path.Combine(Dir, e.Name), overwrite: true);
            MessageBox.Show(owner, "Geladen. Toast Temperatur startet jetzt neu.", "Einstellungen laden", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Program.Restart();
        }
        catch (Exception ex)
        {
            SafeFile.Frozen = false;
            MessageBox.Show(owner, "Laden fehlgeschlagen: " + ex.Message, "Einstellungen laden", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public static void Diagnose(IWin32Window? owner)
    {
        try
        {
            string desk = AppPaths.Export(desktop: true);
            string path = Path.Combine(desk, $"ToastTemperatur-Diagnose_{DateTime.Now:yyyy-MM-dd_HHmm}.zip");
            if (File.Exists(path)) File.Delete(path);
            using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var f in Directory.GetFiles(Dir).Where(f => f.EndsWith(".log") || f.EndsWith(".json") || f.EndsWith(".alt")))
                {
                    try
                    {
                        // Dateien können gerade offen sein -> über einen geteilten Lesezugriff kopieren
                        using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var dst = zip.CreateEntry(Path.GetFileName(f)).Open();
                        src.CopyTo(dst);
                    }
                    catch { }
                }
                // Aufzeichnungen von heute und gestern (Temperaturen & Lüfter) – zeigt, was vor einem Problem passiert ist
                foreach (var day in new[] { DateTime.Today, DateTime.Today.AddDays(-1) })
                {
                    try
                    {
                        var csv = Directory.Exists(DataLogger.Folder)
                            ? Directory.GetFiles(DataLogger.Folder, $"*{day:yyyy-MM-dd}*.csv").FirstOrDefault() : null;
                        if (csv == null) continue;
                        using var src = new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var dst = zip.CreateEntry("aufzeichnung/" + Path.GetFileName(csv)).Open();
                        src.CopyTo(dst);
                    }
                    catch { }
                }
                var info = zip.CreateEntry("info.txt");
                using var w = new StreamWriter(info.Open());
                w.WriteLine($"Toast Temperatur {Updater.CurrentVersion.ToString(3)}");
                w.WriteLine($"Windows {Environment.OSVersion.Version} · {(Environment.Is64BitOperatingSystem ? "64" : "32")} Bit · {DateTime.Now:yyyy-MM-dd HH:mm}");
            }
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            MessageBox.Show(owner, "Diagnose-Paket gespeichert:\n" + path +
                "\n\nEs enthält nur Protokolle, Einstellungen und die Temperatur-Aufzeichnungen von heute und gestern – keine persönlichen Dateien.",
                "Diagnose-Paket", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(owner, "Erstellen fehlgeschlagen: " + ex.Message, "Diagnose-Paket", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
