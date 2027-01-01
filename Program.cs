using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using LibreHardwareMonitor.Hardware;

namespace TempMonitor;

static class Program
{
    /// Mit "/tray" gestartet (z. B. per Autostart): direkt unsichtbar im Infobereich
    public static bool StartInTray { get; private set; }

    static MainForm? _form;
    static readonly HashSet<string> _shown = new();

    /// Vom Wächter nach einem Absturz neu gestartet
    public static bool AfterCrash { get; private set; }
    const string ArgRestart = "/neustart";

    /// Sauber beenden und neu starten
    public static void Restart(bool tray = false)
    {
        if (_form is { } f) f.RestartApp(tray);
        else Application.Restart();
    }

    /// Neuen Prozess starten; er wartet, bis dieser hier fertig beendet ist
    public static void StartSuccessor(bool tray)
    {
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        using var p = Process.Start(new ProcessStartInfo(exe, ArgRestart + (tray ? " /tray" : "")) { UseShellExecute = false });
    }

    /// Startschritte mitschreiben (%AppData%\TempMonitor\start.log) – zeigt, wo ein Start hängen bleibt
    public static void Step(string what)
    {
        try
        {
            var p = Path.Combine(AppPaths.Config, "start.log");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.AppendAllText(p, $"{DateTime.Now:HH:mm:ss.fff}  {what}{Environment.NewLine}");
        }
        catch { }
    }

    [STAThread]
    static void Main(string[] args)
    {
        // Zweiter Prozess „Wächter“: braucht weder Fenster noch die Einzel-Instanz-Sperre
        if (Waechter.RunIfAsked(args)) return;

        // Fehler-Handler ganz zuerst – auch ein Absturz beim Start landet so im Fehler-Logbuch
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            // Nur die Oberfläche ist betroffen: Messen und Lüfterregelung laufen in eigenen Threads unverändert weiter.
            // Gleiche Meldung höchstens einmal zeigen (ein Zeichenfehler käme sonst jede Sekunde wieder).
            if (!_shown.Add(e.Exception.GetType().Name + e.Exception.Message)) return;
            ErrorLog.Write("Unbehandelter Fehler", e.Exception);
            MessageBox.Show(e.Exception.Message + "\n\nDie Lüfterregelung läuft weiter. Details stehen im Fehler-Logbuch (Einstellungen).", "Toast Temperatur – Fehler");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ErrorLog.Write("Absturz", e.ExceptionObject as Exception);
            Step("Absturz: " + (e.ExceptionObject as Exception)?.Message);
            _form?.EmergencyRestore();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ErrorLog.Write("Hintergrund-Aufgabe", e.Exception);
            e.SetObserved();
        };

        try
        {
            var log = Path.Combine(AppPaths.Config, "start.log");
            if (File.Exists(log)) File.Delete(log);
        }
        catch { }
        Step($"Start v{Updater.CurrentVersion.ToString(3)}");

        // Nur eine Instanz gleichzeitig (wichtig auch für den Updater)
        using var mutex = new Mutex(true, "TempMonitor_SingleInstance", out bool first);
        AfterCrash = args.Any(a => a.Equals(Waechter.ArgRestarted, StringComparison.OrdinalIgnoreCase));
        if (!first && (AfterCrash || args.Any(a => a.Equals(ArgRestart, StringComparison.OrdinalIgnoreCase))))
        {
            // Neustart: der Vorgänger räumt noch auf (Lüfter ans BIOS, Beleuchtung)
            try { first = mutex.WaitOne(30000); } catch (AbandonedMutexException) { first = true; }
        }
        if (!first) { Step("läuft schon – vorhandenes Fenster öffnen"); SingleInstance.SignalFirst(); return; }

        FanSession.Check();   // wurde das Programm beim letzten Mal hart beendet, während es Lüfter steuerte?
        StartInTray = args.Any(a => a.Equals("/tray", StringComparison.OrdinalIgnoreCase));

        ApplicationConfiguration.Initialize();
        try
        {
            _form = new MainForm();
            Step("Fenster aufgebaut");
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Start fehlgeschlagen", ex);
            Step("Start fehlgeschlagen: " + ex);
            MessageBox.Show("Toast Temperatur konnte nicht starten:\n\n" + ex.Message +
                            "\n\nDetails: %AppData%\\TempMonitor\\fehler.log", "Toast Temperatur", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var form = _form;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => form.EmergencyRestore();

        Application.Run(form);
    }
}

// ---------------------------------------------------------------------------
// Skalierung je Bildschirm (z. B. Laptop 150 % + Monitor 100 %): scharf statt verschwommen
// ---------------------------------------------------------------------------
static class Dpi
{
    /// DPI, mit der Windows Schriften in Punkt umrechnet (Haupt-Bildschirm beim Start)
    public static readonly int System = GetSystemDpi();
    /// DPI des Bildschirms, auf dem das Hauptfenster gerade ist
    public static int Main = System;
    static readonly Dictionary<(string, float, int), Font> _cache = new();

    static int GetSystemDpi()
    {
        try { using var g = Graphics.FromHwnd(IntPtr.Zero); return (int)Math.Round(g.DpiY); } catch { return 96; }
    }

    /// Skalierungsfaktor für ein Steuerelement (vor dem Einblenden: der Bildschirm des Hauptfensters)
    public static float K(Control c) => (c.IsHandleCreated ? c.DeviceDpi : Main) / 96f;

    /// Schrift in passender Größe für den Bildschirm, auf dem das Steuerelement ist
    public static Font F(string family, float points, Control c)
    {
        int dpi = c.IsHandleCreated ? c.DeviceDpi : Main;
        lock (_cache)
        {
            if (!_cache.TryGetValue((family, points, dpi), out var f))
                _cache[(family, points, dpi)] = f = new Font(family, points * dpi / System);
            return f;
        }
    }
}

// ---------------------------------------------------------------------------
// Farben & Einstufung
// ---------------------------------------------------------------------------
static class Theme
{
    public static readonly Color Background = Color.FromArgb(19, 18, 17);
    public static readonly Color Header     = Color.FromArgb(26, 24, 22);
    public static readonly Color Card       = Color.FromArgb(31, 29, 26);
    public static readonly Color CardHero   = Color.FromArgb(41, 38, 34);
    public static readonly Color Border     = Color.FromArgb(56, 52, 46);
    public static readonly Color Grid       = Color.FromArgb(52, 48, 42);
    public static readonly Color Text       = Color.FromArgb(244, 239, 231);
    public static readonly Color Muted      = Color.FromArgb(166, 158, 146);
    public static readonly Color Accent     = Color.FromArgb(236, 210, 166);

