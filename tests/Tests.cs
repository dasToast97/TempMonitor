using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LibreHardwareMonitor.Hardware;

namespace TempMonitor;

// ===========================================================================
// Kleine Testsammlung ohne Zusatzpakete. Jede Prüfung ist eine Methode, die bei einem Fehler eine Ausnahme wirft.
// Die Zeit der Lüftersteuerung wird dabei von Hand vorgestellt (Uhr.Test) – Minuten dauern so Millisekunden.
// ===========================================================================
static class Tests
{
    static int Main(string[] args)
    {
        string dir = Path.Combine(Path.GetTempPath(), "toast-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("TOAST_TEST_ORDNER", dir);
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });

        var tests = new (string Name, Action Run)[]
        {
            ("Notkühlung greift, hält mit Nachlauf und endet wieder", FanTests.Emergency),
            ("Notkühlung erreicht auch Lüfter, die nicht auf das Bauteil achten", FanTests.EmergencyAllFans),
            ("Vorstufe vor der Notkühlung steigt gleichmäßig", FanTests.Approach),
            ("CPU-Sensor weg: Lüfter laufen schneller statt langsamer", FanTests.SensorLost),
            ("CPU-Sensor eingefroren: wird erkannt", FanTests.SensorFrozen),
            ("Ruhiger PC wird nicht als eingefroren gemeldet", FanTests.NotFrozenWhenIdle),
            ("Pumpe: nie unter Mindestleistung, Ausfall = alles voll", FanTests.Pump),
            ("Nach hartem Ende: sichere Leistung statt altem Wert", FanTests.Unclean),
            ("Regelung hängt: Wächter setzt sichere Leistung", FanTests.Panic),
            ("Beenden gibt alle Lüfter ans BIOS zurück", FanTests.Restore),
            ("Energiesparmodus: nach Resume wird wieder geregelt", FanTests.Resume),
            ("Ein defekter Anschluss stört die anderen nicht und wird neu versucht", FanTests.BrokenControl),
            ("Lüfter ohne Reaktion wird abgegeben und später neu versucht", FanTests.DeadFan),
            ("Kalibrierung findet Anlauf- und Weiterlauf-Grenze", FanTests.Calibrate),
            ("Kalibrierung bricht ab, wenn es warm wird", FanTests.CalibrateAbort),
            ("Erkennen bricht ab, wenn es warm wird", FanTests.IdentifyAbort),
            ("Smart hält die Zieltemperatur unter Dauerlast", FanTests.HoldsTarget),
            ("Kurze Lastspitzen drehen die Lüfter nicht hoch", FanTests.QuietOnSpikes),
            ("Alte fans.json lädt mit allen Werten", FanTests.OldSettings),
            ("Beschädigte fans.json führt nicht zum Absturz", FanTests.BrokenSettings),
            ("Verlauf: Ringspeicher behält die richtigen Werte", OtherTests.History),
            ("OpenRGB: Liste ändert sich beim Einlesen", RgbTests.ListChanges),
            ("OpenRGB: langsames und stummes Gerät", RgbTests.SlowDevice),
            ("OpenRGB: gleiche Geräte bekommen feste Kennungen", RgbTests.Duplicates),
            ("OpenRGB: Verbindungsabbruch wird erkannt und überwunden", RgbTests.Drop),
            ("LED-Gerät: nach USB-Aussetzer wieder da", RgbTests.WorkerReconnects),
            ("LED-Gerät: statische Farbe belastet USB nicht", RgbTests.StaticSaves),
            ("Messen: hängendes Laufwerk und Grafiktreiber halten die Regelung nicht auf", OtherTests.SlowHardware),
            ("LED-Gerät: ein hängendes hält die anderen nicht auf", RgbTests.WorkerHang),
        };

        int bad = 0, run = 0;
        foreach (var (name, body) in tests)
        {
            // Auswahl: „Pumpe“ = nur diese, „-OpenRGB“ = alle außer diesen
            if (args.Any(a => a[0] == '-' && name.Contains(a[1..], StringComparison.OrdinalIgnoreCase))) continue;
            if (args.Any(a => a[0] != '-') && !args.Any(a => a[0] != '-' && name.Contains(a, StringComparison.OrdinalIgnoreCase))) continue;
            run++;
            var sw = Stopwatch.StartNew();
            try { body(); Console.WriteLine($"ok      {name}  ({sw.ElapsedMilliseconds} ms)"); }
            catch (Exception ex) { bad++; Console.WriteLine($"FEHLER  {name}\n          {(ex is Failed ? ex.Message : ex.ToString())}"); }
            finally { Uhr.Test = null; FanSession.Unclean = false; FanSession.End(); try { File.Delete(FanSession.FilePath); } catch { } }
        }
        Console.WriteLine(bad == 0 ? $"Alle {run} Prüfungen bestanden." : $"{bad} von {run} Prüfungen fehlgeschlagen.");
        try { Directory.Delete(dir, true); } catch { }
        return bad == 0 && run > 0 ? 0 : 1;
    }

    sealed class Failed(string m) : Exception(m);
    public static void True(bool ok, string what) { if (!ok) throw new Failed(what); }
    public static void Range(float v, float lo, float hi, string what) => True(v >= lo && v <= hi, $"{what}: {v:0.##}, erwartet {lo:0.##} bis {hi:0.##}");
    public static bool Within(int ms, Func<bool> cond)
    {
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < ms; Thread.Sleep(10)) if (cond()) return true;
        return cond();
    }
}

