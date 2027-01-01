using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TempMonitor;

// ===========================================================================
// Allgemeine Einstellungen (%AppData%\TempMonitor\app.json)
// ===========================================================================
sealed class AppSettings
{
    public bool LogEnabled { get; set; } = true;
    public int LogIntervalSeconds { get; set; } = 5;
    public bool CloseHintShown { get; set; }
    /// Sparmodus: Laufwerke/Netzwerk seltener abfragen, im Hintergrund weniger oft messen
    public bool PowerSave { get; set; } = true;
    /// Jede Minute nach Updates suchen (beim Start wird immer gesucht)
    public bool AutoUpdateCheck { get; set; } = true;
    /// Erinnerung an Staub/Wärmeleitpaste, wenn die Temperaturen unter Last über Tage steigen
    public bool CareReminder { get; set; } = true;
    public DateTime CareLast { get; set; }
    public DateTime CareChecked { get; set; }
    /// Analyse → Verlauf: zuletzt gewählter Zeitraum (0 = letzte 15 Minuten … )
    public int HistoryRange { get; set; } = 1;
    /// Einstellungen: erweiterte Abschnitte aufgeklappt
    public bool SettingsAdvanced { get; set; }
    /// Eigene Speicherorte (leer = Standard)
    public string DataFolder { get; set; } = "";
    public string ExportFolder { get; set; } = "";

    // ----- Warnungen (Windows-Benachrichtigung) -----
    public bool WarnEnabled { get; set; } = true;
    public float WarnCpu { get; set; } = 90f;
    public float WarnGpu { get; set; } = 85f;
    public float WarnHotspot { get; set; } = 100f;
    public float WarnBoard { get; set; } = 70f;
    public bool WarnFanStop { get; set; } = true;
    public bool WarnSsd { get; set; } = true;
    public int WarnCooldownMinutes { get; set; } = 10;

    // ----- Infobereich & Overlay -----
    public bool TrayShowTemp { get; set; } = true;
    public string TrayTempSource { get; set; } = "CPU";   // CPU, GPU, Hotspot, Max
    public bool OverlayEnabled { get; set; }
    public int OverlayX { get; set; } = -1;
    public int OverlayY { get; set; } = -1;
    public int OverlayOpacity { get; set; } = 85;
    /// Overlay: angezeigte Werte in Reihenfolge (leer = Standard), Größe in %, eigene Namen
    public List<string> OverlayItems { get; set; } = new();
    public int OverlayScale { get; set; } = 100;
    /// Temperatur-Farben: Grenzen je Bauteil (leer = Standard) und die vier Farben (leer = Standard)
    public Dictionary<string, TempScale> TempScales { get; set; } = new();
    public List<int> TempColors { get; set; } = new();
    public Dictionary<string, string> OverlayNames { get; set; } = new();

    /// Welche CSV-Spalte welcher Hauptwert ist (Cpu, Gpu, Hotspot, Board, CpuLoad, GpuLoad, CpuPower)
    public Dictionary<string, string> LogKeys { get; set; } = new();
    /// Im Verlauf angehakte Werte
    public List<string> HistorySeries { get; set; } = new();

    static readonly string FilePath = Path.Combine(
        AppPaths.Config, "app.json");

    public static AppSettings Instance { get; } = Load();