    /// Schrift auf der Akzentfarbe
    public static readonly Color AccentInk  = Color.FromArgb(34, 26, 15);

    // Temperatur-Farben (in den Einstellungen änderbar)
    public static Color Cool => TempScales.Color(0);   // grün
    public static Color Ok   => TempScales.Color(1);   // gelb
    public static Color Warm => TempScales.Color(2);   // orange
    public static Color Hot  => TempScales.Color(3);   // rot

    public static Color ForTemp(float t) => ForTemp(t, "default");
    public static string Status(float t) => Status(t, "default");
    public static Color ForTemp(float t, string key) => TempScales.Level(t, key) switch { 0 => Cool, 1 => Ok, 2 => Warm, _ => Hot };
    public static string Status(float t, string key) => TempScales.Level(t, key) switch { 0 => "Kühl", 1 => "Normal", 2 => "Warm", _ => "Heiß" };
    /// Farbe passend zum Bauteil des Sensors (CPU, GPU, Hot Spot, ΔT, SSD …)
    public static Color ForTemp(float t, ISensor? s) => ForTemp(t, TempScales.KeyFor(s));
    public static string Status(float t, ISensor? s) => Status(t, TempScales.KeyFor(s));

    /// Eigene Farbe je Bauteil – macht die Bereiche auf einen Blick unterscheidbar
    public static Color ForCategory(string cat) => cat switch
    {
        "Prozessor"       => Color.FromArgb(96, 165, 250),   // blau
        "Grafikkarte"     => Color.FromArgb(167, 139, 250),  // lila
        "Mainboard"       => Color.FromArgb(45, 212, 191),   // türkis
        "Laufwerk"        => Color.FromArgb(244, 114, 182),  // pink
        "Arbeitsspeicher" => Color.FromArgb(251, 191, 36),   // bernstein
        _                 => Color.FromArgb(148, 163, 184),
    };
}

// ---------------------------------------------------------------------------
// Aktualisiert alle Hardware-Komponenten inkl. Unterkomponenten (z. B. Super-I/O-Chip)
// ---------------------------------------------------------------------------
sealed class UpdateVisitor : IVisitor
{
    public void VisitComputer(IComputer computer) => computer.Traverse(this);
    public void VisitHardware(IHardware hardware)
    {
        hardware.Update();
        foreach (var sub in hardware.SubHardware) sub.Accept(this);
    }
    public void VisitSensor(ISensor sensor) { }
    public void VisitParameter(IParameter parameter) { }
}

// ---------------------------------------------------------------------------
// Hauptfenster
// ---------------------------------------------------------------------------
sealed class MainForm : Form
{
#if DEMO
    readonly IComputer _computer = new DemoComputer();
#else
    IComputer _computer = new Computer
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMotherboardEnabled = true,
        IsStorageEnabled = true,
        IsMemoryEnabled = true,
        IsControllerEnabled = true,
        IsNetworkEnabled = true,
        IsPsuEnabled = true,
        IsBatteryEnabled = true,
    };
#endif

    SensorLoop? _loop;
    readonly Panel _content;
    readonly SideRail _rail;
    PageFrame? _dashFrame, _pageFrame, _fanFrame, _setFrame, _anaFrame, _rgbFrame;
    readonly HistoryStore _history = new();
    DashboardView? _dash;
    ComponentPage? _page;
    readonly LegendBar _legend;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    int _uiQueued;
    int _tab;

    FanController? _fans;
    FanView? _fanView;
    readonly NotifyIcon _tray;
    RgbView? _rgbView;
    RgbService? _rgb;
    SettingsView? _settingsView;
    AnalysisView? _analysis;
    KeySensors? _keys;
    readonly WarningMonitor _warn = new();
    readonly AutoSwitcher _auto = new();
    OverlayForm? _overlay;
    string? _lastError;
    readonly List<(string Short, ISensor Sensor)> _heroes = new();
    readonly DataLogger _logger = new();
    bool _exiting, _shownOnce, _loaded;

    float K => Dpi.K(this);

    public MainForm()
    {
        Text = $"Toast Temperatur {Updater.CurrentVersion.ToString(3)}";
        // Pro Bildschirm skalieren: beim Wechsel auf einen Bildschirm mit anderer Skalierung rechnet WinForms
        // Positionen und Schriften um, eigene Zeichnungen nutzen Dpi.K/Dpi.F
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(Dpi.System, Dpi.System);
        HandleCreated += (_, _) => Dpi.Main = DeviceDpi;
        DpiChanged += (_, e) => { Dpi.Main = e.DeviceDpiNew; BeginInvoke(() => { PerformLayout(); Invalidate(true); }); };
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Size = new Size((int)(1260 * K), (int)(880 * K));
        MinimumSize = new Size((int)(820 * K), (int)(520 * K));
        DarkMode.TitleBar(this);

        KeyPreview = true;

        // ---------- Leiste links ----------
        _rail = new SideRail { Dock = DockStyle.Left, Width = (int)(216 * K) };
        try { _rail.Logo = Icon != null ? new Icon(Icon, 64, 64).ToBitmap() : null; } catch { }
        _rail.Items.Add(new(0, "Übersicht"));
        _rail.Items.Add(new(1, "Lüfter", () => _fans is { Channels.Count: > 0 } f ? f.Channels.Count.ToString() : null));
        _rail.Items.Add(new(3, "Analyse"));
        _rail.Items.Add(new(2, "Einstellungen"));
        _rail.Navigate += tab => { ShowTab(tab); if (tab == 0) ShowDashboard(); };
        _rail.Profile += p => { _fanView?.SelectProfile(p); _rail.Invalidate(); };
        _rail.Safety += () => { ShowTab(1); _fanView?.ShowTab("Sicherheit"); };
        _rail.TopMostChanged += on => TopMost = on;
        _rail.CheckUpdate += async () =>
        {
            if (_updateBusy) return;
            _updateBusy = true;
            _rail.UpdateText = "Suche …"; _rail.Invalidate();
            try { await Updater.CheckAsync(this, manual: true); }
            finally { _updateBusy = false; _rail.UpdateText = "Nach Updates suchen"; _rail.Invalidate(); }
        };

        // ---------- Fußzeile mit Legende ----------
        _legend = new LegendBar { Dock = DockStyle.Bottom, Height = (int)(32 * K) };

        // ---------- Inhalt ----------
        _content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Background };
        _content.Controls.Add(new Label
        {
            Text = "Sensoren werden gesucht …\nDas dauert beim ersten Start ein paar Sekunden.",
            ForeColor = Theme.Muted,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 11f),
        });

        // ---------- Symbol im Infobereich ----------
        _tray = new NotifyIcon
        {
            Icon = Icon ?? SystemIcons.Application,
            Text = "Toast Temperatur",
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();

        Controls.Add(_content);   // Fill zuerst
        Controls.Add(_legend);
        Controls.Add(_rail);
    }

    bool _updateBusy;

    /// Strg+1 … Strg+5: Bereiche in der Reihenfolge der Leiste
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
#if DEMO
        if (keyData == (Keys.Control | Keys.Q)) { _exiting = true; Close(); return true; }   // Beenden ohne Infobereich, nur zum Testen