/// Erfundener PC: Temperaturen und Last frei einstellbar, Lüfter mit Trägheit und Anlauf-Grenze
sealed class Rig : IComputer
{
    public double Cpu = 45, Gpu = 40, Spot = 48, Board = 38, CpuLoad = 10, GpuLoad = 5;
    public readonly FanController Fans;
    public readonly FanSettings Set;
    readonly List<IHardware> _hw = new();
    readonly List<Fan> _fans = new();
    DateTime _now = new(2030, 1, 1, 12, 0, 0);

    public sealed class Fan : IControl
    {
        public string Name = ""; public float Bios, Duty, Start = 20, Stop = 12; public double Max, Rpm; public bool Dead, Throws, Stuck; public int Writes;
        public ISensor Sensor { get; set; } = null!; public Identifier Identifier { get; set; } = null!;
        public ControlMode ControlMode { get; private set; } public float MinSoftwareValue => 0; public float MaxSoftwareValue => 100; public float SoftwareValue => Duty;
        public void SetDefault() { if (Throws) throw new InvalidOperationException("kaputt"); Duty = Bios; ControlMode = ControlMode.Default; }
        public void SetSoftware(float v) { if (Throws) throw new InvalidOperationException("kaputt"); Writes++; Duty = v; ControlMode = ControlMode.Software; }
        public void Step()
        {
            if (Stuck) return;
            double want = Dead ? 0 : Duty >= (Rpm > 100 ? Stop : Start) ? Max * Duty / 100 : 0;
            Rpm += (want - Rpm) * 0.5;
            if (Rpm < 20) Rpm = 0;
        }
    }

    public Rig(FanProfile profile, Action<FanSettings>? setup = null, Action<Rig>? before = null)
    {
        var cpu = new DemoHardware("Prozessor", HardwareType.Cpu, "cpu/0").Temp("Core (Tctl/Tdie)", 0, _ => Cpu).Load("CPU Total", 0, _ => CpuLoad);
        var gpu = new DemoHardware("Grafikkarte", HardwareType.GpuNvidia, "gpu-nvidia/0").Temp("GPU Core", 0, _ => Gpu).Temp("GPU Hot Spot", 1, _ => Spot).Load("GPU Core", 0, _ => GpuLoad);
        var board = new DemoHardware("Testboard", HardwareType.Motherboard, "motherboard").Temp("System", 0, _ => Board);
        Add(gpu, "GPU Fan", 0, 3000, 30);
        Add(board, "CPU Fan", 0, 1800, 40);
        Add(board, "Chassis Fan #1", 1, 1400, 38);
        Add(board, "Water Pump", 2, 2800, 80);
        _hw.AddRange(new[] { cpu, gpu, board });
        foreach (var f in _fans) f.Rpm = f.Max * f.Duty / 100;
        before?.Invoke(this);
        Uhr.Test = () => _now;
        Read();
        Set = new FanSettings { Profile = profile, Watchdog = false };
        setup?.Invoke(Set);
        Fans = new FanController(Set);
        Fans.Discover(this);
        Tests.True(Fans.Channels.Count == 4, $"4 Lüfter erwartet, {Fans.Channels.Count} gefunden");
    }

    void Add(DemoHardware hw, string name, int i, double max, float bios)
    {
        var f = new Fan { Name = name, Max = max, Bios = bios, Duty = bios };
        hw.Add(name, SensorType.Fan, i, _ => f.Rpm).Add(name, SensorType.Control, i, _ => f.Duty);
        var s = (DemoSensor)hw.Sensors.Last();
        f.Sensor = s; f.Identifier = new Identifier(s.Identifier, "control"); s.Ctl = f;
        _fans.Add(f);
    }

    public Fan this[string name] => _fans.First(f => f.Name.Contains(name));
    public FanChannel Ch(string name) => Fans.Channels.First(c => c.Control == this[name]);
    public Fan Radiator => this["CPU Fan"]; public Fan Case => this["Chassis"]; public Fan Pump => this["Pump"]; public Fan Card => this["GPU"];
    void Read() { foreach (var h in _hw) h.Update(); }

