using LibreHardwareMonitor.Hardware;

namespace TempMonitor;

// ===========================================================================
// Nur für Entwicklung: erfundene Hardware zum Ansehen und Testen der Oberfläche ohne echten PC.
// Wird ausschließlich mit „-p:Demo=true“ mitgebaut – im normalen Programm ist nichts davon enthalten.
// ===========================================================================
sealed class DemoComputer : IComputer
{
    readonly List<DemoHardware> _hw = new();
    public DemoComputer()
    {
        var cpu = new DemoHardware("AMD Ryzen 7 7800X3D", HardwareType.Cpu, "amdcpu/0");
        cpu.Temp("Core (Tctl/Tdie)", 0, s => s.CpuT).Temp("CCD1 (Tdie)", 1, s => s.CpuT - 4).Load("CPU Total", 0, s => s.CpuL);
        for (int i = 1; i <= 8; i++) { int n = i; cpu.Load($"CPU Core #{n}", n, s => Math.Clamp(s.CpuL + 12 * Math.Sin(s.T / 7 + n), 0, 100)); cpu.Add($"Core #{n}", SensorType.Clock, n, s => 4200 + 600 * Math.Sin(s.T / 11 + n)); }
        cpu.Add("Package", SensorType.Power, 0, s => 28 + s.CpuL * 0.8).Add("Core (SVI2 TFN)", SensorType.Voltage, 0, s => 1.05 + 0.1 * Math.Sin(s.T / 9));
        var gpu = new DemoHardware("NVIDIA GeForce RTX 4070 Ti", HardwareType.GpuNvidia, "gpu-nvidia/0");
        gpu.Temp("GPU Core", 0, s => s.GpuT).Temp("GPU Hot Spot", 2, s => s.GpuT + 11 + s.GpuL * 0.05).Load("GPU Core", 0, s => s.GpuL).Load("GPU Memory", 3, s => 41)
           .Add("GPU Core", SensorType.Clock, 0, s => 800 + s.GpuL * 19).Add("GPU Package", SensorType.Power, 0, s => 18 + s.GpuL * 2.3);
        gpu.FanWithControl("GPU Fan", 0, 3000, 30);
        var board = new DemoHardware("ASRock B650E Steel Legend WiFi", HardwareType.Motherboard, "motherboard");
        var io = new DemoHardware("Nuvoton NCT6796D-E", HardwareType.SuperIO, "lpc/nct6796dr/0") { Parent = board };
        board.Sub.Add(io);
        io.Temp("System", 0, s => s.BoardT).Temp("VRM", 1, s => s.BoardT + 9).Add("Vcore", SensorType.Voltage, 0, s => 1.21).Add("+12V", SensorType.Voltage, 1, s => 12.1).Add("+5V", SensorType.Voltage, 2, s => 5.04);
        io.FanWithControl("CPU Fan #1", 0, 1850, 42).FanWithControl("CPU Fan #2", 1, 2800, 80).FanWithControl("Chassis Fan #1", 2, 1500, 38)
          .FanWithControl("Chassis Fan #2", 3, 1500, 38).FanWithControl("Chassis Fan #3", 4, 1300, 36).FanWithControl("Chassis Fan #4", 5, 0, 0);
        var ram = new DemoHardware("Total Memory", HardwareType.Memory, "ram");
        ram.Load("Memory", 0, s => 47 + 2 * Math.Sin(s.T / 30)).Add("Memory Used", SensorType.Data, 0, s => 15.1).Add("Memory Available", SensorType.Data, 1, s => 16.8);
        var ssd = new DemoHardware("Samsung SSD 990 PRO 2TB", HardwareType.Storage, "nvme/0");
        ssd.Temp("Composite Temperature", 0, s => 43 + 2 * Math.Sin(s.T / 40)).Load("Total Activity", 0, s => 6 + 5 * Math.Sin(s.T / 5)).Add("Percentage Used", SensorType.Level, 0, s => 4).Add("Data Written", SensorType.Data, 1, s => 18400);
        var ssd2 = new DemoHardware("WD Blue SN580 1TB", HardwareType.Storage, "nvme/1");
        ssd2.Temp("Composite Temperature", 0, s => 39 + Math.Sin(s.T / 50)).Add("Percentage Used", SensorType.Level, 0, s => 1);
        var net = new DemoHardware("Ethernet", HardwareType.Network, "nic/0");
        net.Add("Download Speed", SensorType.Throughput, 0, s => 820_000).Add("Upload Speed", SensorType.Throughput, 1, s => 64_000);
        _hw.AddRange(new[] { cpu, gpu, board, ram, ssd, ssd2, net });
        for (int i = 0; i < 3; i++) foreach (var h in _hw) h.Update();
    }
    public static void FillHistory(HistoryStore h, IComputer c)
    {
        for (int i = 0; i < 300; i++) { DemoState.Now.Advance(); foreach (var x in c.Hardware) { x.Update(); foreach (var s in x.SubHardware) s.Update(); } h.Record(c); }
    }
    public IList<IHardware> Hardware => _hw.Cast<IHardware>().ToList();
    public bool IsBatteryEnabled => true; public bool IsControllerEnabled => true; public bool IsCpuEnabled => true; public bool IsGpuEnabled => true;
    public bool IsMemoryEnabled => true; public bool IsMotherboardEnabled => true; public bool IsNetworkEnabled => true; public bool IsPsuEnabled => true;
    public bool IsStorageEnabled => true; public bool IsPowerMonitorEnabled => false;
    public event HardwareEventHandler? HardwareAdded { add { } remove { } }
    public event HardwareEventHandler? HardwareRemoved { add { } remove { } }
    public string GetReport() => "";
    public void Accept(IVisitor visitor) => visitor.VisitComputer(this);
    public void Traverse(IVisitor visitor) { foreach (var h in _hw) h.Accept(visitor); }
}