#endif
        int i = (int)(keyData & Keys.KeyCode) - (int)Keys.D1;
        if ((keyData & Keys.Modifiers) == Keys.Control && i >= 0 && i < _rail.Items.Count)
        {
            int tab = _rail.Items[i].Id;
            ShowTab(tab);
            if (tab == 0) ShowDashboard();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// Seite in den Inhaltsbereich einhängen
    PageFrame AddPage(string title, PagePanel page)
    {
        var f = new PageFrame(title, page);
        _content.Controls.Add(f);
        return f;
    }

    void Status(string text) => _legend.Status = text;

    /// Ein Treiber, der beim Öffnen einen Fehler wirft, kostet so nur seine eigene Gruppe statt aller Sensoren und Lüfter
    static Computer OpenStepwise()
    {
        var c = new Computer();
        c.Open();
        foreach (var (name, on) in new (string, Action)[]
        {
            ("Mainboard", () => c.IsMotherboardEnabled = true), ("Prozessor", () => c.IsCpuEnabled = true),
            ("Arbeitsspeicher", () => c.IsMemoryEnabled = true), ("Grafikkarte", () => c.IsGpuEnabled = true),
            ("Controller", () => c.IsControllerEnabled = true), ("Laufwerke", () => c.IsStorageEnabled = true),
            ("Netzwerk", () => c.IsNetworkEnabled = true), ("Netzteil", () => c.IsPsuEnabled = true), ("Akku", () => c.IsBatteryEnabled = true),
        })
            try { on(); } catch (Exception ex) { ErrorLog.Write("Nicht verfügbar: " + name, ex); }
        return c;
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (_loaded) return;   // kann beim Start mit /tray früh aufgerufen werden
        _loaded = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SettingsView.OverlayComputer = () => _computer;
        // RGB sofort starten (vor den Sensoren, die einige Sekunden brauchen) – damit die Beleuchtung nach dem
        // Hochfahren so früh wie möglich den eigenen Effekt zeigt
        StartRgb();
        try
        {
            Program.Step("Sensoren öffnen");
            await Task.Run(() =>
            {
#if DEMO
                DemoComputer.FillHistory(_history, _computer);
#else
                try { ((Computer)_computer).Open(); }
                catch (Exception ex)
                {
                    ErrorLog.Write("Sensoren öffnen – versuche die Bauteile einzeln", ex);
                    _computer = OpenStepwise();
                }
                foreach (var hw in _computer.Hardware.ToArray())
                    try { hw.Accept(new UpdateVisitor()); } catch (Exception ex) { ErrorLog.Write("Erstes Lesen: " + hw.Name, ex); }
#endif
            });
            Program.Step("Sensoren gelesen");
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Sensoren öffnen", ex);
            Status("Fehler: " + ex.Message);
            return;
        }

        // Lüfter zuerst suchen: liefert Namen und leere Anschlüsse für die Wertetabellen
        try
        {
            Program.Step("Lüfter suchen");
            _fans = new FanController(FanSettings.Load());
            _fans.PumpAlarmRaised += msg =>
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        _tray.ShowBalloonTip(15000, "⚠ Pumpe ausgefallen?",
                            msg + "\nAlle Lüfter laufen jetzt auf 100 %. Bitte Pumpe und Kabel prüfen – bei Wasserkühlung den PC im Zweifel ausschalten.",
                            ToolTipIcon.Error);
                        System.Media.SystemSounds.Hand.Play();
                    });
                }
                catch { }
            };
            _fans.Discover(_computer);
            if (_fans.BiosWarnings.FirstOrDefault() is string bw)
                BeginInvoke(async () =>
                {
                    await Task.Delay(4000);
                    try { _tray.ShowBalloonTip(20000, "Lüfter ohne Toast Temperatur aus", bw, ToolTipIcon.Warning); } catch { }
                });
            FanController.Current = _fans;
            Program.Step($"{_fans.Channels.Count} Lüfter gefunden");
            StartOasis(_fans);
            if (System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery)
            {
                Program.Step("Laptop-Schnittstelle prüfen");
                try
                {
                    if (_fans.Settings.LaptopControl && UniwillEc.Probe() is UniwillEc ec)
                    {
                        _fans.AddUniwill(ec);
                        Program.Step("Uniwill-Laptop-Lüfter eingebunden");
                    }
                    else _fans.Laptop = TongfangLaptop.Probe();
                }
                catch (Exception lex) { ErrorLog.Write("Laptop-Lüfter", lex); }
            }
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Lüfter suchen", ex);
            _fans = null;
            Status("Lüftersteuerung nicht verfügbar: " + ex.Message);
        }

        // Ab hier wird gemessen und geregelt – unabhängig davon, wie lange die Oberfläche noch braucht
        _history.Record(_computer);
        _keys = KeySensors.From(_computer);
        StartLoop();

        Program.Step("Übersicht aufbauen");
        BuildUi();

        // Lüftersteuerung
        Program.Step("Lüfter-Reiter aufbauen");
        try
        {
            if (_fans == null) throw new InvalidOperationException("keine Lüfter");
            _fanView = new FanView(_fans);
            _fanView.ProfileChanged += () => { UpdateTrayMenu(); _rail.Invalidate(); };
            _fanFrame = AddPage("Lüfter", _fanView);
            _rail.Fans = _fans;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Lüfter-Reiter", ex);
            _fanView = null;
            Status("Lüfter-Reiter nicht verfügbar: " + ex.Message);
        }
        Program.Step("Einstellungen aufbauen");
        if (_fans is { } fc)
            SettingsView.Extend += v => AutomationSettings.Build(v, fc, _auto);
        try
        {
            _settingsView = new SettingsView(ApplyOverlay, RestartApp);
            _setFrame = AddPage("Einstellungen", _settingsView);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Einstellungen", ex);
            _settingsView = null;
        }
        Program.Step("Analyse aufbauen");
        try
        {
            _analysis = new AnalysisView(_computer, () => _keys, _fans);
            _anaFrame = AddPage("Analyse", _analysis);
        }
        catch (Exception ex)
        {
            _analysis = null;
            ErrorLog.Write("Analyse", ex);
        }
        ApplyOverlay();

        UpdateTrayMenu();
        SetupLogger();
        Program.Step("Bereit");
        SingleInstance.Listen(() => { try { BeginInvoke(RestoreFromTray); } catch { } });

        _uiReady = true;
        _timer.Tick += (_, _) => Heartbeat();
        _timer.Start();
        if (Program.AfterCrash)
            _tray.ShowBalloonTip(10000, "Toast Temperatur wurde neu gestartet",
                "Das Programm war unerwartet beendet oder hing. Die Lüfter liefen zur Sicherheit schneller, jetzt wird wieder normal geregelt.", ToolTipIcon.Warning);

        // Beim Start still nach Updates suchen (fragt nur, wenn es eine neue Version gibt)
        await Updater.CheckAsync(this, manual: false);

        // Danach alle 5 Minuten erneut nachsehen
        _updateTimer.Tick += async (_, _) => await PeriodicUpdateCheck();
        _updateTimer.Tick += async (_, _) => await CareCheck();
        _updateTimer.Start();
        _tray.BalloonTipClicked += async (_, _) =>
        {
            if (_pendingUpdate is not Updater.ReleaseInfo rel) return;
            _pendingUpdate = null;
            RestoreFromTray();
            await Updater.OfferAsync(this, rel);
        };
    }

    readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 60 * 1000 };
    Updater.ReleaseInfo? _pendingUpdate;
    string? _notifiedTag;

    bool _careBusy;
    /// Einmal am Tag den Verlauf ansehen; steigen die Temperaturen unter Last deutlich, an Staub / Wärmeleitpaste erinnern
    async Task CareCheck()
    {
        var s = AppSettings.Instance;
        if (_careBusy || _exiting || !s.CareReminder) return;
        if (DateTime.Now - s.CareChecked < TimeSpan.FromHours(24) || DateTime.Now - s.CareLast < TimeSpan.FromDays(30)) return;
        _careBusy = true;
        try
        {
            s.CareChecked = DateTime.Now;
            var msg = await Task.Run(HealthPanel.CareReminder);
            if (msg != null && !_exiting)
            {
                s.CareLast = DateTime.Now;
                _tray.ShowBalloonTip(20000, "Zeit für eine Reinigung?",
                    msg + " Häufige Ursache: Staub in Kühler, Lüftern oder Filtern – bei älteren PCs auch die Wärmeleitpaste. Details im Reiter Analyse → Gesundheits-Check.",
                    ToolTipIcon.Info);
            }
            s.Save();
        }
        catch (Exception ex) { ErrorLog.Write("Pflege-Erinnerung", ex); }
        finally { _careBusy = false; }
    }

    async Task PeriodicUpdateCheck()
    {
        try
        {
            if (_exiting || !AppSettings.Instance.AutoUpdateCheck) return;
            var rel = await Updater.PeekAsync();
            if (rel == null) return;
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                await Updater.OfferAsync(this, rel);
            }
            else if (_notifiedTag != rel.Tag)
            {
                // Fenster versteckt (z. B. beim Spielen): nur dezent im Infobereich melden
                _notifiedTag = rel.Tag;
                _pendingUpdate = rel;
                _tray.ShowBalloonTip(10000, "Update verfügbar",
                    $"Toast Temperatur {rel.Version.ToString(3)} ist da – zum Installieren hier klicken.", ToolTipIcon.Info);
            }
        }
        catch (Exception ex) { ErrorLog.Write("Update-Prüfung", ex); }
    }

    // ---------------------------------------------------------------------
    // Reiter, Infobereich (Tray), Beenden
    // ---------------------------------------------------------------------
    /// 0 = Übersicht, 1 = Lüfter, 2 = Einstellungen, 3 = Analyse, 4 = RGB
    void ShowTab(int tab)
    {
        PageFrame? Frame(int t) => t switch { 1 => _fanFrame, 2 => _setFrame, 3 => _anaFrame, 4 => _rgbFrame, _ => _pageFrame ?? _dashFrame };
        if (Frame(tab) == null) tab = 0;
        _tab = tab;
        _rail.Selected = tab;
        _rail.Invalidate();
        var show = Frame(tab);
        if (show == null) return;
        show.Visible = true;
        show.BringToFront();
        foreach (Control c in _content.Controls) if (c != show) c.Visible = false;
        show.Page.Focus();   // Mausrad und Bild-auf/ab wirken sofort auf die Seite
        if (tab == 3) _analysis?.Activate();
        RefreshPage();
    }

    /// Werte der sichtbaren Seite neu zeichnen
    void RefreshPage()
    {
        if (!Visible || WindowState == FormWindowState.Minimized) return;
        if (_tab == 0) { if (_page != null) _page.RefreshValues(); else _dash?.RefreshValues(); }
        else if (_tab == 1) _fanView?.RefreshValues();
        _rail.Sync();
    }

    /// RGB-Controller des Mainboards im Hintergrund suchen; gefunden -> Reiter "RGB" einblenden
    void StartRgb()
    {
        Task.Run(() =>
        {
            Program.Step("RGB suchen");
            var dev = PolychromeUsb.Probe();
            RgbService svc;
            try { svc = new RgbService(dev, () => _keys); }
            catch (Exception ex) { ErrorLog.Write("RGB", ex); return; }
            void Show()
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        try
                        {
                            bool any;
                            lock (svc.Targets) any = svc.Targets.Count > 0;
                            if (!any || _rgbView != null) return;
                            _rgbView = new RgbView(svc);
                            _rgbFrame = AddPage("RGB", _rgbView);
                            _rail.Items.Insert(Math.Min(3, _rail.Items.Count), new(4, "RGB"));
                            _rail.Invalidate();
                        }
                        catch (Exception ex) { ErrorLog.Write("RGB", ex); }
                    });
                }
                catch { }
            }
            _rgb = svc;
            svc.TargetsChanged += Show;   // z. B. OpenRGB oder Oasis später gefunden
            Show();
        });
    }

    /// Overlay passend zur Einstellung ein-/ausblenden
    void ApplyOverlay()
    {
        var s = AppSettings.Instance;
        if (s.OverlayEnabled)
        {
            if (_overlay == null || _overlay.IsDisposed)
            {
                _overlay = new OverlayForm(() => _keys, () => _fans, () => _computer);
                _overlay.Show();
            }
            _overlay.Opacity = Math.Clamp(s.OverlayOpacity, 30, 100) / 100.0;
            _overlay.Invalidate();
        }
        else if (_overlay != null && !_overlay.IsDisposed)
        {
            _overlay.Close();
            _overlay = null;
        }
    }

    void UpdateTrayMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Öffnen", null, (_, _) => RestoreFromTray());
        if (_fans != null && _fans.Channels.Count > 0)
        {
            menu.Items.Add(new ToolStripSeparator());
            foreach (var p in Profiles.All)
            {
                var item = new ToolStripMenuItem(p.Title) { Checked = _fans.Profile == p.Profile };
                var prof = p.Profile;
                item.Click += (_, _) => { RestoreFromTray(); _fanView?.SelectProfile(prof); };
                menu.Items.Add(item);
            }
        }
        menu.Items.Add(new ToolStripSeparator());

        var log = new ToolStripMenuItem("Aufzeichnung aktiv") { Checked = AppSettings.Instance.LogEnabled, CheckOnClick = true };
        log.CheckedChanged += (_, _) => { AppSettings.Instance.LogEnabled = log.Checked; AppSettings.Instance.Save(); };
        menu.Items.Add(log);
        menu.Items.Add("Aufzeichnungen öffnen", null, (_, _) => DataLogger.OpenFolder());

        var ov = new ToolStripMenuItem("Overlay anzeigen") { Checked = AppSettings.Instance.OverlayEnabled };
        ov.Click += (_, _) =>
        {
            AppSettings.Instance.OverlayEnabled = !AppSettings.Instance.OverlayEnabled;
            AppSettings.Instance.Save();
            ApplyOverlay();
        };
        menu.Items.Add(ov);
        menu.Opening += (_, _) => ov.Checked = AppSettings.Instance.OverlayEnabled;

        var auto = new ToolStripMenuItem("Mit Windows starten (im Hintergrund)");
        auto.Click += (_, _) =>
        {
            bool ok = auto.Checked ? Autostart.Disable() : Autostart.Enable();
            if (!ok)
                _tray.ShowBalloonTip(4000, "Autostart", "Autostart konnte nicht geändert werden.", ToolTipIcon.Warning);
        };
        menu.Items.Add(auto);
        // Autostart-Zustand erst beim Öffnen des Menüs prüfen (fragt die Aufgabenplanung)
        menu.Opening += (_, _) => auto.Checked = Autostart.IsEnabled;

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => { _exiting = true; Close(); });
        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = menu;
        old?.Dispose();
    }

    void RestoreFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void SetVisibleCore(bool value)
    {
        // Beim Start mit /tray das Fenster gar nicht erst zeigen
        if (Program.StartInTray && !_shownOnce)
        {
            _shownOnce = true;
            if (!IsHandleCreated) CreateHandle();
            OnLoad(EventArgs.Empty);
            base.SetVisibleCore(false);
            return;
        }
        _shownOnce = true;
        base.SetVisibleCore(value);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Das X schließt nicht, sondern versteckt das Fenster: Aufzeichnung und Lüftersteuerung laufen weiter.
        // Beenden nur über Rechtsklick auf das Symbol im Infobereich (oder beim Herunterfahren).
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!AppSettings.Instance.CloseHintShown)
            {
                _tray.ShowBalloonTip(5000, "Toast Temperatur läuft weiter",
                    "Das Programm zeichnet im Hintergrund weiter auf. Öffnen: Doppelklick auf das Symbol. " +
                    "Beenden: Rechtsklick auf das Symbol → Beenden.",
                    ToolTipIcon.Info);
                AppSettings.Instance.CloseHintShown = true;
                AppSettings.Instance.Save();
            }
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        // Hängt beim Aufräumen ein Treiber, darf kein unsichtbarer Prozess zurückbleiben (blockiert Neustart und Update)
        new Thread(() => { Thread.Sleep(20000); Process.GetCurrentProcess().Kill(); }) { IsBackground = true, Name = "Beenden" }.Start();
        Program.Step("Beenden – Lüfter ans BIOS");
        try { _fans?.RestoreAll(); } catch { }
        Waechter.Finish();   // erst jetzt: bis hierhin passt der Wächter noch auf
        EmergencyRestore();
        _cleaned = true;
        Program.Step("RGB beendet");
        try { _overlay?.Close(); } catch { }
        _tray.Visible = false;
        _tray.Dispose();
        bool idle = _loop?.Stop() ?? true;
        if (idle) try { (_computer as Computer)?.Close(); } catch { }
        Program.Step("Beendet" + (idle ? "" : " – ein Gerät antwortet nicht mehr"));
        base.OnFormClosed(e);
    }

    volatile bool _cleaned;
    volatile bool _suspended;
    long _suspendedAt;

    /// Energiesparmodus: vorher alle Lüfter ans BIOS geben (falls einer gerade steht, läuft er nach dem Aufwachen sicher an);
    /// nach dem Aufwachen Toast Temperatur sauber neu starten – Sensoren, USB-Geräte und OpenRGB sind danach oft „neu“
    void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
            {
                Program.Step("Energiesparmodus – Lüfter ans BIOS");
                _suspendedAt = Environment.TickCount64;
                _suspended = true;
                _fans?.RestoreAll();
                OpenRgbManager.Stop();
            }
            else if (e.Mode == Microsoft.Win32.PowerModes.Resume && _suspended && !_exiting)
            {
                _suspended = false;
                Program.Step("Aufgewacht – starte neu");
                bool tray = !Visible || WindowState == FormWindowState.Minimized;
                BeginInvoke(() => RestartApp(tray));
            }
        }
        catch (Exception ex) { ErrorLog.Write("Energiesparmodus", ex); }
    }

    /// Lüfter sofort zurück an BIOS / Treiber geben
    public void EmergencyRestore()
    {
        if (_cleaned) return;   // regulär beendet: nach dem Schließen der Sensoren nichts mehr schreiben
        try { _fans?.RestoreAll(); } catch { }
        try { OasisLink.Instance?.Shutdown(); } catch { }
        try { _rgb?.Shutdown(); } catch { }
    }

    /// XMG Oasis: auf Laptops (oder wenn schon einmal gefunden) per Bluetooth suchen und einbinden
    void StartOasis(FanController fans)
    {
        var s = fans.Settings;
        bool laptop = System.Windows.Forms.SystemInformation.PowerStatus.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery;
        if (!s.OasisEnabled || (!laptop && s.OasisAddress == null)) return;
        try
        {
            var link = new OasisLink(s);
            if (s.OasisAddress != null) fans.AddOasis(link);
            link.Found += _ =>
            {
                fans.Save();
                try { BeginInvoke(() => fans.AddOasis(link)); } catch { }
            };
            fans.ChannelsChanged += () =>
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        _fanView?.Rebuild();
                        _rail.Invalidate();
                        SetupLogger();
                        _tray.ShowBalloonTip(4000, "Toast Temperatur", "XMG Oasis gefunden – Lüfter und Pumpe stehen jetzt im Reiter Lüfter.", ToolTipIcon.Info);
                    });
                }
                catch { }
            };
            link.Start();
        }
        catch (Exception ex) { ErrorLog.Write("XMG Oasis", ex); }
    }

    // ---------------------------------------------------------------------
    // Sensor-Auswahl
    // ---------------------------------------------------------------------
    internal static IEnumerable<ISensor> AllSensors(IHardware hw)
    {
        var list = hw.Sensors.Concat(hw.SubHardware.SelectMany(AllSensors));
        return DeltaSensor.For(hw) is ISensor d ? list.Append(d) : list;
    }

    internal static bool IsUsefulTemp(ISensor s) =>
        s is not DeltaSensor
        && s.SensorType == SensorType.Temperature
        && s.Value is float v && v > 1 && v < 125
        && !s.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase)
        && !s.Name.Contains("Limit", StringComparison.OrdinalIgnoreCase)
        && !s.Name.Contains("Warning", StringComparison.OrdinalIgnoreCase)
        && !s.Name.Contains("Critical", StringComparison.OrdinalIgnoreCase);

    internal static string Category(HardwareType t) => t switch
    {
        HardwareType.Cpu => "Prozessor",
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => "Grafikkarte",
        HardwareType.Motherboard or HardwareType.SuperIO => "Mainboard",
        HardwareType.Storage => "Laufwerk",
        HardwareType.Memory => "Arbeitsspeicher",
        HardwareType.Network => "Netzwerk",
        _ => t.ToString() switch
        {
            "Battery" => "Akku",
            "Psu" => "Netzteil",
            "Cooler" => "Kühlung",
            "EmbeddedController" => "Mainboard (EC)",
            var other => other,
        },
    };

    internal static int Order(HardwareType t) => t switch
    {
        HardwareType.Cpu => 0,
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => 1,
        HardwareType.Motherboard => 2,
        HardwareType.Memory => 3,
        HardwareType.Storage => 4,
        _ => 5,
    };

    /// Der "wichtigste" Sensor eines Bauteils für die Übersicht
    internal static ISensor PickMain(IHardware hw, List<ISensor> s)
    {
        string[] prefs = hw.HardwareType switch
        {
            HardwareType.Cpu => new[] { "Package", "Tctl/Tdie", "Tdie", "Tctl", "Core Average", "Core Max" },
            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => new[] { "GPU Core", "Core", "Edge" },
            HardwareType.Motherboard => new[] { "System", "Motherboard", "Mainboard", "PCH", "Chipset" },
            HardwareType.Storage => new[] { "Composite", "Temperature #1", "Temperature" },
            _ => Array.Empty<string>(),
        };
        foreach (var p in prefs)
        {
            var hit = s.FirstOrDefault(x => x.Name.Contains(p, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return s.MaxBy(x => x.Value ?? 0)!;
    }

    /// Die Gesamtauslastung eines Bauteils
    internal static ISensor? MainLoad(IHardware hw)
    {
        var loads = AllSensors(hw).Where(s => s.SensorType == SensorType.Load).ToList();
        if (loads.Count == 0) return null;
        string[] prefs = hw.HardwareType switch
        {
            HardwareType.Cpu => new[] { "CPU Total", "Total" },
            HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => new[] { "GPU Core", "D3D 3D", "Core" },
            HardwareType.Memory => new[] { "Memory" },
            HardwareType.Storage => new[] { "Total Activity", "Activity" },
            _ => Array.Empty<string>(),
        };
        foreach (var p in prefs)
        {
            var hit = loads.FirstOrDefault(x => x.Name.Equals(p, StringComparison.OrdinalIgnoreCase))
                      ?? loads.FirstOrDefault(x => x.Name.Contains(p, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return loads[0];
    }

    // ---------------------------------------------------------------------
    // Oberfläche aufbauen
    // ---------------------------------------------------------------------
    void BuildUi()
    {
        // Tray-Tooltip: CPU / GPU / Mainboard
        _heroes.Clear();
        foreach (var hw in _computer.Hardware.OrderBy(h => Order(h.HardwareType)))
        {
            string? shortName = hw.HardwareType switch
            {
                HardwareType.Cpu => "CPU",
                HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => "GPU",
                HardwareType.Motherboard => "Board",
                _ => null,
            };
            var temps = AllSensors(hw).Where(IsUsefulTemp).ToList();
            if (shortName != null && temps.Count > 0 && !_heroes.Any(h => h.Short == shortName))
                _heroes.Add((shortName, PickMain(hw, temps)));
        }

        _content.SuspendLayout();
        foreach (var c in _content.Controls.OfType<Label>().ToList()) c.Dispose();   // „Sensoren werden gesucht …“
        _dash = new DashboardView(_computer, _history, OpenPage, CreateBanner);
        _dash.OpenFans = () => BeginInvoke(() => ShowTab(1));
        _dashFrame = AddPage("Übersicht", _dash);
        _content.ResumeLayout();
        ShowTab(0);

        int total = _computer.Hardware.Sum(h => AllSensors(h).Count(s => s.Value.HasValue));
        Status($"{total} Werte gefunden");
    }

    /// Gelber Hinweis, wenn der Treiber für CPU/Mainboard fehlt (sonst null)
    Control? CreateBanner()
    {
        if (Driver.PawnIoInstalled) return null;
        var banner = new DriverBanner();
        banner.InstallClicked += async () =>
        {
            if (await Driver.InstallAsync(this))
            {
                var r = MessageBox.Show(this,
                    "PawnIO ist installiert. Toast Temperatur muss neu gestartet werden, damit CPU- und Mainboard-Werte erscheinen.\n\nJetzt neu starten?",
                    "Neustart", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (r == DialogResult.Yes) RestartApp();
            }
        };
        return banner;
    }

    /// Detailseite eines Bauteils öffnen
    void OpenPage(IHardware hw)
    {
        BeginInvoke(() =>
        {
            var old = _pageFrame;
            _page = new ComponentPage(_computer, hw, _history, ShowDashboard, PinSensor);
            _pageFrame = AddPage(Hw.Category(hw), _page);
            ShowTab(0);
            old?.Dispose();
        });
    }

    void ShowDashboard()
    {
        if (_pageFrame is not { } old) return;
        _page = null;
        _pageFrame = null;
        ShowTab(0);
        BeginInvoke(old.Dispose);   // der Zurück-Knopf gehört zur Seite: erst nach seinem Klick entfernen
    }

    void PinSensor(ISensor s)
    {
        _dash?.AddSensorTile(s);
        _tray.ShowBalloonTip(2500, "Angeheftet", $"„{Hw.SensorLabel(s)}“ ist jetzt in der Übersicht.", ToolTipIcon.Info);
    }

    /// Spalten der Aufzeichnung: alle Temperaturen, die Hauptauslastungen und die Lüfter
    void SetupLogger() => _logger.Setup(FillLogger);

    void FillLogger()
    {
        var keys = new Dictionary<string, string>();
        void Key(ISensor sensor, string header)
        {
            if (_keys == null) return;
            if (sensor == _keys.Cpu) keys["Cpu"] = header;
            if (sensor == _keys.Gpu) keys["Gpu"] = header;
            if (sensor == _keys.Hotspot) keys["Hotspot"] = header;
            if (sensor == _keys.Board) keys["Board"] = header;
            if (sensor == _keys.CpuLoad) keys["CpuLoad"] = header;
            if (sensor == _keys.GpuLoad) keys["GpuLoad"] = header;
        }
        foreach (var hw in _computer.Hardware.OrderBy(h => Order(h.HardwareType)))
        {
            string cat = Category(hw.HardwareType);
            foreach (var s in AllSensors(hw).Where(IsUsefulTemp))
            {
                var sensor = s;
                Key(sensor, _logger.Add($"{cat} {sensor.Name} [°C]", () => sensor.Value));
            }
            if (DeltaSensor.For(hw) is DeltaSensor dts)
                _logger.Add($"{cat} {dts.Name} [°C]", () => dts.Value);
            if (MainLoad(hw) is ISensor load)
                Key(load, _logger.Add($"{cat} Auslastung [%]", () => load.Value));
            foreach (var s in AllSensors(hw).Where(x => x.SensorType == SensorType.Power && x.Name.Contains("Package", StringComparison.OrdinalIgnoreCase)))
            {
                var sensor = s;
                string h = _logger.Add($"{cat} {sensor.Name} [W]", () => sensor.Value);
                if (hw.HardwareType == HardwareType.Cpu && !keys.ContainsKey("CpuPower")) keys["CpuPower"] = h;
            }
        }
        if (!keys.OrderBy(k => k.Key).SequenceEqual(AppSettings.Instance.LogKeys.OrderBy(k => k.Key)))
        {
            AppSettings.Instance.LogKeys = keys;
            AppSettings.Instance.Save();
        }
        if (_fans?.Laptop is TongfangLaptop lap)
        {
            _logger.Add("Laptop CPU-Lüfter [U/min]", () => lap.CpuRpm);
            _logger.Add("Laptop GPU-Lüfter [U/min]", () => lap.GpuRpm);
            _logger.Add("Laptop System-Lüfter [U/min]", () => lap.SysRpm);
        }
        if (_fans != null)
        {
            foreach (var ch in _fans.Channels)
            {
                var c = ch;
                if (c.Rpm != null) _logger.Add($"{c.DisplayName} [U/min]", () => c.Rpm?.Value);
                _logger.Add($"{c.DisplayName} [%]", () => c.Output >= 0 ? c.Output : c.Readback);
            }
        }
    }

    /// Programm neu starten (z. B. nach Treiber-Installation)
    void RestartApp() => RestartApp(tray: false);

    public void RestartApp(bool tray)
    {
        Program.StartSuccessor(tray);
        _exiting = true;
        Close();
    }

    // ---------------------------------------------------------------------
    // Messen, Regeln, Aufzeichnen: im Mess-Thread. Die Oberfläche schaut nur zu.
    // ---------------------------------------------------------------------
    volatile bool _uiReady;

    void StartLoop()
    {
        var fans = _fans;
        _loop = new SensorLoop(_computer) { NeedFast = true };
        if (fans != null) fans.IsStale = _loop.IsStale;
        _loop.Measured += () =>
        {
            // Energiesparmodus angekündigt, aber der PC ist gar nicht eingeschlafen (oder Windows meldet das Aufwachen nicht):
            // nach 2 Minuten wieder selbst regeln
            if (_suspended && Environment.TickCount64 - _suspendedAt > 120_000)
            {
                _suspended = false;
                ErrorLog.Write("Energiesparmodus ohne Aufwachen – Lüfterregelung läuft wieder");
                fans?.Resume();
                if (RgbSettingsAuto) _rgb?.StartOpenRgb();
            }
            fans?.Tick();
            _history.Record(_computer);
            _logger.Tick();
        };
        _loop.Alive += Waechter.Pulse;
        _loop.Ticked += () =>
        {
            // höchstens ein Auftrag in der Warteschlange: eine beschäftigte Oberfläche staut nichts auf
            if (!_uiReady || Interlocked.Exchange(ref _uiQueued, 1) == 1) return;
            try { BeginInvoke(() => { Interlocked.Exchange(ref _uiQueued, 0); UiTick(); }); }
            catch { Interlocked.Exchange(ref _uiQueued, 0); }
        };
        _loop.Start();
        if (fans != null) Waechter.Start(fans);
    }

    bool RgbSettingsAuto => _rgb is { Settings.OpenRgbAuto: true, Custom: true };

    /// Jede Sekunde, auch wenn keine Messung ankommt
    void Heartbeat()
    {
        if (_loop is not { } loop) return;
        loop.Hidden = !Visible || WindowState == FormWindowState.Minimized;
        loop.NeedFast = _fans is { Channels.Count: > 0 } f && (f.Profile != FanProfile.Bios || f.Calibrating)
                        || (_analysis?.TestRunning ?? false) || AppSettings.Instance.OverlayEnabled;
        if (_fans is { Channels.Count: > 0, Released: false } x && x.SecondsSinceTick is > 5 and var s)
        {
            Status($"⚠ Seit {s:0} s keine Messung – ein Sensor antwortet nicht");
            _rail.Invalidate();
        }
    }

    void UiTick()
    {
        if (_suspended || _exiting || IsDisposed) return;
        try
        {
            var fans = _fans;
            // Nur zeichnen, wenn man es sieht – Messen und Regeln laufen immer weiter
            RefreshPage();

            // Automatischer Profilwechsel (Spiele / Zeitplan)
            if (fans is { Channels.Count: > 0 })
            {
                try
                {
                    if (_auto.Update(fans) is string msg)
                    {
                        _fanView?.SyncProfile();
                        UpdateTrayMenu();
                        if (fans.Settings.AutoNotify) _tray.ShowBalloonTip(4000, "Toast Temperatur", msg, ToolTipIcon.Info);
                    }
                }
                catch (Exception aex) { ErrorLog.Write("Profil-Automatik", aex); }
            }

            string prof = fans != null && fans.Channels.Count > 0
                ? $"  ·  Lüfter: {Profiles.Get(fans.Profile).Title}{(fans.Override != null ? " (automatisch)" : "")}" : "";
            string rec = _logger.Enabled ? (_logger.LastError != null ? "  ·  ⚠ Aufzeichnung: " + _logger.LastError : "  ·  Aufzeichnung läuft") : "";
            Status($"Live {DateTime.Now:HH:mm:ss}{prof}{rec}");

            // Warnungen, Temperatur im Symbol, Overlay
            if (_keys != null)
            {
                try { _warn.Check(_keys, fans, _tray); } catch (Exception wex) { ErrorLog.Write("Warnungen", wex); }
                // Symbol im Infobereich: kann kurz fehlschlagen (z. B. Explorer startet neu) – dann beim nächsten Mal
                try
                {
                    if (AppSettings.Instance.TrayShowTemp)
                    {
                        var ic = TrayIconPainter.Render(_keys.Value(AppSettings.Instance.TrayTempSource), Icon ?? SystemIcons.Application);
                        if (ic != null) _tray.Icon = ic;
                    }
                    else if (_tray.Icon != Icon) _tray.Icon = Icon ?? SystemIcons.Application;
                }
                catch { }
            }
            if (_overlay is { IsDisposed: false }) _overlay.Invalidate();
            if (_rgb is { } rgb && Interlocked.Exchange(ref _rgbBusy, 1) == 0)
                // spricht mit USB-Geräten: nicht im Fenster-Thread
                Task.Run(() =>
                {
                    try { rgb.TickTemperature(); } catch (Exception rex) { ErrorLog.Write("RGB", rex); }
                    finally { Interlocked.Exchange(ref _rgbBusy, 0); }
                });
            try { _analysis?.Tick(_tab == 3 && Visible && WindowState != FormWindowState.Minimized); }
            catch (Exception tex) { ErrorLog.Write("Kühlungs-Test", tex); }

            // Tooltip im Infobereich: wichtigste Temperaturen
            string tip = string.Join("  ", _heroes.Select(h => $"{h.Short} {h.Sensor.Value:0}°"));
            tip = string.IsNullOrEmpty(tip) ? "Toast Temperatur" : tip;
            tip = tip.Length > 63 ? tip[..63] : tip;
            try { if (_tray.Text != tip) _tray.Text = tip; } catch { }
        }
        catch (Exception ex)
        {
            Status("Fehler: " + ex.Message);
            if (ex.Message != _lastError) ErrorLog.Write("Aktualisierung", ex);   // gleiche Meldung nur einmal
            _lastError = ex.Message;
        }
    }

    int _rgbBusy;
}

// ---------------------------------------------------------------------------
// Abschnitts-Überschrift mit farbigem Balken
// ---------------------------------------------------------------------------
sealed class SectionHeader : Control
{
    Font HeadFont => Dpi.F("Segoe UI Semibold", 12f, this);
    readonly Color? _accent;

    public SectionHeader(string text, Color? accent)
    {
        Text = text;
        _accent = accent;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Background;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = Dpi.K(this);
        g.Clear(Theme.Background);
        int x = 0;
        if (_accent is Color a)
        {
            using var b = new SolidBrush(a);
            g.FillRectangle(b, 0, (int)(Height * 0.28f), (int)(4 * k), (int)(Height * 0.5f));
            x = (int)(12 * k);
        }
        TextRenderer.DrawText(g, Text, HeadFont, new Rectangle(x, 0, Width - x, Height), Theme.Text,
            TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        using var line = new Pen(Theme.Border);
        g.DrawLine(line, 0, Height - 1, Width, Height - 1);
    }
}

// ---------------------------------------------------------------------------
// Fußzeile: Farblegende links, Status rechts
// ---------------------------------------------------------------------------
sealed class LegendBar : Control
{
    string _status = "Sensoren werden gesucht …";
    public string Status { get => _status; set { if (_status == value) return; bool same = _status.Length == value.Length; _status = value; if (same && _statusWidth > 0) Invalidate(new Rectangle(Width - _statusWidth, 1, _statusWidth, Height)); else Invalidate(); } }
    int _statusWidth;   // gleich langer Text (nur die Uhrzeit läuft): nur dieses Stück neu zeichnen

    public LegendBar()
    {
        BackColor = Theme.Background;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float k = Dpi.K(this);
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var line = new Pen(Theme.Border)) g.DrawLine(line, 0, 0, Width, 0);
        var font = Dpi.F("Segoe UI", 8.5f, this);
        const TextFormatFlags f = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        int pad = (int)(18 * k);

        // Der Status geht vor: die Legende zeigt nur, was daneben noch ganz hineinpasst
        int sw = Math.Min(Width - 2 * pad, Ui.TextWidth(g, _status, font) + (int)(4 * k));
        _statusWidth = Math.Min(Width, sw + pad + (int)(8 * k));
        TextRenderer.DrawText(g, _status, font, new Rectangle(Width - pad - sw, 0, sw, Height), _status.Contains('⚠') ? Theme.Warm : Theme.Muted, f | TextFormatFlags.Right);

        var d = TempScales.Get("default");
        var items = new (Color C, string T)[]
        {
            (Theme.Cool, $"unter {d.Normal:0} °C"), (Theme.Ok, $"{d.Normal:0}–{d.Warm:0} °C"),
            (Theme.Warm, $"{d.Warm:0}–{d.Hot:0} °C"), (Theme.Hot, $"über {d.Hot:0} °C"),
        };
        int x = pad, r = (int)(8 * k);
        int total = items.Sum(i => r + (int)(20 * k) + Ui.TextWidth(g, i.T, font));
        if (x + total > Width - pad - sw - (int)(12 * k)) return;
        foreach (var (c, t) in items)
        {
            using (var b = new SolidBrush(c)) g.FillEllipse(b, x, (Height - r) / 2, r, r);
            x += r + (int)(6 * k);
            int w = Ui.TextWidth(g, t, font);
            TextRenderer.DrawText(g, t, font, new Rectangle(x, 0, w + 2, Height), Theme.Muted, f | TextFormatFlags.Left);
            x += w + (int)(14 * k);
        }
    }
}