    public void Run(int seconds, Action? each = null)
    {
        for (int i = 0; i < seconds; i++)
        {
            _now = _now.AddSeconds(1);
            each?.Invoke();
            foreach (var f in _fans) f.Step();
            Read();
            Fans.Tick();
        }
    }

    public IList<IHardware> Hardware => _hw;
    public bool IsBatteryEnabled => true; public bool IsControllerEnabled => true; public bool IsCpuEnabled => true; public bool IsGpuEnabled => true;
    public bool IsMemoryEnabled => true; public bool IsMotherboardEnabled => true; public bool IsNetworkEnabled => true; public bool IsPsuEnabled => true;
    public bool IsStorageEnabled => true; public bool IsPowerMonitorEnabled => false;
    public event HardwareEventHandler? HardwareAdded { add { } remove { } }
    public event HardwareEventHandler? HardwareRemoved { add { } remove { } }
    public string GetReport() => ""; public void Accept(IVisitor v) => v.VisitComputer(this); public void Traverse(IVisitor v) { }
}

static class FanTests
{
    static void True(bool ok, string what) => Tests.True(ok, what);
    static void Range(float v, float lo, float hi, string what) => Tests.Range(v, lo, hi, what);

    public static void Emergency()
    {
        var r = new Rig(FanProfile.Balanced);
        r.Run(60);
        Range(r.Radiator.Duty, 20, 60, "Radiator im Leerlauf");
        r.Cpu = 91; r.Run(2);
        Range(r.Radiator.Duty, 100, 100, "Radiator zwei Sekunden nach 91 °C");
        True(r.Fans.SafetyState().Level == 2, "Anzeige muss Alarm zeigen");
        r.Cpu = 87; r.Run(30);
        Range(r.Radiator.Duty, 100, 100, "Radiator bei 87 °C (Nachlauf, Grenze 90)");
        r.Cpu = 50; r.Run(8);
        Range(r.Radiator.Duty, 100, 100, "Radiator 8 s nach dem Abkühlen");
        r.Run(240);
        Range(r.Radiator.Duty, 20, 70, "Radiator vier Minuten nach dem Abkühlen");
        True(r.Fans.SafetyState().Level == 0, "Anzeige muss wieder grün sein");
    }

    public static void EmergencyAllFans()
    {
        var r = new Rig(FanProfile.Eco);
        r.Ch("Chassis").Cfg.UseCpu = false;
        r.Run(20);
        r.Cpu = 95; r.Run(1);
        Range(r.Case.Duty, 100, 100, "Gehäuse-Lüfter ohne CPU-Haken");
        Range(r.Pump.Duty, 100, 100, "Pumpe");
        True(r.Card.Duty < 60, "Grafikkarten-Lüfter soll bei heißer CPU ruhig bleiben");
    }

    public static void Approach()
    {
        var r = new Rig(FanProfile.Custom, s => { });
        r.Ch("CPU Fan").Cfg.Curve = new List<float[]> { new[] { 30f, 25f }, new[] { 100f, 25f } };   // bewusst viel zu schwache Kurve
        r.Run(20);
        Range(r.Radiator.Duty, 20, 30, "Radiator bei 45 °C");
        r.Cpu = 87; r.Run(60);
        Range(r.Radiator.Duty, 55, 75, "Radiator bei 87 °C trotz zu schwacher eigener Kurve");
    }

    public static void SensorLost()
    {
        var r = new Rig(FanProfile.Eco);
        r.Run(60);
        float before = r.Radiator.Duty;
        r.Cpu = double.NaN; r.Run(3);
        Range(r.Radiator.Duty, before - 1, before + 8, "Radiator bei kurzem Aussetzer");
        r.Run(25);
        Range(r.Radiator.Duty, 70, 100, "Radiator ohne CPU-Sensor");
        True(r.Fans.SafetyState().Title == "Sensor fehlt", "Anzeige muss den fehlenden Sensor melden");
        r.Cpu = 45; r.Run(300);
        Range(r.Radiator.Duty, 20, 50, "Radiator, nachdem der Sensor wieder da ist");
    }

    public static void SensorFrozen()
    {
        var r = new Rig(FanProfile.Balanced) { Cpu = 55 };
        int t = 0;
        r.Run(200, () => r.CpuLoad = t++ / 40 % 2 == 0 ? 5 : 95);
        Range(r.Radiator.Duty, 70, 100, "Radiator bei eingefrorenem CPU-Wert");
    }

    public static void NotFrozenWhenIdle()
    {
        var r = new Rig(FanProfile.Balanced) { Cpu = 45, Gpu = 40 };
        r.Run(1800);
        True(r.Fans.SafetyState().Level == 0, "Leerlauf mit gleichbleibenden Werten: " + r.Fans.SafetyState().Title);
        Range(r.Radiator.Duty, 20, 45, "Radiator im Leerlauf");
    }