sealed class DemoState
{
    public static readonly DemoState Now = new();
    public double T, CpuL = 22, GpuL = 18, CpuT = 47, GpuT = 44, BoardT = 38;
    public void Advance()
    {
        T += 1;
        double wave = Math.Max(0, Math.Sin(T / 55));
        CpuL = Math.Clamp(14 + 62 * wave + 9 * Math.Sin(T / 4.3), 2, 100);
        GpuL = Math.Clamp(8 + 84 * Math.Max(0, Math.Sin(T / 55 - 0.4)) + 5 * Math.Sin(T / 3.1), 0, 100);
        CpuT += (38 + CpuL * 0.42 - CpuT) * 0.06; GpuT += (36 + GpuL * 0.34 - GpuT) * 0.04; BoardT += (36 + CpuL * 0.05 + GpuL * 0.04 - BoardT) * 0.02;
    }
}

sealed class DemoHardware : IHardware
{
    public readonly List<IHardware> Sub = new();
    readonly List<DemoSensor> _s = new();
    readonly string _id;
    public DemoHardware(string name, HardwareType t, string id) { Name = name; HardwareType = t; _id = id; Identifier = new Identifier(id.Split('/')); }
    public DemoHardware Add(string n, SensorType t, int i, Func<DemoState, double> f) { _s.Add(new DemoSensor(this, n, t, i, f)); return this; }
    public DemoHardware Temp(string n, int i, Func<DemoState, double> f) => Add(n, SensorType.Temperature, i, f);
    public DemoHardware Load(string n, int i, Func<DemoState, double> f) => Add(n, SensorType.Load, i, f);
    public DemoHardware FanWithControl(string n, int i, double max, double pct)
    {
        var c = new DemoSensor(this, n, SensorType.Control, i, _ => 0);
        var ctl = new DemoControl(c, (float)pct); c.Ctl = ctl; c.Fn = _ => ctl.Duty;
        double rpm = 0;
        _s.Add(new DemoSensor(this, n, SensorType.Fan, i, s => { double want = ctl.Duty < 20 ? 0 : max * ctl.Duty / 100; rpm += (want - rpm) * 0.4; return rpm + (rpm > 50 ? 6 * Math.Sin(s.T + i) : 0); }));
        _s.Add(c);
        return this;
    }
    public Identifier Identifier { get; }
    public string Name { get; set; }
    public HardwareType HardwareType { get; }
    public IHardware? Parent { get; set; }
    public ISensor[] Sensors => _s.Cast<ISensor>().ToArray();
    public IHardware[] SubHardware => Sub.ToArray();
    public IDictionary<string, string> Properties { get; } = new Dictionary<string, string>();
    public event SensorEventHandler? SensorAdded { add { } remove { } }
    public event SensorEventHandler? SensorRemoved { add { } remove { } }
    public string GetReport() => "";
    public void Update() { if (HardwareType == HardwareType.Cpu) DemoState.Now.Advance(); foreach (var s in _s) s.Update(); }
    public void Accept(IVisitor visitor) => visitor.VisitHardware(this);
    public void Traverse(IVisitor visitor) { }
}

sealed class DemoSensor : ISensor
{
    public Func<DemoState, double> Fn; public IControl? Ctl; float? _v, _min, _max;
    public DemoSensor(IHardware h, string n, SensorType t, int i, Func<DemoState, double> f) { Hardware = h; Name = n; SensorType = t; Index = i; Fn = f; Identifier = new Identifier(h.Identifier, t.ToString().ToLowerInvariant(), i.ToString()); }
    public void Update() { var v = (float)Fn(DemoState.Now); _v = v; if (_min is null || v < _min) _min = v; if (_max is null || v > _max) _max = v; }
    public IControl Control => Ctl!; public IHardware Hardware { get; } public Identifier Identifier { get; } public int Index { get; } public bool IsDefaultHidden => false;
    public float? Max => _max; public float? Min => _min; public string Name { get; set; } public IReadOnlyList<IParameter> Parameters => Array.Empty<IParameter>();
    public SensorType SensorType { get; } public float? Value => _v; public IEnumerable<SensorValue> Values => Array.Empty<SensorValue>(); public TimeSpan ValuesTimeWindow { get; set; }
    public void ResetMin() => _min = null; public void ResetMax() => _max = null; public void ClearValues() { }
    public void Accept(IVisitor visitor) { } public void Traverse(IVisitor visitor) { }
}

sealed class DemoControl : IControl
{
    readonly float _bios; public float Duty;
    public DemoControl(ISensor s, float bios) { Sensor = s; _bios = Duty = bios; Identifier = new Identifier(s.Identifier, "control"); }
    public ControlMode ControlMode { get; private set; } = ControlMode.Undefined;
    public Identifier Identifier { get; } public float MaxSoftwareValue => 100; public float MinSoftwareValue => 0; public ISensor Sensor { get; } public float SoftwareValue => Duty;
    public void SetDefault() { Duty = _bios; ControlMode = ControlMode.Default; }
    public void SetSoftware(float value) { Duty = value; ControlMode = ControlMode.Software; }
}

sealed class DemoRgbTarget : IRgbTarget
{
    public required string Id { get; init; } public required string Name { get; init; } public required string Kind { get; init; } public required int[] Segments { get; init; }
    public void Begin() { } public bool Write(IReadOnlyList<Color[]> segments) => true; public void End() { }
}
