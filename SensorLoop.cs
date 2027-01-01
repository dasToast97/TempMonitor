using System.Collections.Concurrent;
using System.Diagnostics;
using LibreHardwareMonitor.Hardware;

namespace TempMonitor;

// ===========================================================================
// Messen und Regeln in eigenen Threads – unabhängig von der Oberfläche.
//   Kern:    CPU, Mainboard, sonstige Sensoren + Lüfterregelung + Verlauf + Aufzeichnung (jede Sekunde)
//   Grafik:  Grafikkarte (ein hängender Grafiktreiber hält die Regelung nicht mehr auf)
//   Langsam: Laufwerke, Netzwerk, Arbeitsspeicher, Akku, Netzteil (seltener, dürfen auch mal dauern)
// Früher lief alles nacheinander am Takt des Fensters: eine aufwachende Festplatte konnte die Lüfter aufhalten.
// ===========================================================================
sealed class SensorLoop : IDisposable
{
    readonly IComputer _computer;
    readonly UpdateVisitor _visitor = new();
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<IHardware, long> _seen = new();
    readonly ConcurrentDictionary<string, DateTime> _logged = new();

    public volatile bool Hidden, NeedFast;
    /// Läuft nach jedem Messen im Kern-Thread (Lüfter, Verlauf, Aufzeichnung)
    public event Action? Measured;
    /// Danach, für die Anzeige
    public event Action? Ticked;
    /// Lebenszeichen nach jedem vollständigen Durchlauf
    public event Action? Alive;

    public SensorLoop(IComputer computer) => _computer = computer;

    enum Lane { Core, Gpu, Slow }

    static Lane LaneOf(HardwareType t) => t switch
    {
        HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel => Lane.Gpu,
        HardwareType.Storage or HardwareType.Network or HardwareType.Memory => Lane.Slow,
        _ when t.ToString() is "Battery" or "Psu" => Lane.Slow,
        _ => Lane.Core,
    };

    public void Start()
    {
        Spawn("Messen + Lüfter", ThreadPriority.AboveNormal, Core);
        Spawn("Messen Grafik", ThreadPriority.Normal, () => Side(Lane.Gpu));
        Spawn("Messen langsam", ThreadPriority.BelowNormal, () => Side(Lane.Slow));
    }

    readonly List<Thread> _threads = new();
    void Spawn(string name, ThreadPriority prio, Action body)
    {
        var t = new Thread(() => { try { body(); } catch (Exception ex) { ErrorLog.Write(name, ex); } }) { IsBackground = true, Name = name, Priority = prio };
        _threads.Add(t);
        t.Start();
    }

    /// Seit mehr als 8 Sekunden keine neuen Werte von diesem Bauteil?
    public bool IsStale(IHardware hw)
    {
        while (hw.Parent != null) hw = hw.Parent;
        if (LaneOf(hw.HardwareType) == Lane.Slow) return false;
        return _seen.TryGetValue(hw, out var t) && Environment.TickCount64 - t > 8000;
    }

    /// Alle Bauteile einer Spur lesen. Ein Fehler bei einem Bauteil hält die übrigen nicht auf.
    void Read(Lane lane)
    {
        foreach (var hw in _computer.Hardware.ToArray())
        {
            if (LaneOf(hw.HardwareType) != lane) continue;
            try
            {
                if (lane == Lane.Gpu) { lock (FanController.GpuGate) hw.Accept(_visitor); }
                else hw.Accept(_visitor);
                _seen[hw] = Environment.TickCount64;
            }
            catch (Exception ex)
            {
                var now = DateTime.Now;
                if (_logged.TryGetValue(hw.Name, out var last) && (now - last).TotalMinutes < 10) continue;
                _logged[hw.Name] = now;
                ErrorLog.Write($"Messen: {hw.Name}", ex);
            }
        }
    }

    int Interval(Lane lane)
    {
        bool save = AppSettings.Instance.PowerSave;
        if (lane == Lane.Slow) return !save ? 1000 : Hidden ? 10000 : 3000;
        return save && Hidden && !NeedFast ? 2000 : 1000;
    }