    public static void Pump()
    {
        var r = new Rig(FanProfile.Eco);
        r.Run(300);
        Range(r.Pump.Duty, 60, 100, "Pumpe im Leerlauf");
        r.Pump.Dead = true;
        r.Run(12);
        True(r.Fans.PumpAlarm != null, "Pumpenausfall muss gemeldet werden");
        Range(r.Radiator.Duty, 100, 100, "Radiator bei Pumpenausfall");
        r.Pump.Dead = false;
        r.Run(40);
        True(r.Fans.PumpAlarm == null, "Alarm muss nach stabilem Lauf enden");
    }

    public static void Unclean()
    {
        File.WriteAllText(FanSession.FilePath, "x");
        FanSession.Check();
        True(FanSession.Unclean, "Vermerk der letzten Sitzung muss erkannt werden");
        var r = new Rig(FanProfile.Bios, before: x => { x.Radiator.Duty = x.Radiator.Bios = 5; x.Radiator.Rpm = 90; x.Pump.Duty = x.Pump.Bios = 20; });
        Range(r.Radiator.Duty, 60, 100, "Radiator direkt nach dem Start");
        Range(r.Pump.Duty, 100, 100, "Pumpe direkt nach dem Start");
        r.Run(5);
        r.Fans.RestoreAll();
        Range(r.Radiator.Duty, 60, 100, "Radiator nach dem Beenden");
        True(File.Exists(FanSession.FilePath), "Vermerk muss bis zum PC-Neustart bleiben");
    }

    public static void Panic()
    {
        var r = new Rig(FanProfile.Eco);
        r.Run(60);
        r.Fans.Panic();
        True(Tests.Within(2000, () => r.Radiator.Duty >= 70 && r.Case.Duty >= 70 && r.Pump.Duty >= 100 && r.Card.Duty >= 70), "alle Lüfter auf sicherer Leistung");
        True(r.Fans.SafetyState().Level == 2, "Anzeige muss Notbetrieb zeigen");

        var b = new Rig(FanProfile.Bios);
        b.Run(5);
        int w = b.Radiator.Writes;
        b.Fans.Panic();
        Thread.Sleep(200);
        True(b.Radiator.Writes == w, "im BIOS-Profil darf nichts geschrieben werden");
    }

    public static void Restore()
    {
        var r = new Rig(FanProfile.Max);
        r.Run(30);
        Range(r.Case.Duty, 100, 100, "Gehäuse-Lüfter im Profil Maximal");
        True(File.Exists(FanSession.FilePath), "während der Steuerung muss der Vermerk liegen");
        r.Fans.RestoreAll();
        True(r.Radiator.Duty == r.Radiator.Bios && r.Case.Duty == r.Case.Bios && r.Pump.Duty == r.Pump.Bios && r.Card.Duty == r.Card.Bios, "BIOS-Werte");
        True(!File.Exists(FanSession.FilePath), "Vermerk muss weg sein");
        int w = r.Case.Writes;
        r.Run(10);
        r.Fans.Panic(); Thread.Sleep(100);
        True(r.Case.Writes == w, "nach dem Zurückgeben darf nichts mehr geschrieben werden");
    }

    public static void Resume()
    {
        var r = new Rig(FanProfile.Max);
        r.Run(10);
        r.Fans.RestoreAll();
        r.Fans.Resume();
        r.Run(5);
        Range(r.Case.Duty, 100, 100, "Gehäuse-Lüfter nach dem Aufwachen");
    }

    public static void BrokenControl()
    {
        var r = new Rig(FanProfile.Balanced);
        r.Run(10);
        r.Case.Throws = true;
        r.Run(5);
        r.Cpu = 95; r.Run(3);
        Range(r.Radiator.Duty, 100, 100, "Radiator trotz defektem Nachbarn");
        True(r.Ch("Chassis").Faulted, "defekter Anschluss muss als gestört gelten");
        r.Cpu = 45; r.Case.Throws = false;
        r.Run(90);
        True(!r.Ch("Chassis").Faulted && r.Ch("Chassis").Output >= 0, "nach einer Minute muss der Anschluss wieder geregelt werden");
    }

    public static void DeadFan()
    {
        var r = new Rig(FanProfile.Eco);
        r.Run(120);
        r.Case.Stuck = true;
        r.Fans.SetProfile(FanProfile.Max);
        r.Run(40);
        True(r.Ch("Chassis").NotControllable, "Lüfter ohne Reaktion muss erkannt werden");
        r.Case.Stuck = false;
        r.Run(120);
        True(!r.Ch("Chassis").NotControllable, "nach dem neuen Versuch muss er wieder geregelt werden");
        Range(r.Case.Duty, 100, 100, "Gehäuse-Lüfter");
    }