    static AppSettings Load()
    {
        try
        {
            if (SafeFile.ReadJson<AppSettings>(FilePath) is string json)
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new();
        }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            SafeFile.Write(FilePath, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}

// ===========================================================================
// Temperatur-Farben: ab welcher Temperatur „normal“, „warm“, „heiß“ – je Bauteil einstellbar
// ===========================================================================
sealed class TempScale
{
    public float Normal { get; set; }
    public float Warm { get; set; }
    public float Hot { get; set; }
}

static class TempScales
{
    public static readonly (string Key, string Name, float Normal, float Warm, float Hot)[] Defs =
    {
        ("default", "Allgemein", 50, 70, 85),
        ("cpu", "Prozessor", 50, 70, 85),
        ("gpu", "Grafikkarte", 50, 70, 85),
        ("hotspot", "GPU-Hot-Spot / Speicher", 60, 85, 100),
        ("delta", "GPU ΔT Hot Spot − Kern", 10, 20, 30),
        ("board", "Mainboard", 40, 55, 70),
        ("ssd", "SSD / Laufwerke", 40, 55, 70),
        ("ram", "Arbeitsspeicher", 45, 60, 75),
    };
    public static readonly int[] DefaultColors =
    {
        System.Drawing.Color.FromArgb(74, 222, 128).ToArgb(), System.Drawing.Color.FromArgb(250, 204, 21).ToArgb(),
        System.Drawing.Color.FromArgb(251, 146, 60).ToArgb(), System.Drawing.Color.FromArgb(248, 113, 113).ToArgb(),
    };
    public static readonly string[] LevelNames = { "Kühl", "Normal", "Warm", "Heiß" };

    public static TempScale Get(string key)
    {
        if (AppSettings.Instance.TempScales.TryGetValue(key, out var s)) return s;
        var d = Defs.FirstOrDefault(x => x.Key == key);
        if (d.Key == null) d = Defs[0];
        return new TempScale { Normal = d.Normal, Warm = d.Warm, Hot = d.Hot };
    }

    /// Einstellbare Grenzen (legt einen eigenen Eintrag an)
    public static TempScale Edit(string key)
    {
        var all = AppSettings.Instance.TempScales;
        if (!all.TryGetValue(key, out var s)) { s = Get(key); all[key] = s; }
        return s;
    }

    public static int Level(float t, string key)
    {
        var s = Get(key);
        return t < s.Normal ? 0 : t < s.Warm ? 1 : t < s.Hot ? 2 : 3;
    }

    public static System.Drawing.Color Color(int level)
    {
        var c = AppSettings.Instance.TempColors;
        return System.Drawing.Color.FromArgb(c.Count == 4 ? c[level] : DefaultColors[level]);
    }

    /// Welche Grenzen für diesen Sensor gelten
    public static string KeyFor(LibreHardwareMonitor.Hardware.ISensor? s)
    {
        if (s == null) return "default";
        if (s is DeltaSensor) return "delta";
        string n = s.Name;
        bool gpu = s.Hardware.HardwareType is LibreHardwareMonitor.Hardware.HardwareType.GpuAmd
            or LibreHardwareMonitor.Hardware.HardwareType.GpuNvidia or LibreHardwareMonitor.Hardware.HardwareType.GpuIntel;
        if (gpu && (n.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase) || n.Contains("Hotspot", StringComparison.OrdinalIgnoreCase)
                    || n.Contains("Junction", StringComparison.OrdinalIgnoreCase) || n.Contains("Memory", StringComparison.OrdinalIgnoreCase)))
            return "hotspot";
        return s.Hardware.HardwareType switch
        {
            LibreHardwareMonitor.Hardware.HardwareType.Cpu => "cpu",
            _ when gpu => "gpu",
            LibreHardwareMonitor.Hardware.HardwareType.Motherboard or LibreHardwareMonitor.Hardware.HardwareType.SuperIO => "board",
            LibreHardwareMonitor.Hardware.HardwareType.Storage => "ssd",
            LibreHardwareMonitor.Hardware.HardwareType.Memory => "ram",
            _ => "default",
        };
    }
}

// ===========================================================================
// Speicherorte: Einstellungen & Protokolle (Standard %AppData%\TempMonitor, umstellbar über eine
// Verweis-Datei, die immer am Standardort liegt)
// ===========================================================================
static class AppPaths
{
#if DEMO
    /// Tests arbeiten in einem eigenen Ordner und fassen die echten Einstellungen nie an
    public static readonly string Default = Environment.GetEnvironmentVariable("TOAST_TEST_ORDNER") is { Length: > 0 } t ? t :
#else
    public static readonly string Default =
#endif
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TempMonitor");
    static readonly string Pointer = Path.Combine(Default, "speicherort.txt");
    public static readonly string Config = Resolve();

    static string Resolve()
    {
        try
        {
            if (File.Exists(Pointer) && File.ReadAllText(Pointer).Trim() is { Length: > 0 } p)
            {
                Directory.CreateDirectory(p);
                return p;
            }
        }
        catch { }   // Laufwerk fehlt o. ä. -> Standard
        return Default;
    }