    /// Gleichmäßiger Takt: die Zeit fürs Messen zählt mit, verpasste Takte werden nicht nachgeholt.
    /// Wechselt die Anzeige von verborgen auf sichtbar, geht es sofort weiter.
    void Pace(Lane lane, long begun)
    {
        while (!_stop.IsCancellationRequested)
        {
            long left = begun + Interval(lane) - Environment.TickCount64;
            if (left <= 0) return;
            _stop.Token.WaitHandle.WaitOne((int)Math.Min(left, 250));
        }
    }

    void Side(Lane lane)
    {
        while (!_stop.IsCancellationRequested)
        {
            long t = Environment.TickCount64;
            Read(lane);
            Pace(lane, t);
        }
    }

    void Core()
    {
        while (!_stop.IsCancellationRequested)
        {
            long t = Environment.TickCount64;
            Read(Lane.Core);
            try { Measured?.Invoke(); } catch (Exception ex) { ErrorLog.Write("Regelung", ex); }
            try { Alive?.Invoke(); } catch { }
            try { Ticked?.Invoke(); } catch { }
            Pace(Lane.Core, t);
        }
    }

    /// Anhalten und kurz warten – erst danach dürfen die Sensoren geschlossen werden. false = ein Gerät antwortet nicht
    public bool Stop(int waitMs = 3000)
    {
        _stop.Cancel();
        long until = Environment.TickCount64 + waitMs;
        return _threads.All(t => t.Join((int)Math.Max(1, until - Environment.TickCount64)));
    }

    public void Dispose() => Stop();
}

// ===========================================================================
// Wächter: zwei Ebenen, die unabhängig von der Regelung laufen
//  1. Thread im Programm: kommt 12 s lang kein Regel-Durchlauf, alle Lüfter direkt auf sichere Leistung
//  2. Zweiter Prozess (gleiche exe mit /waechter): stürzt Toast Temperatur ab, wird es hart beendet oder hängt
//     es länger als 30 s, startet er es neu – beim Start gehen die Lüfter sofort auf sichere Leistung.
//     Gelingt das nicht (3 Abstürze in 15 Minuten), stellt er die Lüfter selbst fest auf sichere Leistung.
// ===========================================================================
static class Waechter
{
    const string Arg = "/waechter";
    public const string ArgRestarted = "/nachabsturz";
    static EventWaitHandle? _pulse, _end;
    static string HistoryPath => Path.Combine(AppPaths.Config, "waechter.log");

    static string PulseName(int pid) => $"TempMonitor_Puls_{pid}";
    static string EndName(int pid) => $"TempMonitor_Ende_{pid}";