    public static void Calibrate()
    {
        var r = new Rig(FanProfile.Eco);
        r.Run(10);
        r.Fans.StartCalibration();
        float pumpMin = 100;
        r.Run(400, () => pumpMin = Math.Min(pumpMin, r.Fans.Calibrating ? r.Pump.Duty : 100));
        True(!r.Fans.Calibrating, "Kalibrierung muss fertig sein");
        var c = r.Ch("CPU Fan").Cfg;
        Range(c.StartPercent ?? 0, 20, 28, "Anlauf-Leistung (echt 20 %)");
        Range(c.StopPercent ?? 0, 12, 18, "Weiterlauf-Leistung (echt 12 %)");
        Range(pumpMin, 60, 100, "Pumpe während der Kalibrierung");
    }

    public static void CalibrateAbort()
    {
        var r = new Rig(FanProfile.Eco);
        r.Run(10);
        r.Fans.StartCalibration();
        r.Run(15);
        Range(r.Radiator.Duty, 0, 1, "Radiator steht zum Messen");
        r.Cpu = 61; r.Run(1);
        True(!r.Fans.Calibrating, "Anstieg um 16 °C muss abbrechen");
        r.Run(2);
        True(r.Radiator.Duty >= 20, "Radiator muss wieder laufen");
    }

    public static void IdentifyAbort()
    {
        var r = new Rig(FanProfile.Eco);
        r.Run(30);
        r.Fans.Identify(r.Ch("CPU Fan"));
        r.Run(2);
        Range(r.Radiator.Duty, 0, 0, "Radiator steht zum Erkennen");
        r.Cpu += 9; r.Run(1);
        Range(r.Radiator.Duty, 100, 100, "Radiator nach Temperaturanstieg");
    }

    public static void HoldsTarget()
    {
        var r = new Rig(FanProfile.Balanced);
        r.Run(60);
        // Einfaches Wärmemodell: 130 W ähnliche Last, Radiator und Pumpe kühlen
        void Heat(double load)
        {
            r.CpuLoad = load;
            double cool = 0.35 + 0.65 * r.Radiator.Rpm / r.Radiator.Max;
            r.Cpu += (30 + load * 0.38 / cool - r.Cpu) * 0.05;
        }
        double peak = 0;
        r.Run(1200, () => { Heat(85); peak = Math.Max(peak, r.Cpu); });
        float lo = 100, hi = 0;
        r.Run(300, () => { Heat(85); lo = Math.Min(lo, r.Radiator.Duty); hi = Math.Max(hi, r.Radiator.Duty); });
        Range((float)r.Cpu, 60, 72, "CPU nach 25 Minuten Dauerlast (Ziel 68)");
        Range((float)peak, 60, 86, "höchste CPU-Temperatur beim ersten Hochfahren (Notkühlung erst ab 90)");
        Range(hi - lo, 0, 8, "Schwankung der Lüfterleistung im Dauerbetrieb");
        r.Run(900, () => Heat(8));
        Range(r.Radiator.Duty, 20, 40, "Radiator nach dem Spielen");
    }

    public static void QuietOnSpikes()
    {
        var r = new Rig(FanProfile.Balanced);
        r.Run(300);
        float hi = 0; int t = 0;
        // alle 30 s ein Ausschlag von 4 s auf 72 °C / 90 % Last, wie beim Öffnen von Programmen
        r.Run(600, () => { bool s = t++ % 30 < 4; r.Cpu = s ? 72 : 46; r.CpuLoad = s ? 90 : 6; hi = Math.Max(hi, r.Radiator.Duty); });
        Range(hi, 20, 45, "höchste Radiator-Leistung bei kurzen Spitzen");
    }

    public static void OldSettings()
    {
        string p = Path.Combine(AppPaths.Config, "fans.json");
        File.WriteAllText(p, """
            {"Profile":2,"WarningAccepted":true,"Targets":{"Balanced":[66,69,55,84]},"EmergencyEnabled":true,"SafetyDefaultMigrated":true,"CpuCritical":92,
             "BoardDefaultMigrated":true,"LearnVersion":3,"PumpMinPercent":70,"HelperStart":60,"ShowAdvanced":true,"ZeroRpmEnabled":true,
             "Groups":[{"Id":"a1","Name":"Front","Members":["x","y"]}],"Fans":{"x":{"CustomName":"Radiator","Kind":0,"UseCpu":true,"SourcesInitialized":true,"StartPercent":24,"Role":1}}}
            """);
        var s = FanSettings.Load();
        True(s.Profile == FanProfile.Balanced && s.CpuCritical == 92 && s.PumpMinPercent == 70 && s.ZeroRpmEnabled, "Grundwerte");
        True(s.TargetsFor(FanProfile.Balanced)[0] == 66 && s.Groups.Single().Name == "Front", "Ziele und Gruppen");
        True(s.Fans["x"].CustomName == "Radiator" && s.Fans["x"].StartPercent == 24 && s.Fans["x"].Role == CoolRole.Main, "Lüfterwerte");
        True(s.Watchdog, "neuer Wächter muss von selbst an sein");
        File.Delete(p);
    }