    /// Ordner für Diagnose-Paket und Sicherungen (Standard: Desktop bzw. Dokumente)
    public static string Export(bool desktop) => AppSettings.Instance.ExportFolder is { Length: > 0 } f && Directory.Exists(f) ? f
        : Environment.GetFolderPath(desktop ? Environment.SpecialFolder.DesktopDirectory : Environment.SpecialFolder.MyDocuments);

    /// Einstellungen & Protokolle an einen neuen Ort kopieren und den Verweis setzen (wirksam nach Neustart)
    public static void MoveConfig(string target)
    {
        target = Path.GetFullPath(target);
        Directory.CreateDirectory(target);
        string test = Path.Combine(target, ".schreibtest");
        File.WriteAllText(test, "ok");
        File.Delete(test);
        SafeFile.Frozen = true;   // ab jetzt nichts mehr an den alten Ort schreiben
        foreach (var f in Directory.GetFiles(Config))
        {
            if (Path.GetFileName(f).Equals("speicherort.txt", StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Copy(f, Path.Combine(target, Path.GetFileName(f)), true); } catch { }
        }
        Directory.CreateDirectory(Default);
        if (string.Equals(target.TrimEnd('\\'), Default.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) File.Delete(Pointer);
        else File.WriteAllText(Pointer, target);
    }
}

// ===========================================================================
// Aufzeichnung: eine CSV-Datei pro Tag in "Dokumente\Toast Temperatur"
// (Semikolon + deutsches Komma -> öffnet sich direkt sauber in Excel)
// ===========================================================================
sealed class DataLogger
{
    public static readonly string DefaultFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Toast Temperatur");
    /// Speicherort der Aufzeichnungen (in den Einstellungen änderbar)
    public static string Folder => AppSettings.Instance.DataFolder is { Length: > 0 } f ? f : DefaultFolder;

    static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");

    readonly List<(string Header, Func<float?> Value)> _columns = new();
    DateTime _last = DateTime.MinValue;
    string? _currentFile;
    string _headerLine = "";
    string? _writtenHeader;

    public string? LastError { get; private set; }
    public bool Enabled => AppSettings.Instance.LogEnabled;

    // Spalten ändert die Oberfläche, geschrieben wird im Mess-Thread
    readonly object _gate = new();
    /// Spalten in einem Rutsch neu festlegen
    public void Setup(Action fill) { lock (_gate) { _columns.Clear(); _headerLine = ""; fill(); } }

    public string Add(string header, Func<float?> value)
    {
        // Doppelte Spaltennamen eindeutig machen
        string h = header.Replace(";", ",");
        int n = 2;
        while (_columns.Any(c => c.Header == h)) h = $"{header} ({n++})";
        _columns.Add((h, value));
        _headerLine = "Zeit;" + string.Join(";", _columns.Select(c => c.Header));
        return h;
    }

    /// Wird jede Sekunde aufgerufen; schreibt im eingestellten Abstand
    public void Tick()
    {
        lock (_gate) Write();
    }

    void Write()
    {
        if (!Enabled || _columns.Count == 0) return;
        var now = DateTime.Now;
        if ((now - _last).TotalSeconds < Math.Max(1, AppSettings.Instance.LogIntervalSeconds)) return;
        _last = now;

        try
        {
            Directory.CreateDirectory(Folder);
            string file = Path.Combine(Folder, $"Toast-Temperatur_{now:yyyy-MM-dd}.csv");

            if (file != _currentFile)
            {
                _currentFile = file;
                // Zuletzt geschriebene Kopfzeile dieser Datei (nach einem Neustart weiterschreiben)
                _writtenHeader = File.Exists(file)
                    ? File.ReadLines(file).Select(l => l.TrimStart('\uFEFF')).LastOrDefault(l => l.StartsWith("Zeit;"))
                    : null;
            }
            // Neue Datei oder geänderte Spalten (z. B. Sensor kam während des Tages dazu): Kopfzeile schreiben,
            // damit die Werte nicht in die falsche Spalte rutschen
            if (_writtenHeader != _headerLine)
            {
                if (File.Exists(file)) File.AppendAllText(file, Environment.NewLine, Encoding.UTF8);
                File.AppendAllText(file, _headerLine + Environment.NewLine, new UTF8Encoding(true));
                _writtenHeader = _headerLine;
            }

            var sb = new StringBuilder(now.ToString("dd.MM.yyyy HH:mm:ss", De));
            foreach (var (_, value) in _columns)
            {
                sb.Append(';');
                if (value() is float v && !float.IsNaN(v)) sb.Append(v.ToString("0.0", De));
            }
            sb.AppendLine();
            File.AppendAllText(file, sb.ToString(), Encoding.UTF8);
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    public static void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Folder}\"") { UseShellExecute = true });
        }
        catch { }
    }
}