    /// Im Hauptprogramm: beide Ebenen starten
    public static void Start(FanController fans)
    {
        new Thread(() =>
        {
            bool acted = false;
            while (true)
            {
                Thread.Sleep(2000);
                if (fans.Released) { acted = false; continue; }   // Energiesparmodus oder Beenden: BIOS regelt
                double s = fans.SecondsSinceTick;
                if (s < 12) { acted = false; continue; }
                if (!acted) ErrorLog.Write($"Wächter: seit {s:0} s keine Regelung – Lüfter auf sichere Leistung");
                acted = true;
                fans.Panic();
            }
        }) { IsBackground = true, Name = "Wächter", Priority = ThreadPriority.AboveNormal }.Start();

        if (!fans.Settings.Watchdog || _pulse != null || Debugger.IsAttached) return;
        try
        {
            int pid = Environment.ProcessId;
            _pulse = new EventWaitHandle(false, EventResetMode.AutoReset, PulseName(pid));
            _end = new EventWaitHandle(false, EventResetMode.ManualReset, EndName(pid));
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            using var p = Process.Start(new ProcessStartInfo(exe, $"{Arg} {pid}") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex) { ErrorLog.Write("Wächter starten", ex); _pulse = null; }
    }

    public static bool Running => _pulse != null;

    /// Lebenszeichen nach jedem Regel-Durchlauf
    public static void Pulse() { try { _pulse?.Set(); } catch { } }

    /// Gewollt beendet: der zweite Prozess soll sich sofort verabschieden
    public static void Finish() { try { _end?.Set(); } catch { } }

    /// Zweiter Prozess. true = dieser Aufruf war der Wächter, das Hauptprogramm soll nicht starten.
    public static bool RunIfAsked(string[] args)
    {
        int i = Array.FindIndex(args, a => a.Equals(Arg, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out int pid))
        {
            try { Guard(pid); } catch (Exception ex) { ErrorLog.Write("Wächter", ex); }
        }
        return true;
    }

    static void Guard(int pid)
    {
        if (!EventWaitHandle.TryOpenExisting(PulseName(pid), out var pulse) || !EventWaitHandle.TryOpenExisting(EndName(pid), out var end)) return;
        using var main = Process.GetProcessById(pid);
        int missed = 0;
        while (true)
        {
            if (end.WaitOne(0)) return;
            bool alive = pulse.WaitOne(1000);
            if (end.WaitOne(0)) return;
            if (main.HasExited)
            {
                // Beim Beenden kann das Signal einen Moment später sichtbar werden als das Prozess-Ende
                if (end.WaitOne(500)) return;
                ErrorLog.Write("Wächter: Toast Temperatur wurde unerwartet beendet");
                break;
            }
            missed = alive ? 0 : missed + 1;
            if (missed < 30) continue;   // zählt Takte statt Uhrzeit – Energiesparmodus löst nichts aus
            ErrorLog.Write("Wächter: seit 30 s kein Lebenszeichen – beende und starte neu");
            try { main.Kill(); main.WaitForExit(5000); } catch { }
            break;
        }
        pulse.Dispose();
        end.Dispose();
        if (SetupRunning()) return;   // Update/Neuinstallation: das Setup hat das Programm beendet und startet es selbst

        if (MayRestart())
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            using var p = Process.Start(new ProcessStartInfo(exe, $"/tray {ArgRestarted}") { UseShellExecute = false });
            if (p != null) return;
        }
        if (File.Exists(FanSession.FilePath)) SafeFans();   // nur nötig, wenn Toast Temperatur die Lüfter in der Hand hatte
    }

    static bool SetupRunning()
    {
        try
        {
            foreach (var p in Process.GetProcesses())
                using (p)
                    if (p.ProcessName.Contains("TempMonitor-Setup", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { }
        return false;
    }

    /// Höchstens 3 Neustarts in 15 Minuten, damit sich kein Absturz endlos wiederholt
    static bool MayRestart()
    {
        try
        {
            var now = DateTime.UtcNow;
            var old = File.Exists(HistoryPath) ? File.ReadAllLines(HistoryPath) : Array.Empty<string>();
            var recent = old.Select(l => DateTime.TryParse(l, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : default)
                            .Where(d => now - d < TimeSpan.FromMinutes(15)).ToList();
            if (recent.Count >= 3) { ErrorLog.Write("Wächter: 3 Neustarts in 15 Minuten – kein weiterer Versuch"); return false; }
            recent.Add(now);
            File.WriteAllLines(HistoryPath, recent.Select(d => d.ToString("o")));
            return true;
        }
        catch { return true; }
    }

    /// Letzte Stufe: ohne Hauptprogramm alle steuerbaren Lüfter fest auf sichere Leistung stellen
    static void SafeFans()
    {
        try
        {
            // Mainboard zuerst und einzeln: ein Fehler im Grafiktreiber darf die Mainboard-Lüfter nicht verhindern
            var c = new Computer();
            c.Open();
            try { c.IsMotherboardEnabled = true; } catch (Exception ex) { ErrorLog.Write("Wächter: Mainboard", ex); }
            try { c.IsGpuEnabled = true; } catch (Exception ex) { ErrorLog.Write("Wächter: Grafikkarte", ex); }
            foreach (var hw in c.Hardware.ToArray()) try { hw.Accept(new UpdateVisitor()); } catch { }
            int n = 0;
            foreach (var hw in c.Hardware)
            {
                bool gpu = hw.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel;
                foreach (var s in MainForm.AllSensors(hw).Where(x => x.SensorType == SensorType.Control && x.Control != null))
                    try { s.Control.SetSoftware(gpu ? 70 : 100); n++; } catch { }
            }
            // Bewusst nicht schließen: das würde die Werte wieder zurücksetzen
            ErrorLog.Write($"Wächter: {n} Lüfter fest auf sichere Leistung gestellt, bis der PC neu startet");
        }
        catch (Exception ex) { ErrorLog.Write("Wächter: Lüfter sichern", ex); }
    }
}