    public static void BrokenSettings()
    {
        string p = Path.Combine(AppPaths.Config, "fans.json");
        File.WriteAllText(p, "{\"Profile\":2,\"Fa");
        try { File.Delete(p + ".bak"); } catch { }
        True(FanSettings.Load() is { EmergencyEnabled: true }, "Standardwerte mit Notkühlung");
        File.Delete(p);
    }
}

static class OtherTests
{
    public static void History()
    {
        double v = 0;
        var hw = new DemoHardware("Test", HardwareType.Motherboard, "motherboard").Temp("T", 0, _ => v);
        var pc = new One(hw);
        var h = new HistoryStore();
        UiState.Instance.TileMinutes = 60;
        for (int i = 1; i <= 9000; i++)
        {
            v = i; hw.Update(); h.Record(pc);
            if (i is 1 or 255 or 256 or 257 or 513 or 3599 or 3600 or 3601 or 9000)
            {
                var (d, total) = h.GetWithTotal(hw.Sensors[0]);
                int n = Math.Min(i, HistoryStore.Capacity);
                Tests.True(total == i && d.Length == n, $"nach {i}: {d.Length} Werte, {total} gesamt");
                Tests.True(d[0] == i - n + 1 && d[^1] == i && d.Zip(d.Skip(1)).All(p => p.Second == p.First + 1), $"Reihenfolge nach {i}");
            }
        }
        Tests.True(h.Mean(hw.Sensors[0], 3) == 8999, "Mittelwert");
    }

    public static void SlowHardware()
    {
        var gate = new ManualResetEventSlim(false);
        int hang = 0;
        double Slow() { if (Volatile.Read(ref hang) == 1) gate.Wait(30000); return 40; }
        var cpu = new DemoHardware("Prozessor", HardwareType.Cpu, "cpu/0").Temp("T", 0, _ => 50);
        var gpu = new DemoHardware("Grafikkarte", HardwareType.GpuNvidia, "gpu-nvidia/0").Temp("T", 0, _ => Slow());
        var ssd = new DemoHardware("Laufwerk", HardwareType.Storage, "nvme/0").Temp("T", 0, _ => Slow());
        using var loop = new SensorLoop(new One(cpu, gpu, ssd));
        var ticks = new List<long>();
        loop.Measured += () => { lock (ticks) ticks.Add(Environment.TickCount64); };
        loop.Start();
        Thread.Sleep(2500);
        Tests.True(!loop.IsStale(gpu), "Grafikkarte antwortet noch");
        Volatile.Write(ref hang, 1);
        Tests.True(Tests.Within(12000, () => loop.IsStale(gpu)), "hängender Grafiktreiber muss bemerkt werden");
        Tests.True(!loop.IsStale(cpu), "Prozessor wird weiter gelesen");
        long gap; lock (ticks) gap = ticks.Zip(ticks.Skip(1), (a, b) => b - a).Max();
        Tests.True(ticks.Count >= 7 && gap < 2500, $"längste Pause der Regelung: {gap} ms bei {ticks.Count} Durchläufen");
        gate.Set();
    }

    sealed class One(params IHardware[] hw) : IComputer
    {
        public IList<IHardware> Hardware { get; } = hw;
        public bool IsBatteryEnabled => true; public bool IsControllerEnabled => true; public bool IsCpuEnabled => true; public bool IsGpuEnabled => true;
        public bool IsMemoryEnabled => true; public bool IsMotherboardEnabled => true; public bool IsNetworkEnabled => true; public bool IsPsuEnabled => true;
        public bool IsStorageEnabled => true; public bool IsPowerMonitorEnabled => false;
        public event HardwareEventHandler? HardwareAdded { add { } remove { } }
        public event HardwareEventHandler? HardwareRemoved { add { } remove { } }
        public string GetReport() => ""; public void Accept(IVisitor v) { } public void Traverse(IVisitor v) { }
    }
}

/// Nachgebauter OpenRGB-Server mit einstellbaren Fehlern
sealed class FakeOpenRgb : IDisposable
{
    readonly TcpListener _l = new(IPAddress.Loopback, 0);
    readonly List<TcpClient> _all = new();
    public volatile string[] Names;
    public Func<uint, int>? DelayMs;            // -1 = gar nicht antworten
    public Action<FakeOpenRgb, uint>? OnAsk;
    public int Port => ((IPEndPoint)_l.LocalEndpoint).Port;
    public int Connections, LedPackets;