// ===========================================================================
// Autostart über die Aufgabenplanung (startet mit Adminrechten, ohne UAC-Abfrage,
// unsichtbar im Infobereich)
// ===========================================================================
static class Autostart
{
    const string TaskName = "TempMonitor";

    static int Run(string file, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (p == null) return -1;
            p.WaitForExit(15000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch { return -1; }
    }

    public static bool IsEnabled => Run("schtasks.exe", $"/Query /TN \"{TaskName}\"") == 0;

    public static bool Enable()
    {
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        int r = Run("schtasks.exe",
            $"/Create /F /TN \"{TaskName}\" /TR \"\\\"{exe}\\\" /tray\" /SC ONLOGON /RL HIGHEST");
        if (r != 0) return false;
        // Kein 72-Stunden-Zeitlimit, auch im Akkubetrieb laufen lassen
        Run("powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -Command \"$s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit 0 " +
            $"-AllowStartIfOnBatteries -DontStopIfGoingOnBatteries; Set-ScheduledTask -TaskName '{TaskName}' -Settings $s\"");
        return true;
    }

    public static bool Disable() => Run("schtasks.exe", $"/Delete /F /TN \"{TaskName}\"") == 0;
}

// ===========================================================================
// Zweiter Start -> vorhandenes Fenster nach vorne holen
// ===========================================================================
static class SingleInstance
{
    const string EventName = "TempMonitor_ShowWindow";

    /// Vom zweiten Start aufgerufen: dem laufenden Programm Bescheid geben
    public static void SignalFirst()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(EventName);
            ev.Set();
        }
        catch { }
    }

    /// Im laufenden Programm: auf Signal warten und dann das Fenster zeigen
    public static void Listen(Action onShow)
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        var t = new Thread(() =>
        {
            while (true)
            {
                ev.WaitOne();
                onShow();
            }
        }) { IsBackground = true, Name = "SingleInstanceListener" };
        t.Start();
    }
}

// ===========================================================================
// Dunkles Windows-Design für Scrollbalken, Listen und Titelleiste
// ===========================================================================
static class DarkMode
{
    [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string? pszSubIdList);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// Scrollbalken / Listen eines Steuerelements dunkel darstellen
    public static void Use(Control c)
    {
        void Apply() { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { } }
        if (c.IsHandleCreated) Apply();
        c.HandleCreated += (_, _) => Apply();
    }

    /// Dunkle Titelleiste (Windows 10 ab 1809 / Windows 11)
    public static void TitleBar(Form f)
    {
        void Apply()
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(f.Handle, 20, ref on, sizeof(int)) != 0)
                    DwmSetWindowAttribute(f.Handle, 19, ref on, sizeof(int));
            }
            catch { }
        }
        if (f.IsHandleCreated) Apply();
        f.HandleCreated += (_, _) => Apply();
    }

    /// Nur senkrecht scrollen – nie waagerecht
    public static void NoHorizontalScroll(ScrollableControl p)
    {
        p.AutoScroll = false;
        p.HorizontalScroll.Maximum = 0;
        p.HorizontalScroll.Enabled = false;
        p.HorizontalScroll.Visible = false;
        p.AutoScroll = true;
    }

    /// Nutzbare Breite für Elemente über die ganze Breite (Platz für den Scrollbalken freihalten)
    public static int FullWidth(ScrollableControl p, int extra) =>
        Math.Max(100, p.ClientSize.Width - p.Padding.Horizontal - extra
                      - (p.VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth));
}