    public FakeOpenRgb(params string[] names)
    {
        Names = names;
        _l.Start();
        new Thread(() => { try { while (true) { var c = _l.AcceptTcpClient(); lock (_all) _all.Add(c); Connections++; new Thread(() => Serve(c)) { IsBackground = true }.Start(); } } catch { } }) { IsBackground = true }.Start();
    }

    void Serve(TcpClient c)
    {
        try
        {
            var s = c.GetStream(); var h = new byte[16];
            while (true)
            {
                s.ReadExactly(h);
                uint dev = BitConverter.ToUInt32(h, 4), id = BitConverter.ToUInt32(h, 8); var d = new byte[BitConverter.ToUInt32(h, 12)];
                s.ReadExactly(d);
                if (id == 40) Send(s, 0, 40, BitConverter.GetBytes(3u));
                else if (id == 0) Send(s, 0, 0, BitConverter.GetBytes((uint)Names.Length));
                else if (id == 1)
                {
                    OnAsk?.Invoke(this, dev);
                    int wait = DelayMs?.Invoke(dev) ?? 0;
                    if (wait < 0) continue;
                    if (wait > 0) Thread.Sleep(wait);
                    var n = Names;
                    if (dev < n.Length) Send(s, dev, 1, Device(n[dev]));
                }
                else if (id == 1050) Interlocked.Increment(ref LedPackets);
            }
        }
        catch { }
    }

    public void ListChanged() { lock (_all) foreach (var c in _all) try { Send(c.GetStream(), 0, 100, Array.Empty<byte>()); } catch { } }
    public void DropAll() { lock (_all) { foreach (var c in _all) c.Dispose(); _all.Clear(); } }

    static void Send(NetworkStream s, uint dev, uint id, byte[] d)
    {
        var m = new MemoryStream(); var w = new BinaryWriter(m);
        w.Write("ORGB"u8); w.Write(dev); w.Write(id); w.Write((uint)d.Length); w.Write(d); w.Flush();
        lock (s) s.Write(m.ToArray());
    }

    static byte[] Device(string name)
    {
        var m = new MemoryStream(); var w = new BinaryWriter(m);
        void Str(string x) { var b = Encoding.UTF8.GetBytes(x + "\0"); w.Write((ushort)b.Length); w.Write(b); }
        w.Write(0u); w.Write(1);
        Str(name); Str("Hersteller"); Str("Text"); Str("1"); Str("SN"); Str("Ort");
        w.Write((ushort)1); w.Write(0); Str("Direct"); for (int i = 0; i < 9; i++) w.Write(0); w.Write((ushort)0);
        w.Write((ushort)1); Str("Zone"); w.Write(0); w.Write(8); w.Write(8); w.Write(8); w.Write((ushort)0);
        w.Write((ushort)8); for (int i = 0; i < 8; i++) { Str("LED"); w.Write(0); }
        w.Write((ushort)8); for (int i = 0; i < 8; i++) w.Write(0);
        w.Flush();
        var d = m.ToArray(); BitConverter.TryWriteBytes(d, (uint)d.Length);
        return d;
    }

    public void Dispose() { _l.Stop(); DropAll(); }
}

static class RgbTests
{
    static void True(bool ok, string what) => Tests.True(ok, what);

    public static void ListChanges()
    {
        using var srv = new FakeOpenRgb("RAM", "Maus");
        bool done = false;
        // Genau beim Einlesen des ersten Geräts kommt ein drittes dazu – so wie OpenRGB beim Start
        srv.OnAsk = (s, dev) => { if (done) return; done = true; s.Names = new[] { "Tastatur", "RAM", "Maus" }; s.ListChanged(); };
        using var c = new OpenRgbClient(srv.Port);
        True(c.Connect(), c.Status);
        // Kommt die Meldung erst nach dem Einlesen an, muss sie gemerkt sein
        if (c.Devices.Count != 3) { True(Tests.Within(1000, () => c.NeedsRefresh), "Änderung ging verloren"); c.Refresh(); }
        True(string.Join(",", c.Devices.Select(d => d.Name)) == "Tastatur,RAM,Maus", "gefunden: " + string.Join(",", c.Devices.Select(d => d.Name)));
        int n = 0; c.Changed += () => n++;
        srv.Names = new[] { "RAM" }; srv.ListChanged();
        True(Tests.Within(1000, () => n > 0 && c.NeedsRefresh), "spätere Änderung muss sofort gemeldet werden");
    }

    public static void SlowDevice()
    {
        using var srv = new FakeOpenRgb("Schnell", "Langsam", "Auch da");
        srv.DelayMs = d => d == 1 ? 1500 : 0;
        using var c = new OpenRgbClient(srv.Port);
        True(c.Connect() && c.Devices.Count == 3 && c.Missing == 0, $"langsames Gerät fehlt: {c.Status}");
        True(c.Devices[2].Name == "Auch da" && c.Devices[2].TotalLeds == 8, "Antworten vertauscht");
        srv.DelayMs = d => d == 1 ? -1 : 0;
        True(c.Refresh() && c.Devices.Count == 2 && c.Missing == 1, $"stummes Gerät muss gezählt werden: {c.Status}");
    }

    public static void Duplicates()
    {
        using var srv = new FakeOpenRgb("RAM", "RAM", "Maus", "RAM");
        using var c = new OpenRgbClient(srv.Port);
        c.Connect();
        var k = string.Join(",", OpenRgbTarget.Keys(c.Devices).Select(x => x.Key));
        True(k == "RAM,RAM (2),Maus,RAM (3)", k);
    }

    public static void Drop()
    {
        using var srv = new FakeOpenRgb("RAM");
        using var c = new OpenRgbClient(srv.Port);
        c.Connect();
        var col = Enumerable.Repeat(Color.Red, 8).ToArray();
        True(c.Write(c.Devices[0], col) && Tests.Within(1000, () => srv.LedPackets == 1), "Farben kommen an");
        srv.DropAll();
        True(Tests.Within(2000, () => !c.Connected), "Abbruch muss bemerkt werden");
        True(!c.Write(c.Devices[0], col), "Schreiben ohne Verbindung darf nicht als Erfolg gelten");
        True(c.Refresh() && c.Connected && c.Devices.Count == 1 && srv.Connections == 2, "neu verbinden: " + c.Status);
        True(c.Write(c.Devices[0], col) && Tests.Within(1000, () => srv.LedPackets == 2), "Farben kommen wieder an");
    }

    sealed class Led(string name) : IRgbTarget, IReconnect
    {
        public volatile bool Gone, Hang; public int Written, Opened, Aborted;
        readonly ManualResetEventSlim _free = new(false);
        public string Id => name; public string Name => name; public string Kind => "Test"; public int[] Segments => new[] { 4 }; public int MaxFps => 60;
        public void Begin() { } public void End() { }
        public bool Write(IReadOnlyList<Color[]> s)
        {
            if (Hang) { _free.Wait(20000); return false; }
            if (Gone) return false;
            Interlocked.Increment(ref Written); return true;
        }
        public bool Reconnect() { Opened++; return !Gone; }
        public void Abort() { Aborted++; Hang = false; _free.Set(); }
    }

    static readonly IReadOnlyList<Color[]> Frame = new[] { new Color[4] };
    static int _n;
    static IReadOnlyList<Color[]> Moving() => new[] { Enumerable.Repeat(Color.FromArgb(_n++ % 255, 0, 0), 4).ToArray() };

    public static void StaticSaves()
    {
        var led = new Led("Ruhig"); var w = new RgbWorker(led);
        Tests.Within(2500, () => { w.Submit(new[] { new Color[4] }); return false; });
        True(led.Written is >= 2 and <= 6, $"{led.Written} Bilder in 2,5 s, erwartet etwa eines je Sekunde");
        w.Stop();
    }

    public static void WorkerReconnects()
    {
        var led = new Led("Streifen"); var w = new RgbWorker(led);
        True(Tests.Within(1000, () => { w.Submit(Frame); return w.State == RgbWorker.Link.Ok; }), "Start");
        led.Gone = true;
        True(Tests.Within(3000, () => { w.Submit(Frame); return w.State == RgbWorker.Link.Retrying; }), "Aussetzer bemerkt");
        Thread.Sleep(600);
        led.Gone = false;
        True(Tests.Within(5000, () => { w.Submit(Frame); return w.State == RgbWorker.Link.Ok; }), "wieder verbunden");
        True(w.Reconnects >= 1, "über neue Verbindung");
        w.Stop();
    }

    public static void WorkerHang()
    {
        var bad = new Led("Hänger") { Hang = true }; var good = new Led("Gut");
        var wb = new RgbWorker(bad); var wg = new RgbWorker(good);
        var sw = Stopwatch.StartNew();
        True(Tests.Within(1000, () => { wb.Submit(Moving()); wg.Submit(Moving()); return good.Written >= 20; }), $"gutes Gerät bekam nur {good.Written} Bilder");
        True(Tests.Within(9000, () => { wb.Submit(Frame); return bad.Written > 0; }), "hängendes Gerät muss abgebrochen werden und wiederkommen");
        True(bad.Aborted == 1, $"Abbrüche: {bad.Aborted}");
        wb.Stop(); wg.Stop();
    }
}
