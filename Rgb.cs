using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TempMonitor;

// ===========================================================================
// RGB-Beleuchtung: ASRock Polychrome USB (Mainboards ab B550/X570, Controller 26CE:01A2)
// Eigene Umsetzung des Protokolls (öffentlich dokumentiert durch das OpenRGB-Projekt):
//   Berichte zu 64 Byte (+ Report-ID 0). Byte 1 = Befehl, Byte 3 = Zone/Konfig
//   0x14 Konfig lesen (0x01 vorhandene Zonen, 0x02 LED-Anzahl, 0x03 R/G-Tausch)
//   0x15 Konfig schreiben · 0x10 Zone setzen (Modus, G, R, B, Tempo) · 0x12 im Board speichern
// ===========================================================================
static class Hid
{
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HiddAttributes a);
    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, out HidpCaps caps);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid guid, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid, int index, ref SpDeviceInterfaceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    [StructLayout(LayoutKind.Sequential)]
    struct HiddAttributes { public int Size; public ushort VendorID, ProductID, VersionNumber; }

    [StructLayout(LayoutKind.Sequential)]
    struct SpDeviceInterfaceData { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    public struct HidpCaps
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
            NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CancelIoEx(SafeFileHandle h, IntPtr overlapped);

    /// Hängenden Zugriff auf ein USB-Gerät abbrechen
    public static void Cancel(SafeFileHandle h)
    {
        try { if (!h.IsClosed) CancelIoEx(h, IntPtr.Zero); } catch { }
    }

    public sealed class Device : IDisposable
    {
        public required FileStream Stream { get; init; }
        public required int OutLength { get; init; }
        public required int InLength { get; init; }
        public required string Path { get; init; }
        public void Dispose() { try { Stream.Dispose(); } catch { } }
    }

    /// HID-Gerät mit Feature-Berichten (z. B. Tastatur-Beleuchtung)
    public static (SafeFileHandle Handle, int FeatureLength, string Path)? OpenFeature(ushort vid, ushort[] pids, int minFeature)
    {
        foreach (var path in Paths(vid))
        {
            var h = CreateFile(path, 0xC0000000, 0x3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;
            var attr = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
            if (!HidD_GetAttributes(h, ref attr) || attr.VendorID != vid || !pids.Contains(attr.ProductID)) { h.Dispose(); continue; }
            if (!HidD_GetPreparsedData(h, out var pre)) { h.Dispose(); continue; }
            HidP_GetCaps(pre, out var caps);
            HidD_FreePreparsedData(pre);
            if (caps.FeatureReportByteLength < minFeature) { h.Dispose(); continue; }
            return (h, caps.FeatureReportByteLength, path);
        }
        return null;
    }

    /// HID-Gerät nach Kennung und Usage-Page öffnen (für Geräte mit mehreren Schnittstellen)
    public static (SafeFileHandle Handle, int FeatureLength, int OutLength, string Path)? OpenUsage(ushort vid, ushort pid, ushort usagePage)
    {
        foreach (var path in Paths(vid))
        {
            var h = CreateFile(path, 0xC0000000, 0x3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;
            var attr = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
            if (!HidD_GetAttributes(h, ref attr) || attr.ProductID != pid || !HidD_GetPreparsedData(h, out var pre)) { h.Dispose(); continue; }
            HidP_GetCaps(pre, out var caps);
            HidD_FreePreparsedData(pre);
            if (caps.UsagePage != usagePage) { h.Dispose(); continue; }
            return (h, caps.FeatureReportByteLength, caps.OutputReportByteLength, path);
        }
        return null;
    }

    /// Diagnose: alle HID-Geräte mit Kennung und Berichtsgrößen (nur lesen, ohne Zugriffsrechte)
    public static List<string> DescribeAll()
    {
        var res = new List<string>();
        foreach (var path in Paths(0))
        {
            try
            {
                using var h = CreateFile(path, 0, 0x3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h.IsInvalid) continue;
                var attr = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
                if (!HidD_GetAttributes(h, ref attr)) continue;
                string caps = "";
                if (HidD_GetPreparsedData(h, out var pre))
                {
                    HidP_GetCaps(pre, out var c);
                    HidD_FreePreparsedData(pre);
                    caps = $" Usage {c.UsagePage:X4}:{c.Usage:X4} In {c.InputReportByteLength} Out {c.OutputReportByteLength} Feature {c.FeatureReportByteLength}";
                }
                res.Add($"{attr.VendorID:X4}:{attr.ProductID:X4} v{attr.VersionNumber:X4}{caps}");
            }
            catch { }
        }
        return res.Distinct().OrderBy(x => x).ToList();
    }

    static List<string> Paths(ushort vid)
    {
        var list = new List<string>();
        HidD_GetHidGuid(out var guid);
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x02 | 0x10);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return list;
        try
        {
            for (int i = 0; ; i++)
            {
                var ifd = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref ifd)) break;
                SetupDiGetDeviceInterfaceDetail(set, ref ifd, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                if (size <= 0) continue;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref ifd, buf, size, out _, IntPtr.Zero)) continue;
                    var path = Marshal.PtrToStringUni(buf + 4) ?? "";
                    if (vid == 0 || path.Contains($"vid_{vid:x4}", StringComparison.OrdinalIgnoreCase)) list.Add(path);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    /// Erstes HID-Gerät mit dieser Kennung, das 64-Byte-Berichte senden kann
    public static Device? Open(ushort vid, ushort[] pids)
    {
        HidD_GetHidGuid(out var guid);
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, 0x02 | 0x10);   // PRESENT | DEVICEINTERFACE
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
        try
        {
            for (int i = 0; ; i++)
            {
                var ifd = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref ifd)) break;
                SetupDiGetDeviceInterfaceDetail(set, ref ifd, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                if (size <= 0) continue;
                IntPtr buf = Marshal.AllocHGlobal(size);
                string path;
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref ifd, buf, size, out _, IntPtr.Zero)) continue;
                    path = Marshal.PtrToStringUni(buf + 4) ?? "";
                }
                finally { Marshal.FreeHGlobal(buf); }
                if (!path.Contains($"vid_{vid:x4}", StringComparison.OrdinalIgnoreCase)) continue;

                // GENERIC_READ|WRITE, Teilen lesen/schreiben, OPEN_EXISTING, OVERLAPPED
                var h = CreateFile(path, 0xC0000000, 0x3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) continue;
                var attr = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
                if (!HidD_GetAttributes(h, ref attr) || attr.VendorID != vid || !pids.Contains(attr.ProductID)) { h.Dispose(); continue; }
                if (!HidD_GetPreparsedData(h, out var pre)) { h.Dispose(); continue; }
                HidP_GetCaps(pre, out var caps);
                HidD_FreePreparsedData(pre);
                if (caps.OutputReportByteLength < 65) { h.Dispose(); continue; }
                return new Device
                {
                    Stream = new FileStream(h, FileAccess.ReadWrite, 1, true),
                    OutLength = caps.OutputReportByteLength,
                    InLength = Math.Max(65, (int)caps.InputReportByteLength),
                    Path = path,
                };
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return null;
    }
}

enum RgbZoneKind { Fixed, Addressable }

sealed class RgbZone
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public RgbZoneKind Kind { get; init; }
    public int LedCount { get; set; }
    public bool RgSwap { get; set; }
}

sealed class PolychromeUsb : IDisposable
{
    static readonly string[] ZoneNames =
    {
        "RGB-Anschluss 1", "RGB-Anschluss 2", "ARGB-Anschluss 1", "ARGB-Anschluss 2",
        "Chipsatz-Beleuchtung", "I/O-Abdeckung", "Platinen-Beleuchtung", "ARGB-Anschluss 3 / Audio",
    };

    Hid.Device _dev;
    DateTime _lastReopen;
    readonly object _gate = new();
    readonly byte[] _ledCfg = new byte[8];
    public List<RgbZone> Zones { get; } = new();
    public string? LastError { get; private set; }

    PolychromeUsb(Hid.Device dev) => _dev = dev;

    static Hid.Device? Open() => Hid.Open(0x26CE, new ushort[] { 0x01A2, 0x01A6 });

    /// USB-Verbindung verloren (Energiesparmodus, Treiber): höchstens alle 10 s neu öffnen
    bool Reopen()
    {
        if ((DateTime.Now - _lastReopen).TotalSeconds < 10) return false;
        _lastReopen = DateTime.Now;
        _dev.Dispose();
        if (Open() is not Hid.Device d) return false;
        _dev = d;
        RgbSettings.Log("Polychrome USB neu verbunden");
        return true;
    }

    public static PolychromeUsb? Probe()
    {
        try
        {
            var dev = Open();
            if (dev == null) return null;
            var p = new PolychromeUsb(dev);
            if (!p.ReadConfig()) { dev.Dispose(); return null; }
            RgbSettings.Log($"Polychrome USB gefunden ({dev.Path}) · Zonen: " +
                            string.Join(", ", p.Zones.Select(z => $"{z.Name} ({z.LedCount} LEDs)")));
            return p;
        }
        catch (Exception ex) { RgbSettings.Log("Suche fehlgeschlagen: " + ex.Message); return null; }
    }

    /// Bericht senden und Antwort lesen (ohne führende Report-ID)
    byte[]? Transfer(byte[] data, int timeoutMs = 600)
    {
        lock (_gate)
        {
            bool second = false;
        again:
            try
            {
                var buf = new byte[_dev.OutLength];
                Array.Copy(data, 0, buf, 1, Math.Min(data.Length, buf.Length - 1));   // buf[0] = Report-ID 0
                _dev.Stream.Write(buf, 0, buf.Length);
                var inBuf = new byte[_dev.InLength];
                using var cts = new CancellationTokenSource(timeoutMs);
                int n = _dev.Stream.ReadAsync(inBuf, 0, inBuf.Length, cts.Token).GetAwaiter().GetResult();
                LastError = null;
                return n > 1 ? inBuf[1..n] : null;
            }
            // Zeitüberschreitung: Befehl kam evtl. an -> nicht wiederholen (der Controller speichert jede Änderung)
            catch (OperationCanceledException) { LastError = "keine Antwort"; return null; }
            catch (Exception) when (!second && Reopen())
            {
                second = true;
                goto again;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
        }
    }

    // data[i] entspricht hier Byte i des 64-Byte-Berichts (ohne Report-ID)
    static byte[] Msg(byte cmd, byte arg, params (int Index, byte Value)[] fields)
    {
        var b = new byte[64];
        b[0] = cmd;
        b[2] = arg;
        foreach (var (i, v) in fields) b[i] = v;
        return b;
    }

    bool ReadConfig()
    {
        var leds = Transfer(Msg(0x14, 0x02));
        var swap = Transfer(Msg(0x14, 0x03));
        var avail = Transfer(Msg(0x14, 0x01));
        // Antwort (ohne Report-ID): Nutzdaten ab Byte 4
        if (leds == null || avail == null || leds.Length < 12) return false;
        Array.Copy(leds, 4, _ledCfg, 0, 8);
        byte swapBits = swap != null && swap.Length > 4 ? swap[4] : (byte)0;
        byte availBits = avail.Length > 4 ? avail[4] : (byte)0;
        RgbSettings.Log($"Konfig: LEDs {Convert.ToHexString(_ledCfg)} · Tausch {swapBits:X2} · vorhanden {availBits:X2}");
        for (int z = 0; z < 8; z++)
        {
            if (_ledCfg[z] == 0x1E || ((availBits >> z) & 1) == 0) continue;
            Zones.Add(new RgbZone
            {
                Index = z,
                Name = ZoneNames[z],
                Kind = z is 2 or 3 or 7 ? RgbZoneKind.Addressable : RgbZoneKind.Fixed,
                LedCount = _ledCfg[z],
                RgSwap = ((swapBits >> z) & 1) != 0,
            });
        }
        return Zones.Count > 0;
    }

    /// Vom Nutzer gesetzt: Rot/Grün am Mainboard tauschen
    public bool SwapRgFix { get; set; }

    /// Farbreihenfolge neu lesen (ein anderes Programm wie OpenRGB kann sie geändert haben)
    public void RefreshConfig()
    {
        var swap = Transfer(Msg(0x14, 0x03));
        if (swap == null || swap.Length <= 4) return;
        byte bits = swap[4];
        foreach (var z in Zones) z.RgSwap = ((bits >> z.Index) & 1) != 0;
        RgbSettings.Log($"Konfig neu gelesen: Tausch {bits:X2}");
    }

    /// Effekt einer Zone setzen. speed 0–100 (100 = schnell)
    public bool SetZone(RgbZone z, byte mode, Color c, int speed)
    {
        byte sp = (byte)Math.Clamp(255 - speed * 255 / 100, 0, 255);
        if (SwapRgFix) c = Color.FromArgb(c.G, c.R, c.B);
        byte first = z.RgSwap ? c.R : c.G, second = z.RgSwap ? c.G : c.R;
        return Transfer(Msg(0x10, (byte)z.Index, (3, mode), (4, first), (5, second), (6, c.B), (7, sp), (8, 0xFF))) != null;
    }

    /// LED-Anzahl eines ARGB-Anschlusses (1–100)
    public bool SetLedCount(RgbZone z, int count)
    {
        _ledCfg[z.Index] = (byte)Math.Clamp(count, 1, 100);
        z.LedCount = _ledCfg[z.Index];
        var fields = Enumerable.Range(0, 8).Select(i => (3 + i, _ledCfg[i])).ToArray();
        return Transfer(Msg(0x15, 0x02, fields)) != null;
    }

    // ----- Direkt-Modus: jede LED einzeln (für die eigenen Effekte von Toast Temperatur) -----
    public bool Direct { get; private set; }

    public void EnterDirect()
    {
        Transfer(Msg(0x15, 0x03, (3, 0)));                  // R/G-Tausch aus (sonst flackert es bei jedem Bild)
        foreach (var z in Zones) Transfer(Msg(0x10, (byte)z.Index, (3, 0x0F), (7, 0xE0), (8, 0xFF)));
        Direct = true;
    }

    public void ExitDirect()
    {
        if (!Direct) return;
        byte bits = 0;
        foreach (var z in Zones) if (z.RgSwap) bits |= (byte)(1 << z.Index);
        Transfer(Msg(0x15, 0x03, (3, bits)));
        Direct = false;
    }

    /// Ein Bild schicken: Farben je Zone (Reihenfolge wie Zones), lückenlos hintereinander
    public bool WriteFrame(IReadOnlyList<Color[]> perZone)
    {
        var bytes = new List<byte>(1024);
        int capacity = 0;
        for (int i = 0; i < Zones.Count; i++)
        {
            var z = Zones[i];
            var cols = i < perZone.Count ? perZone[i] : Array.Empty<Color>();
            for (int l = 0; l < z.LedCount; l++)
            {
                var c = l < cols.Length ? cols[l] : Color.Black;
                bool sw = z.RgSwap ^ SwapRgFix;
                bytes.Add(sw ? c.R : c.G);
                bytes.Add(sw ? c.G : c.R);
                bytes.Add(c.B);
            }
            capacity += z.Kind == RgbZoneKind.Addressable ? 100 : z.LedCount;
        }
        int total = (capacity + 8) * 3;
        while (bytes.Count < total) bytes.Add(0);

        int pos = 0;
        bool first = true;
        while (pos < bytes.Count)
        {
            var b = new byte[64];
            b[0] = 0x10;
            b[2] = 0xFF;
            b[3] = first ? (byte)0xE3 : (byte)0xE4;
            if (first) b[6] = 0xFF;
            b[63] = 0x65;
            int offset = first ? 8 : 4, cap = first ? 54 : 57;
            for (int k = 0; k < cap && pos < bytes.Count; k++) b[offset + k] = bytes[pos++];
            if (Transfer(b, 120) == null && LastError != null) return false;
            first = false;
        }
        return true;
    }

    /// Im Mainboard speichern – bleibt dann auch ohne Toast Temperatur und nach dem Neustart
    public bool Commit() => Transfer(Msg(0x12, 0x00)) != null;

    public void Dispose() => _dev.Dispose();
}

// ---------------------------------------------------------------------------
// Einstellungen (%AppData%\TempMonitor\rgb.json)
// ---------------------------------------------------------------------------
sealed class RgbZoneSettings
{
    public int Mode { get; set; } = 1;          // Hardware-Modus, TempMode = Temperaturfarbe
    public int Color { get; set; } = unchecked((int)0xFF3B82F6);
    public int Speed { get; set; } = 50;
}

sealed class RgbGroup
{
    public string Name { get; set; } = "Gruppe";
    /// Abschnitte (Gerät#Kanal) in Reihenfolge
    public List<string> Members { get; set; } = new();
    public CustomEffect Effect { get; set; } = new();
    /// Effekt läuft über alle Mitglieder hinweg (wie ein langer Streifen)
    public bool Continuous { get; set; } = true;
    /// Ablauf: 0 = jeder Kanal für sich, 1 = durchgehend LED für LED, 2 = Lüfter für Lüfter (Lauflicht durch den PC); -1 = aus Continuous
    public int Flow { get; set; } = -1;
    [System.Text.Json.Serialization.JsonIgnore] public int Mode => Flow >= 0 ? Flow : (Continuous ? 1 : 0);
    public bool Open { get; set; } = true;
    [System.Text.Json.Serialization.JsonIgnore] public bool Keep;
}

sealed class RgbSettings
{
    public const int TempMode = 100;
    public bool Sync { get; set; } = true;
    public string TempSource { get; set; } = "Max";   // CPU, GPU, Hotspot, Max
    public Dictionary<int, RgbZoneSettings> Zones { get; set; } = new();
    public bool ApplyOnStart { get; set; }
    /// Geräte, auf denen die eigenen Effekte NICHT laufen sollen
    public List<string> DisabledTargets { get; set; } = new();
    /// OpenRGB automatisch mitstarten: null = noch nicht gefragt
    public bool? OpenRgbAuto { get; set; }
    /// Geräte, bei denen Rot und Grün vertauscht ankommen (Häkchen in der Geräteliste)
    public List<string> SwapRG { get; set; } = new();
    /// Eigene Effekte, aber das Mainboard läuft mit seinen eigenen (stabilen) Effekten
    public bool BoardHardware { get; set; } = true;
    public bool BoardFollowMigrated { get; set; } = true;
    /// Mainboard-Anschlüsse ohne Beleuchtung: werden bei eigenen Effekten nicht angesprochen (weniger Befehle = weniger Blitze)
    public List<int> BoardZonesOff { get; set; } = new();
    /// Farbbefehle pro Sekunde ans Mainboard bei eigenen Effekten (mehr = weicher, aber mehr Blitz-Gefahr bei manchen Controllern)
    public int BoardFps { get; set; } = 4;
    public bool BoardWearMigrated { get; set; } = true;
    /// Mainboard: jede LED einzeln (Direktmodus, experimentell) statt einer Farbe je Zone
    public bool BoardPerLed { get; set; }
    /// Warnlicht: alle LEDs pulsieren rot, solange eine Temperatur über der Warngrenze liegt oder die Pumpe ausfällt
    public bool WarnLight { get; set; } = true;
    /// Nachtmodus: Beleuchtung in einem Zeitraum dimmen
    public bool NightDim { get; set; }
    public int NightFrom { get; set; } = 22;
    public int NightTo { get; set; } = 7;
    public int NightLevel { get; set; } = 20;
    /// Nollie 8: LEDs je Kanal (0 = Kanal aus)
    public List<int> NollieLeds { get; set; } = new() { 30, 30, 30, 30, 30, 30, 30, 30 };
    /// Eigene Namen für Kanäle/Zonen (Schlüssel wie bei den Gruppen, z. B. „nollie8#ch3“)
    public Dictionary<string, string> Names { get; set; } = new();
    /// Wie viele Lüfter hängen an einem Kanal (für „Lüfter für Lüfter“), Standard 1
    public Dictionary<string, int> FanCount { get; set; } = new();
    /// Gruppen: Kanäle/Zonen mit eigenem Effekt
    public List<RgbGroup> Groups { get; set; } = new();
    /// Nollie-Speicher: was der Nollie ohne Toast Temperatur und beim Hochfahren zeigt
    public NollieHwSettings NollieHw { get; set; } = new();
    /// Zuletzt über OpenRGB gefundene Geräte – fehlt eines, wird OpenRGB einmal neu gestartet
    public List<string> KnownOpenRgb { get; set; } = new();
    /// Mainboard-Beleuchtung ganz aus (z. B. wenn alle Lüfter am Nollie hängen)
    public bool BoardOff { get; set; }
    /// Reiter RGB: erweiterte Einstellungen aufgeklappt
    public bool ShowAdvanced { get; set; }
    /// Reiter RGB: aufgeklappte Bereiche
    public bool OpenGroups { get; set; }
    public bool OpenExtras { get; set; }
    public bool OpenNollie { get; set; }

    /// true = eigene Effekte von Toast Temperatur (jede LED einzeln), false = Effekte des Mainboards
    public bool Custom { get; set; } = true;
    public CustomEffect Effect { get; set; } = CustomEffect.Presets[0].Effect.Clone();

    static readonly string Dir = Path.Combine(AppPaths.Config);
    static readonly string FilePath = Path.Combine(Dir, "rgb.json");

    public static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(Path.Combine(Dir, "rgb.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}{Environment.NewLine}");
        }
        catch { }
    }

    public static RgbSettings Load()
    {
        try
        {
            if (SafeFile.ReadJson<RgbSettings>(FilePath) is string json)
            {
                var s = JsonSerializer.Deserialize<RgbSettings>(json) ?? new();
                // Einmalig: Mainboard standardmäßig mit eigenen (stabilen) Effekten, die dem eigenen Effekt folgen
                if (!json.Contains("\"BoardFollowMigrated\"")) { s.BoardHardware = true; s.BoardFollowMigrated = true; }
                // Schutz: ASRock speichert jede Einstellung im Controller-Speicher -> Software-Dauersteuerung nutzt ihn ab
                if (!json.Contains("\"BoardWearMigrated\"")) { s.BoardHardware = true; s.BoardPerLed = false; s.BoardWearMigrated = true; if (s.BoardFps > 4) s.BoardFps = 4; }
                return s;
            }
        }
        catch { }
        return new();
    }

    /// Momentaufnahme für den Effekt-Thread: die Oberfläche darf Gruppen ändern, während gezeichnet wird
    public sealed record Layout(RgbGroup[] Groups, Dictionary<string, int> GroupOf, Dictionary<string, int> FanCount, HashSet<string> SwapRG);
    volatile Layout? _layout;

    public Layout Current => _layout ?? Publish();

    Layout Publish()
    {
        var groups = Groups.Select(g => new RgbGroup { Name = g.Name, Members = g.Members.ToList(), Effect = g.Effect, Continuous = g.Continuous, Flow = g.Flow }).ToArray();
        var of = new Dictionary<string, int>();
        for (int i = 0; i < groups.Length; i++) foreach (var m in groups[i].Members) of.TryAdd(m, i);
        return _layout = new Layout(groups, of, new(FanCount), SwapRG.ToHashSet());
    }

    static readonly object _saveGate = new();

    public void Save()
    {
        try { Publish(); } catch { _layout = null; }
        try
        {
            Directory.CreateDirectory(Dir);
            lock (_saveGate) SafeFile.Write(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public RgbZoneSettings For(int zone)
    {
        if (!Zones.TryGetValue(zone, out var z)) { z = new(); Zones[zone] = z; }
        return z;
    }
}

// ---------------------------------------------------------------------------
// Steuerung: Einstellungen anwenden, Temperaturfarbe nachführen
// ---------------------------------------------------------------------------
sealed class RgbService
{
    public PolychromeUsb? Device { get; private set; }
    /// Eigene Effekte aktiv? Ohne Mainboard-Controller immer – aber ohne die gespeicherte Einstellung zu ändern
    /// (sonst ging „Mainboard-Effekte“ verloren, wenn der Controller beim Start einmal nicht gefunden wurde)
    public bool Custom => Settings.Custom || Device == null;
    public List<IRgbTarget> Targets { get; } = new();
    public OpenRgbClient OpenRgb { get; } = new();
    /// Geräte haben sich geändert (OpenRGB verbunden, Oasis gefunden …)
    public event Action? TargetsChanged;
    public RgbSettings Settings { get; }
    readonly Func<KeySensors?> _keys;
    readonly Dictionary<int, Color> _lastTempColor = new();
    readonly Dictionary<int, DateTime> _lastTempWrite = new();

    /// Warnlicht aktiv (Temperatur über Warngrenze oder Pumpenalarm)
    public volatile bool Alarm;
    /// 1 = normal, kleiner = Nachtmodus gedimmt
    public volatile float NightFactor = 1;
    bool _night, _boardAlarm;
    DateTime _alarmSince, _hotLast;

    public bool IsNight(DateTime now)
    {
        int h = now.Hour, f = Math.Clamp(Settings.NightFrom, 0, 23), t = Math.Clamp(Settings.NightTo, 0, 23);
        return f == t ? false : f < t ? h >= f && h < t : h >= f || h < t;
    }

    /// Jede Sekunde: Warnlicht und Nachtmodus nachführen
    void UpdateOverlays()
    {
        var k = _keys();
        var a = AppSettings.Instance;
        bool hot = k != null && (k.Cpu?.Value >= a.WarnCpu || k.Gpu?.Value >= a.WarnGpu || k.Hotspot?.Value >= a.WarnHotspot);
        if (hot) _hotLast = DateTime.Now;
        bool pump = FanController.Current?.PumpAlarm != null;
        // Nach dem Abkühlen noch 15 s rot halten, damit es nicht hin- und herspringt
        bool alarm = Settings.WarnLight && (pump || hot || (DateTime.Now - _hotLast).TotalSeconds < 15 && _hotLast != default);
        if (alarm && !Alarm) { _alarmSince = DateTime.Now; RgbSettings.Log("Warnlicht an" + (pump ? " (Pumpe)" : " (Temperatur)")); }
        if (!alarm && Alarm) RgbSettings.Log("Warnlicht aus");
        Alarm = alarm;

        bool night = Settings.NightDim && IsNight(DateTime.Now);
        NightFactor = night ? Math.Clamp(Settings.NightLevel, 5, 100) / 100f : 1f;

        if (Device == null) return;
        bool boardHw = !Custom || BoardNative;
        // Mainboard mit eigenen Effekten: Warnlicht als EIN Befehl (eingebautes Blitzen in Rot), danach zurück
        if (boardHw && alarm != _boardAlarm)
        {
            _boardAlarm = alarm;
            if (alarm) foreach (var z in Device.Zones) Device.SetZone(z, 0x02, Color.Red, 90);
            else ReapplyBoard();
        }
        if (night != _night)
        {
            _night = night;
            RgbSettings.Log(night ? "Nachtmodus an" : "Nachtmodus aus");
            if (boardHw && !alarm) ReapplyBoard();
        }
    }

    void ReapplyBoard()
    {
        _lastTempColor.Clear();
        if (Custom) ApplyBoardFromCustom(); else ApplyAll();
    }

    static Color Dim(Color c, float f) => f >= 1 ? c : Color.FromArgb((int)(c.R * f), (int)(c.G * f), (int)(c.B * f));

    public RgbService(PolychromeUsb? dev, Func<KeySensors?> keys)
    {
        _keys = keys;
        Settings = RgbSettings.Load();
        Engine = new EffectEngine(this);
        if (dev != null) UseBoard(dev);
#if DEMO
        Targets.Add(new DemoRgbTarget { Id = "demo1", Name = "Corsair Vengeance RGB", Kind = "OpenRGB", Segments = new[] { 10 } });
        Targets.Add(new DemoRgbTarget { Id = "demo2", Name = "Nollie 32", Kind = "ARGB-Controller", Segments = new[] { 60, 60, 40, 24 } });
#endif
        ProbeHid();
        Task.Run(Diagnose);
        if (Custom) Engine.Start();
        if (!Custom ? Settings.ApplyOnStart : BoardNative) Task.Run(() => { if (Custom) ApplyBoardFromCustom(); else ApplyAll(); });
        OpenRgb.Changed += Wake;
        new Thread(Discover) { IsBackground = true, Name = "RGB-Suche" }.Start();
        if (Settings.OpenRgbAuto == true && Custom) StartOpenRgb();
    }

    void UseBoard(PolychromeUsb dev)
    {
        dev.SwapRgFix = Settings.SwapRG.Contains("polychrome");
        Device = dev;
        lock (Targets) Targets.Insert(0, new PolychromeTarget(dev, () => Settings.BoardPerLed, z => !Settings.BoardZonesOff.Contains(z), () => Settings.BoardFps));
    }

    /// Fehlende USB-Geräte suchen – nicht nur beim Start: manche melden sich nach dem Hochfahren erst nach einer Weile
    bool ProbeHid()
    {
        bool changed = false;
        void Try<T>(Func<IRgbTarget?> probe) where T : IRgbTarget
        {
            lock (Targets) if (Targets.Any(t => t is T)) return;
            if (probe() is not IRgbTarget t) return;
            lock (Targets) Targets.Add(t);
            changed = true;
        }
        Try<IteKeyboardTarget>(IteKeyboardTarget.Probe);
        Try<Ite8291Keyboard>(Ite8291Keyboard.Probe);
        Try<Ite8291Lightbar>(Ite8291Lightbar.Probe);
        Try<NollieTarget>(() => NollieTarget.Probe(() => Settings.NollieLeds));
        return changed;
    }

    public EffectEngine Engine { get; }

    /// Einmal je Start: welche Beleuchtungs-Hardware gibt es? (nur lesen) -> rgb.log
    static void Diagnose()
    {
        try
        {
            var all = Hid.DescribeAll();
            RgbSettings.Log($"HID-Geräte ({all.Count}): " + string.Join(" | ", all));
            if (UniwillEc.Current is UniwillEc ec)
            {
                var regs = new ushort[] { 0x0740, 0x0766, 0x0767, 0x078C, 0x1801, 0x1802, 0x1803, 0x1805, 0x1808 };
                RgbSettings.Log("Laptop-EC: " + string.Join(" ", regs.Select(r => $"{r:X4}={(ec.Read(r) is byte b ? b.ToString("X2") : "--")}")));
            }
        }
        catch (Exception ex) { RgbSettings.Log("Diagnose: " + ex.Message); }
    }

    readonly AutoResetEvent _wake = new(false);
    volatile bool _closing;
    int _boardProbes, _missingTries;
    bool _openRgbHelped;
    DateTime _started = DateTime.Now;

    /// Gleich nachsehen statt auf die nächste Runde zu warten
    public void Wake() => _wake.Set();

    /// Im Hintergrund: fehlende Geräte suchen. Sofort bei USB-Änderungen und OpenRGB-Meldungen, sonst alle 30 s
    /// (in den ersten zwei Minuten alle 5 s, weil nach dem Hochfahren vieles erst nach und nach bereit ist)
    void Discover()
    {
        while (!_closing)
        {
            DiscoverOnce();
            bool early = (DateTime.Now - _started).TotalSeconds < 120;
            if (_wake.WaitOne(early || OpenRgb.NeedsRefresh || OpenRgb.Missing > 0 && _missingTries < 4 ? 5000 : 30000))
                Thread.Sleep(700);   // mehrere Meldungen kurz hintereinander zusammenfassen
        }
    }

    public void RescanNow() => Wake();

    readonly object _discoverGate = new();

    void DiscoverOnce()
    {
        if (_closing) return;
        lock (_discoverGate)
        {
            try
            {
                bool changed = ProbeHid();
                if (Device == null && _boardProbes++ < 6 && PolychromeUsb.Probe() is PolychromeUsb dev)
                {
                    UseBoard(dev);
                    changed = true;
                    if (!Custom) { Engine.Stop(); if (Settings.ApplyOnStart) ApplyAll(); }
                    else if (BoardNative) ApplyBoardFromCustom();
                }

                // OpenRGB abgestürzt oder beendet, obwohl es mitlaufen soll -> wieder starten
                if (Settings.OpenRgbAuto == true && Custom && !OpenRgb.Connected && OpenRgbManager.RestartIfDied()) _started = DateTime.Now;

                bool retryMissing = OpenRgb.Missing > 0 && _missingTries < 4;
                if (!OpenRgb.Connected || OpenRgb.NeedsRefresh || retryMissing)
                {
                    if (retryMissing) _missingTries++;
                    bool ok = OpenRgb.Connected ? OpenRgb.Refresh() : OpenRgb.Connect();
                    if (ok && OpenRgb.Missing == 0) _missingTries = 0;
                    changed |= SyncOpenRgb(ok);
                }
                CheckExpected();
                if (changed) TargetsChanged?.Invoke();
            }
            catch (Exception ex) { RgbSettings.Log("Suche: " + ex.Message); }
        }
    }

    DateTime? _openRgbGone;

    /// OpenRGB-Geräte abgleichen: bekannte behalten (nur neu zuordnen), neue dazu, verschwundene erst nach 45 s entfernen –
    /// so flackert weder die Beleuchtung noch die Oberfläche, wenn OpenRGB kurz neu einliest
    bool SyncOpenRgb(bool ok)
    {
        bool changed = false;
        lock (Targets)
        {
            var old = Targets.OfType<OpenRgbTarget>().ToList();
            if (!ok)
            {
                if (old.Count == 0) { _openRgbGone = null; return false; }
                _openRgbGone ??= DateTime.Now;
                if ((DateTime.Now - _openRgbGone.Value).TotalSeconds < 45) return false;
                Targets.RemoveAll(t => t is OpenRgbTarget);
                return true;
            }
            _openRgbGone = null;
            var keep = new HashSet<OpenRgbTarget>();
            foreach (var (key, dev) in OpenRgbTarget.Keys(OpenRgb.Devices))
            {
                if (old.FirstOrDefault(o => o.Name == key) is OpenRgbTarget t) { changed |= !t.Rebind(dev); keep.Add(t); }
                else { Targets.Add(new OpenRgbTarget(OpenRgb, dev, key)); changed = true; }
            }
            changed |= Targets.RemoveAll(t => t is OpenRgbTarget o && old.Contains(o) && !keep.Contains(o)) > 0;
        }
        return changed;
    }

    /// Fehlt ein OpenRGB-Gerät, das zuletzt noch da war, OpenRGB einmal neu starten: es sucht nur beim Start
    /// und übersieht dabei gelegentlich Geräte, die noch nicht bereit waren
    void CheckExpected()
    {
        if (!OpenRgb.Connected || OpenRgb.NeedsRefresh) return;
        List<string> now;
        lock (Targets) now = Targets.OfType<OpenRgbTarget>().Select(t => t.Name).ToList();
        var missing = Settings.KnownOpenRgb.Except(now).ToList();
        if (missing.Count > 0 && !_openRgbHelped && OpenRgbManager.Mine)
        {
            if ((DateTime.Now - _started).TotalSeconds < 45) return;   // OpenRGB sucht evtl. noch
            _openRgbHelped = true;
            RgbSettings.Log("OpenRGB: " + string.Join(", ", missing) + " fehlt – starte OpenRGB einmal neu");
            OpenRgb.Dispose();
            OpenRgbManager.Stop();
            OpenRgbManager.Start();
            _started = DateTime.Now;
            return;
        }
        // Auch nach dem Neustart nicht da: abgesteckt -> nicht weiter danach suchen
        if (!now.ToHashSet().SetEquals(Settings.KnownOpenRgb) && (missing.Count == 0 || (DateTime.Now - _started).TotalSeconds > 45))
        {
            Settings.KnownOpenRgb = now;
            Settings.Save();
        }
    }

    /// Verbindung eines Geräts für die Anzeige
    public (int Level, string Text) LinkState(IRgbTarget t)
    {
        if (!IsEnabled(t)) return (-1, "aus");
        if (t is OpenRgbTarget && (!OpenRgb.Connected || OpenRgb.NeedsRefresh)) return (1, "verbindet neu …");
        return Engine.Worker(t) switch
        {
            null => (Engine.Running ? 1 : -1, Engine.Running ? "startet …" : "bereit"),
            { State: RgbWorker.Link.Ok } w => (0, w.Reconnects > 0 ? $"verbunden ({w.Reconnects}× neu verbunden)" : "verbunden"),
            { State: RgbWorker.Link.Starting } => (1, "startet …"),
            _ => (2, "antwortet nicht – wird neu verbunden"),
        };
    }

    public bool IsEnabled(IRgbTarget t)
    {
        if (Settings.DisabledTargets.Contains(t.Id)) return false;
        // ASRock-Mainboard nie über OpenRGB (dessen Direktmodus flackert dort) – Toast Temperatur steuert es selbst
        if (Device != null && IsBoardViaOpenRgb(t)) return false;
        // Nollie steuert Toast Temperatur selbst – nicht zusätzlich über OpenRGB
        if (t is OpenRgbTarget on && on.Name.Contains("Nollie", StringComparison.OrdinalIgnoreCase) && HasOwnNollie) return false;
        if (BoardNative && Device != null && t is PolychromeTarget) return false;
        return true;
    }

    /// OpenRGB kennt das ASRock-Mainboard (dann läuft der Effekt dort über OpenRGB)
    public bool OpenRgbHasBoard
    {
        get
        {
            lock (Targets)
                return Targets.Any(x => x is OpenRgbTarget o && IsEnabledRaw(o)
                    && (o.Name.Contains("ASRock", StringComparison.OrdinalIgnoreCase) || o.Name.Contains("Polychrome", StringComparison.OrdinalIgnoreCase)));
        }
    }

    bool HasOwnNollie { get { lock (Targets) return Targets.Any(x => x is NollieTarget); } }

    static bool IsBoardViaOpenRgb(IRgbTarget t) =>
        t is OpenRgbTarget o && (o.Name.Contains("ASRock", StringComparison.OrdinalIgnoreCase) || o.Name.Contains("Polychrome", StringComparison.OrdinalIgnoreCase));

    bool IsEnabledRaw(IRgbTarget t) => !Settings.DisabledTargets.Contains(t.Id);

    public float? Temperature() => _keys()?.Value(Settings.TempSource);

    /// Zwischen Mainboard-Effekten und eigenen Effekten umschalten
    public void SetCustom(bool on)
    {
        if (Device == null) on = true;
        Settings.Custom = on;
        Settings.Save();
        if (on)
        {
            Engine.Start();
            if (Settings.OpenRgbAuto == true) StartOpenRgb();
            if (BoardNative && Device != null) Task.Run(ApplyBoardFromCustom);
        }
        else Task.Run(() =>
        {
            Engine.Stop();
            // Mainboard-Effekte: OpenRGB darf nicht dazwischenfunken
            OpenRgbManager.Stop();
            Thread.Sleep(800);
            try { Device?.RefreshConfig(); } catch { }
            ApplyAll();
        });
    }

    /// Beim Beenden: eigene Effekte stoppen, das Mainboard übernimmt mit seinen Effekten
    /// OpenRGB starten und danach mehrmals nachsehen, bis sein SDK-Server bereit ist
    /// Alles neu suchen: auch OpenRGB neu starten (findet dann z. B. Tastatur/Maus nach Energiesparmodus wieder)
    public void FullRescan()
    {
        Task.Run(() =>
        {
            if (Settings.OpenRgbAuto == true && OpenRgbManager.Installed)
            {
                try { OpenRgb.Dispose(); } catch { }
                OpenRgbManager.Stop();
                _started = DateTime.Now;
                _missingTries = _boardProbes = 0;
                StartOpenRgb();   // beendet auch ein übrig gebliebenes eigenes OpenRGB
            }
            DiscoverOnce();
        });
    }

    public void StartOpenRgb()
    {
        Task.Run(async () =>
        {
            OpenRgbManager.Start();
            foreach (int s in new[] { 3, 3, 4, 5, 8, 15, 20 })
            {
                await Task.Delay(s * 1000);
                if (_closing) return;
                DiscoverOnce();
                if (OpenRgb.Connected)
                {
                    if (Device != null && (!Custom || BoardNative))
                    {
                        await Task.Delay(1500);
                        try { Device.RefreshConfig(); if (Custom) ApplyBoardFromCustom(); else ApplyAll(); } catch { }
                    }
                    break;
                }
            }
        });
    }

    public void Shutdown()
    {
        if (_closing) return;
        _closing = true;
        _wake.Set();
        try { OpenRgb.Dispose(); } catch { }
        try { OpenRgbManager.Stop(); } catch { }
        if (!Engine.Running) return;
        Engine.Stop();
        try { ApplyAll(); } catch { }
    }

    public static readonly (string Name, byte Mode)[] Modes =
    {
        ("Aus", 0x00), ("Statisch", 0x01), ("Atmen", 0x02), ("Blitzen", 0x03), ("Farbwechsel", 0x04),
        ("Zufall", 0x05), ("Welle", 0x07), ("Feder", 0x08), ("Stapeln", 0x09), ("Füllen", 0x0A),
        ("Scannen", 0x0B), ("Neon", 0x0C), ("Wasser", 0x0D), ("Regenbogen", 0x0E),
        ("Temperatur als Farbe", RgbSettings.TempMode),
    };

    public void Apply(RgbZone z)
    {
        if (Device == null) return;
        var s = Settings.For(z.Index);
        if (s.Mode == RgbSettings.TempMode)
        {
            _lastTempColor.Remove(z.Index);
            TickTemperature(force: true);
            return;
        }
        if (_boardAlarm) return;
        if (!Device.SetZone(z, (byte)s.Mode, Dim(Color.FromArgb(s.Color), NightFactor), s.Speed))
            RgbSettings.Log($"{z.Name}: Senden fehlgeschlagen ({Device.LastError})");
    }

    /// Mainboard läuft mit seinem eingebauten Effekt: im Mischbetrieb immer – sonst automatisch, wenn der eigene
    /// Effekt genau dem eingebauten entspricht (dann butterweich, ohne die Blitze beim Farbwechsel per Software)
    public bool BoardNative => Settings.BoardOff || Settings.BoardHardware || EffectFitsBoard();

    bool EffectFitsBoard()
    {
        var fx = Settings.Effect;
        bool one = fx.Colors.Count <= 1;
        return fx.Type switch
        {
            EffectType.Breathing => one && fx.MinLevel == 0 && fx.FadeInMs == 0 && fx.HoldOnMs == 0 && fx.FadeOutMs == 0 && fx.HoldOffMs == 0,
            EffectType.RainbowWave or EffectType.ColorCycle => true,
            EffectType.Gradient => one,
            _ => false,
        };
    }

    (byte Mode, string Name) BoardMode() => Settings.Effect.Type switch
    {
        EffectType.Breathing => (0x02, "Atmen"),
        EffectType.ColorCycle => (0x04, "Farbwechsel"),
        EffectType.Sparkle => (0x05, "Zufall"),
        EffectType.Wave or EffectType.RainbowWave => (0x07, "Welle"),
        EffectType.Comet => (0x0B, "Scannen"),
        EffectType.Fire => (0x0C, "Neon"),
        EffectType.LavaLamp or EffectType.Tide or EffectType.Aurora => (0x07, "Welle"),
        EffectType.Fireflies => (0x05, "Zufall"),
        EffectType.Ember => (0x02, "Atmen"),
        EffectType.TempWave => ((byte)RgbSettings.TempMode, "Temperatur als Farbe"),
        _ => (0x01, "Statisch"),
    };

    public string BoardFollowText()
    {
        var fx = Settings.Effect;
        var c = fx.Colors.Count > 0 ? Color.FromArgb(fx.Colors[0]) : Color.FromArgb(0, 120, 255);
        return $"{BoardMode().Name}, erste Farbe (#{c.R:X2}{c.G:X2}{c.B:X2}), Tempo {Math.Min(fx.Speed, 100):0.#} %";
    }

    /// Mischbetrieb: Mainboard-Effekt aus dem eigenen Effekt ableiten (Typ, erste Farbe × Helligkeit, Tempo)
    public void ApplyBoardFromCustom()
    {
        if (Device == null || !BoardNative) return;
        if (Settings.BoardOff)
        {
            // Aus: jede Zone einmal auf „Aus“ (ein Befehl je Zone, schont den Controller)
            foreach (var z in Device.Zones) Settings.For(z.Index).Mode = 0x00;
            Settings.Save();
            ApplyAll();
            return;
        }
        var fx = Settings.Effect;
        var c = fx.Colors.Count > 0 ? Color.FromArgb(fx.Colors[0]) : Color.FromArgb(0, 120, 255);
        float b = Math.Clamp(fx.Brightness, 5, 100) / 100f;
        c = Color.FromArgb((int)(c.R * b), (int)(c.G * b), (int)(c.B * b));
        var mode = BoardMode().Mode;
        foreach (var z in Device.Zones)
        {
            var s = Settings.For(z.Index);
            s.Mode = mode; s.Color = c.ToArgb(); s.Speed = (int)Math.Clamp(fx.Speed, 0, 100);
        }
        Settings.Save();
        ApplyAll();
    }

    public void ApplyAll()
    {
        if (Device == null) return;
        foreach (var z in Device.Zones) Apply(z);
    }

    /// Farbe aus Temperatur: unter 45 °C blau, 60 grün, 75 gelb, ab 88 rot
    public static Color TempColor(float t)
    {
        (float T, Color C)[] stops =
        {
            (45, Color.FromArgb(40, 120, 255)), (60, Color.FromArgb(40, 220, 90)),
            (75, Color.FromArgb(255, 200, 0)), (88, Color.FromArgb(255, 30, 20)),
        };
        if (t <= stops[0].T) return stops[0].C;
        for (int i = 1; i < stops.Length; i++)
        {
            if (t > stops[i].T) continue;
            float f = (t - stops[i - 1].T) / (stops[i].T - stops[i - 1].T);
            var a = stops[i - 1].C; var b = stops[i].C;
            return Color.FromArgb((int)(a.R + (b.R - a.R) * f), (int)(a.G + (b.G - a.G) * f), (int)(a.B + (b.B - a.B) * f));
        }
        return stops[^1].C;
    }

    /// Jede Sekunde: Zonen im Temperatur-Modus nachführen (nur bei spürbarer Änderung senden)
    public NollieTarget? MemoryNollie { get { lock (Targets) return Targets.OfType<NollieTarget>().FirstOrDefault(t => t.SupportsMemory); } }
    string? _nolPending;
    DateTime _nolPendingSince, _nolChecked;
    volatile bool _nolWriting;
    public string NollieStatus { get; private set; } = "";

    /// Nollie-Speicher aktuell halten: geändert und 10 s lang unverändert -> einmal schreiben (nur Unterschiede lösen ein Schreiben aus)
    void NollieMemoryTick()
    {
        var hw = Settings.NollieHw;
        if (!hw.Enabled || _nolWriting || (DateTime.Now - _nolChecked).TotalSeconds < 3) return;
        _nolChecked = DateTime.Now;
        if (MemoryNollie is not NollieTarget nol) return;
        var cmds = NollieHw.Build(hw, Settings.Effect, Settings.NollieLeds, NollieChannelEffect);
        if (cmds.Count == 0) return;
        string sig = NollieHw.Signature(cmds);
        if (sig == hw.LastWritten) { _nolPending = null; return; }
        if (sig != _nolPending) { _nolPending = sig; _nolPendingSince = DateTime.Now; NollieStatus = "Änderung erkannt – wird gleich in den Nollie geschrieben …"; return; }
        if ((DateTime.Now - _nolPendingSince).TotalSeconds < 10) return;
        WriteNollie(nol, cmds, sig);
    }

    /// Effekt eines Nollie-Kanals: aus seiner Gruppe, sonst der Haupt-Effekt
    CustomEffect NollieChannelEffect(int ch)
    {
        string key = $"nollie8#ch{ch + 1}";
        return Settings.Groups.FirstOrDefault(g => g.Members.Contains(key))?.Effect ?? Settings.Effect;
    }

    /// Sofort schreiben (Knopf)
    public void WriteNollieNow()
    {
        if (MemoryNollie is not NollieTarget nol) { NollieStatus = "Kein Nollie mit neuer Firmware gefunden."; return; }
        var cmds = NollieHw.Build(Settings.NollieHw, Settings.Effect, Settings.NollieLeds, NollieChannelEffect);
        if (cmds.Count == 0) { NollieStatus = "Kein Kanal hat LEDs – bitte LED-Zahlen eintragen."; return; }
        WriteNollie(nol, cmds, NollieHw.Signature(cmds));
    }

    void WriteNollie(NollieTarget nol, List<byte[]> cmds, string sig)
    {
        _nolWriting = true;
        Task.Run(() =>
        {
            try
            {
                bool ok = nol.WriteMemory(cmds);
                if (ok)
                {
                    Settings.NollieHw.LastWritten = sig;
                    Settings.Save();
                    NollieStatus = $"Im Nollie gespeichert ({DateTime.Now:HH:mm:ss}).";
                    RgbSettings.Log($"Nollie-Speicher geschrieben ({cmds.Count} Befehle): {NollieHw.Describe(Settings.NollieHw, Settings.Effect)}");
                }
                else NollieStatus = "Schreiben fehlgeschlagen – Details im RGB-Protokoll.";
            }
            catch (Exception ex) { NollieStatus = "Fehler: " + ex.Message; RgbSettings.Log("Nollie-Speicher: " + ex.Message); }
            finally { _nolPending = null; _nolWriting = false; }
        });
    }

    public void TickTemperature(bool force = false)
    {
        try { UpdateOverlays(); } catch (Exception ex) { RgbSettings.Log("Warnlicht: " + ex.Message); }
        try { NollieMemoryTick(); } catch (Exception ex) { RgbSettings.Log("Nollie-Speicher: " + ex.Message); }
        if ((Custom && !BoardNative) || Device == null || _boardAlarm) return;
        if (_keys()?.Value(Settings.TempSource) is not float t) return;
        var col = Dim(TempColor(t), NightFactor);
        foreach (var z in Device!.Zones)
        {
            if (Settings.For(z.Index).Mode != RgbSettings.TempMode) continue;
            // Schonend: der Controller speichert jede Änderung -> höchstens alle 30 s und nur bei deutlicher Farbänderung
            if (!force && _lastTempColor.TryGetValue(z.Index, out var last)
                && (Math.Abs(last.R - col.R) + Math.Abs(last.G - col.G) + Math.Abs(last.B - col.B) < 40
                    || (DateTime.Now - _lastTempWrite.GetValueOrDefault(z.Index)).TotalSeconds < 30)) continue;
            if (Device.SetZone(z, 0x01, col, 50)) { _lastTempColor[z.Index] = col; _lastTempWrite[z.Index] = DateTime.Now; }
        }
    }
}

// ---------------------------------------------------------------------------
// Reiter "RGB"
// ---------------------------------------------------------------------------
sealed class RgbView : PagePanel
{
    readonly RgbService _svc;
    float K => Dpi.K(this);
    int S(float px) => (int)(px * K);

    public RgbView(RgbService svc)
    {
        _svc = svc;
        _svc.TargetsChanged += OnTargetsChanged;
        Refill(Build);
        _poll.Tick += (_, _) => RefreshLinks();
        _poll.Start();
    }

    readonly System.Windows.Forms.Timer _poll = new() { Interval = 1000 };
    readonly List<(IRgbTarget Target, Label Text)> _links = new();

    /// Verbindung je Gerät laufend anzeigen
    void RefreshLinks()
    {
        if (!Visible) return;
        foreach (var (t, l) in _links)
        {
            if (l.IsDisposed) continue;
            var (level, text) = _svc.LinkState(t);
            string s = "●  " + text;
            if (l.Text == s) continue;
            l.Text = s;
            l.ForeColor = level switch { 0 => Theme.Cool, 1 => Theme.Ok, 2 => Theme.Hot, _ => Theme.Muted };
        }
    }

    async void SetupOpenRgb()
    {
        var st = _svc.Settings;
        if (MessageBox.Show(FindForm(),
                "OpenRGB jetzt einrichten?\n\nToast Temperatur lädt OpenRGB (Open Source, GPL-2.0) einmalig von codeberg.org/OpenRGB herunter " +
                "und startet es künftig automatisch unsichtbar mit. Danach laufen die eigenen Effekte über OpenRGB.",
                "OpenRGB einrichten", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        using var progress = new ProgressForm("OpenRGB wird eingerichtet …");
        progress.Show(FindForm());
        bool ok = OpenRgbManager.Installed || await OpenRgbManager.InstallAsync(new Progress<string>(m => progress.Text = m));
        progress.Close();
        if (!ok)
        {
            MessageBox.Show(FindForm(), OpenRgbManager.Status + "\n\nAlternativ: OpenRGB von openrgb.org selbst installieren und den SDK-Server starten.",
                "OpenRGB", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        st.OpenRgbAuto = true;
        st.Save();
        _svc.StartOpenRgb();
        RebuildSoon();
        MessageBox.Show(FindForm(), "OpenRGB ist eingerichtet und startet gerade. In ca. 10–30 Sekunden erscheinen die Geräte hier, " +
            "beim Mainboard steht dann „läuft gerade über OpenRGB“.", "OpenRGB", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void OnTargetsChanged()
    {
        // kommt aus dem Such-Thread
        try { if (!IsDisposed && FindForm() is { IsHandleCreated: true } f) f.BeginInvoke(() => { if (!IsDisposed) RebuildSoon(); }); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _svc.TargetsChanged -= OnTargetsChanged; _poll.Dispose(); _debounce?.Dispose(); }
        base.Dispose(disposing);
    }

    void Add(Control c) => AddFull(c);

    void Build()
    {
        var st = _svc.Settings;
        List<IRgbTarget> targets;
        lock (_svc.Targets) targets = _svc.Targets.ToList();

        BeginTab("Effekt");
        if (_svc.Custom) BuildCustom(); else BuildHardware();

        BeginTab("Geräte");
        _links.Clear();
        var top = new SettingsCard(K);

        // ----- Geräte -----
        // Mainboard steht unten als eigene Zeile, ASRock über OpenRGB wird nie benutzt
        var list = targets.Where(t => t is not PolychromeTarget && !(_svc.Device != null && t is OpenRgbTarget o
            && (o.Name.Contains("ASRock") || o.Name.Contains("Polychrome")))).ToList();
        top.Note(list.Count == 0 && _svc.Device == null ? "Noch keine RGB-Geräte gefunden." : "Geräte – Haken = eigener Effekt läuft dort:", muted: list.Count == 0);
        foreach (var t in list)
        {
            var tt = t;
            int leds = t.Segments.Sum();
            top.Check($"{t.Name}   ·   {t.Kind}, {leds} LED{(leds == 1 ? "" : "s")}", !st.DisabledTargets.Contains(t.Id), v =>
            {
                if (v) st.DisabledTargets.Remove(tt.Id); else if (!st.DisabledTargets.Contains(tt.Id)) st.DisabledTargets.Add(tt.Id);
                st.Save();
            });
            _links.Add((t, top.SideNote("●  …")));
            // ARGB-Controller über OpenRGB: LED-Anzahl je Kanal – neue Kanäle haben oft 0 LEDs
            if (t is OpenRgbTarget ot && ot.Device.Resizable)
            {
                var dev = ot.Device;
                top.Note("      ↳ LEDs je Kanal (0 = Kanal aus):", muted: true);
                for (int zi = 0; zi < dev.Zones.Count; zi++)
                {
                    var z = dev.Zones[zi];
                    if (z.Max <= z.Min) continue;
                    int idx = zi;
                    top.Numbers(($"      {z.Name}", (float)z.Leds, z.Min, Math.Min(z.Max, 1000), "LEDs",
                        (Action<float>)(v => Debounce(() => { ot.Client.ResizeZone(dev, idx, (int)v); _svc.RescanNow(); }))));
                }
            }
            if (t is NollieTarget)
            {
                top.Note("      ↳ LEDs je Kanal (0 = Kanal aus, höchstens 126; Lüfter hintereinander = Summe, Verteiler-Hub = LEDs eines Lüfters):", muted: true);
                while (st.NollieLeds.Count < NollieTarget.Channels) st.NollieLeds.Add(0);
                for (int row = 0; row < 2; row++)
                {
                    var items = new List<(string, float, int, int, string, Action<float>)>();
                    for (int c = row * 4; c < row * 4 + 4; c++)
                    {
                        int cc = c;
                        string nm = st.Names.TryGetValue($"nollie8#ch{c + 1}", out var cn) ? $" ({cn})" : "";
                        items.Add(($"{(c % 4 == 0 ? "      " : "")}Kanal {c + 1}{nm}", (float)st.NollieLeds[c], 0, NollieTarget.MaxLeds, "",
                            (Action<float>)(v => { st.NollieLeds[cc] = (int)v; st.Save(); })));
                    }
                    top.Numbers(items.ToArray());
                }
            }
        }

        // ----- Mainboard: folgt / aus / Software -----
        if (_svc.Device != null && _svc.Custom)
        {
            int cur = st.BoardOff ? 1 : st.BoardHardware ? 0 : 2;
            var box = top.Combo("Mainboard-Beleuchtung:", new[]
            {
                "Folgt dem Effekt (eingebaute Effekte, schonend)",
                "Aus",
                "Eigener Effekt per Software (Risiko, siehe Hinweis)",
            }, cur, i =>
            {
                if (i == cur) return;
                if (i == 2 && MessageBox.Show(FindForm(),
                        "Achtung – Risiko für das Mainboard:\n\n" +
                        "Der RGB-Controller dieses ASRock-Mainboards speichert jede Farbänderung in seinem internen Speicher. " +
                        "Werden eigene Effekte per Software gesteuert, schreibt Toast Temperatur laufend neue Farben – das kann diesen " +
                        "Speicher mit der Zeit abnutzen und die Mainboard-Beleuchtung dauerhaft beschädigen. Außerdem blitzt es dabei.\n\n" +
                        "Trotzdem per Software steuern? (auf eigene Gefahr, höchstens wenige Farbbefehle pro Sekunde)",
                        "Mainboard-Beleuchtung – bitte bestätigen", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    RebuildSoon();
                    return;
                }
                st.BoardOff = i == 1;
                st.BoardHardware = i != 2;
                if (i == 2) st.DisabledTargets.Remove("polychrome");
                st.Save();
                if (i != 2) Task.Run(_svc.ApplyBoardFromCustom);
                RebuildSoon();
            });
            box.Width = S(380);
            if (!st.BoardOff)
                top.Note(st.BoardHardware ? "      ↳ Das Mainboard zeigt: " + _svc.BoardFollowText() + "." :
                    "      ↳ Bekommt den eigenen Effekt per Software (eine Farbe je Anschluss). Kann blitzen.", muted: true);
        }

        var rivals = RgbRivals.Running();
        if (rivals.Count > 0)
            top.Note("⚠ Läuft gleichzeitig: " + string.Join(", ", rivals) + ". Diese Programme steuern die Beleuchtung auch und funken dazwischen " +
                     "(Flackern, wilde Farben). Bitte beenden und aus dem Autostart nehmen.", muted: false);
        top.Buttons(("Geräte neu suchen", () => _svc.FullRescan()));
        Add(top);

        if (_svc.Custom) BuildGroups(targets);
        BeginTab("Warnlicht & Nacht");
        BuildExtrasContent();
        if (targets.OfType<NollieTarget>().FirstOrDefault() is NollieTarget nol)
        {
            BeginTab("Nollie-Speicher");
            BuildNollieMemoryContent(nol);
        }
        BeginTab("Erweitert");
        BuildAdvanced(targets);
        RefreshLinks();
    }

    /// Nollie-Speicher: Beleuchtung im Nollie ablegen (läuft beim Hochfahren und ohne Toast Temperatur)
    void BuildNollieMemoryContent(NollieTarget nol)
    {
        var st = _svc.Settings;
        var hw = st.NollieHw;
        var c = new SettingsCard(K);
        if (!nol.SupportsMemory)
        {
            c.Note("Dieser Nollie hat noch die alte Firmware. Zum Speichern einmal mit NollieRGB (nolliergb.com) auf die neue Firmware aktualisieren.", muted: false);
            Add(c);
            return;
        }
        void Changed() { st.Save(); RebuildSoon(); }
        c.Check("Beleuchtung im Nollie speichern (läuft dann auch beim Hochfahren, im Energiesparmodus und ohne Toast Temperatur)", hw.Enabled,
            v => { hw.Enabled = v; if (v) hw.LastWritten = ""; Changed(); });
        if (hw.Enabled)
        {
            var src = c.Combo("Ohne Toast Temperatur:", new[] { "Passend zu meinem Effekt (automatisch)", "Eigener Nollie-Effekt", "Aus" },
                Math.Clamp(hw.Source, 0, 2), i => { hw.Source = i; Changed(); });
            src.Width = S(300);
            if (hw.Source == 1)
            {
                c.Check("Jeder Kanal eigener Effekt (wie die Canvas in NollieRGB)", hw.PerChannel, v => { hw.PerChannel = v; Changed(); });
                if (!hw.PerChannel) FxEditor(c, "", hw.All, Changed);
                else
                    for (int ch = 0; ch < NollieTarget.Channels; ch++)
                        if (ch < st.NollieLeds.Count && st.NollieLeds[ch] > 0) FxEditor(c, $"Kanal {ch + 1}{(st.Names.TryGetValue($"nollie8#ch{ch + 1}", out var cn) ? " (" + cn + ")" : "")}: ", hw.For(ch), Changed);
            }
            c.Space(6);
            var boot = c.Combo("Beim Einschalten:", new[] { "Kein Start-Effekt" }.Concat(NollieHw.BootNames).ToArray(),
                Math.Clamp(hw.BootEffect + 1, 0, NollieHw.BootNames.Length), i => { hw.BootEffect = i - 1; Changed(); });
            boot.Width = S(220);
            if (hw.BootEffect >= 0)
            {
                c.Numbers(("Tempo", (float)hw.BootStep, 1, 10, "", (Action<float>)(v => { hw.BootStep = (int)v; st.Save(); })));
                ColorButtons(c, ("Farbe", hw.BootColor, v => hw.BootColor = v));
            }
            int[] idles = { 0, 5, 10, 30, 60 };
            c.Combo("Nollie übernimmt nach:", new[] { "ca. 3 s (Standard)", "5 s", "10 s", "30 s", "60 s" },
                Math.Max(0, Array.IndexOf(idles, hw.IdleSeconds)), i => { hw.IdleSeconds = idles[i]; st.Save(); });
            c.Note(NollieHw.Describe(hw, st.Effect), muted: false);
            var status = c.Note(_svc.NollieStatus.Length > 0 ? _svc.NollieStatus
                : hw.LastWritten.Length > 0 ? "Gespeicherter Stand ist aktuell." : "Wird nach der ersten Änderung bzw. in ca. 10 s gespeichert.");
            c.Buttons(("Jetzt in den Nollie schreiben", () => { _svc.WriteNollieNow(); status.Text = "Wird geschrieben …"; }));
            c.Note("Geschrieben wird nur bei Änderungen (schont den Speicher). Firmware und Bootloader werden nie angefasst.");
        }
        else
        {
            c.Note(NollieHw.Describe(hw, st.Effect));
            if (hw.LastWritten.Length > 0)
                c.Note("Hinweis: Im Nollie liegt noch der früher von Toast Temperatur gespeicherte Effekt. Zum Ändern einschalten (z. B. „Aus“ oder ruhiger Effekt) – " +
                       "oder mit NollieRGB überschreiben.", muted: false);
        }
        Add(c);
    }

    void FxEditor(SettingsCard c, string prefix, NollieFx f, Action changed)
    {
        var st = _svc.Settings;
        var box = c.Combo(prefix + "Nollie-Effekt:", NollieHw.EffectNames, Math.Clamp(f.Effect, 0, NollieHw.EffectNames.Length - 1),
            i => { f.Effect = i; changed(); });
        box.Width = S(220);
        var u = NollieHw.Uses(f.Effect);
        if (f.Effect == 0) return;
        var nums = new List<(string, float, int, int, string, Action<float>)>
        {
            ("      Helligkeit", f.Brightness, 0, 100, "%", v => { f.Brightness = (int)v; st.Save(); }),
        };
        if (u.Step) nums.Add(("Tempo", f.Step, 1, 10, "", v => { f.Step = (int)v; st.Save(); }));
        if (u.Size) nums.Add(("Größe", f.Size, 0, 50, "", v => { f.Size = (int)v; st.Save(); }));
        if (u.Delay) nums.Add(("Verzögerung", f.Delay, 0, 8, "", v => { f.Delay = (int)v; st.Save(); }));
        c.Numbers(nums.ToArray());
        if (u.Step) c.Numbers(("      Bildzeit (höher = langsamer)", f.FrameMs, 10, 255, "ms", (Action<float>)(v => { f.FrameMs = (int)v; st.Save(); })));
        var cols = new List<(string, int, Action<int>)>();
        if (u.Colors1) cols.Add(("Farbe 1", f.Color1, v => f.Color1 = v));
        if (u.Color2) cols.Add(("Farbe 2", f.Color2, v => f.Color2 = v));
        if (u.Color3) cols.Add(("Farbe 3", f.Color3, v => f.Color3 = v));
        if (cols.Count > 0) ColorButtons(c, cols.ToArray());
    }

    void ColorButtons(SettingsCard c, params (string Label, int Value, Action<int> Set)[] items)
    {
        var st = _svc.Settings;
        c.Buttons(items.Select(it => (it.Label, (Action)(() =>
        {
            using var dlg = new ColorDialog { Color = Color.FromArgb(it.Value), FullOpen = true };
            if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
            it.Set(dlg.Color.ToArgb());
            st.Save();
            RebuildSoon();
        }))).ToArray());
        var btns = c.Controls.OfType<Button>().TakeLast(items.Length).ToList();
        for (int i = 0; i < btns.Count; i++)
        {
            var col = Color.FromArgb(items[i].Value);
            btns[i].BackColor = col;
            btns[i].ForeColor = col.GetBrightness() > 0.55f ? Color.Black : Color.White;
        }
    }

    /// Selten gebraucht: Steuerungsart, Rot/Grün-Tausch, OpenRGB, Mainboard-Anschlüsse
    void BuildAdvanced(List<IRgbTarget> targets)
    {
        var st = _svc.Settings;
        var adv = new SettingsCard(K);
        if (_svc.Device != null)
        {
            var mb = adv.Combo("Steuerung:", new[] { "Einfache Mainboard-Effekte (nur Farbe + Tempo, laufen auch ohne Toast Temperatur)", "Eigene Effekte (alle Einstellungen)" },
                _svc.Custom ? 1 : 0, i => { _svc.SetCustom(i == 1); RebuildSoon(); });
            mb.Width = S(420);
        }
        adv.Note("Rot und Grün vertauscht? Häkchen beim betroffenen Gerät:", muted: false);
        foreach (var t in targets.Where(t => !(_svc.Device != null && t is OpenRgbTarget o && (o.Name.Contains("ASRock") || o.Name.Contains("Polychrome")))))
        {
            var tt = t;
            adv.Check("      " + t.Name, st.SwapRG.Contains(t.Id), v =>
            {
                if (v) { if (!st.SwapRG.Contains(tt.Id)) st.SwapRG.Add(tt.Id); } else st.SwapRG.Remove(tt.Id);
                st.Save();
                if (tt is PolychromeTarget && _svc.Device != null)
                {
                    _svc.Device.SwapRgFix = v;
                    if (!_svc.Custom) Task.Run(_svc.ApplyAll);
                }
            });
        }

        // OpenRGB (für Maus, Tastatur, RAM … von anderen Herstellern)
        if (st.OpenRgbAuto != true)
        {
            adv.Note("OpenRGB (für Maus, Tastatur, RAM, Grafikkarte anderer Hersteller): Toast Temperatur lädt es einmalig von codeberg.org/OpenRGB " +
                     "(Open Source, ca. 20 MB) und startet es danach unsichtbar mit.", muted: false);
            adv.Buttons(("OpenRGB einrichten", () => SetupOpenRgb()));
        }
        else
            adv.Check("OpenRGB automatisch mitstarten", true, v => { st.OpenRgbAuto = v; st.Save(); if (!v) OpenRgbManager.Stop(); else _svc.StartOpenRgb(); });
        adv.Note("OpenRGB: " + _svc.OpenRgb.Status);
        adv.Buttons(("Geräte neu suchen", () => _svc.FullRescan()));
        Add(adv);

        if (_svc.Device is PolychromeUsb board)
        {
            var info = new SettingsCard(K);
            info.Note("Mainboard: " + string.Join(" · ", board.Zones.Select(z => z.Kind == RgbZoneKind.Addressable ? $"{z.Name} ({z.LedCount} LEDs)" : z.Name)));
            if (_svc.Custom && !st.BoardHardware && !st.BoardOff)
                info.Numbers(("Farbbefehle pro Sekunde ans Mainboard (wenig = schonender)", (float)Math.Clamp(st.BoardFps, 1, 5), 1, 5, "",
                    (Action<float>)(v => { st.BoardFps = (int)v; st.Save(); })));
            info.Note("Benutzte Anschlüsse – nur wo wirklich Beleuchtung dranhängt:", muted: false);
            foreach (var z in board.Zones)
            {
                var zz = z;
                info.Check("      " + z.Name, !st.BoardZonesOff.Contains(z.Index), v =>
                {
                    if (v) st.BoardZonesOff.Remove(zz.Index); else if (!st.BoardZonesOff.Contains(zz.Index)) st.BoardZonesOff.Add(zz.Index);
                    st.Save();
                });
            }
            foreach (var z in board.Zones.Where(z => z.Kind == RgbZoneKind.Addressable))
            {
                var zz = z;
                info.Numbers(($"LEDs an {z.Name}", (float)z.LedCount, 1, 100, "", (Action<float>)(v => Debounce(() => board.SetLedCount(zz, (int)v)))));
            }
            info.Note("Hub am ARGB-Anschluss: als LED-Anzahl die des längsten Geräts eintragen (oder die Summe, wenn hintereinander geschaltet).");
            Add(info);
        }
    }

    void BuildExtrasContent()
    {
        var st = _svc.Settings;
        var c = new SettingsCard(K);
        c.Check("Warnlicht: alles pulsiert rot, wenn es kritisch wird (Warngrenzen aus Einstellungen → Warnungen, Pumpenausfall)",
            st.WarnLight, v => { st.WarnLight = v; st.Save(); });
        c.Check("Nachtmodus: Beleuchtung nachts dimmen", st.NightDim, v => { st.NightDim = v; st.Save(); _svc.TickTemperature(force: true); });
        c.Numbers(
            ("von", (float)st.NightFrom, 0, 23, "Uhr", (Action<float>)(v => { st.NightFrom = (int)v; st.Save(); })),
            ("bis", (float)st.NightTo, 0, 23, "Uhr", (Action<float>)(v => { st.NightTo = (int)v; st.Save(); })),
            ("Helligkeit", (float)st.NightLevel, 5, 100, "%", (Action<float>)(v => { st.NightLevel = (int)v; st.Save(); })));
        c.Note("Beim Mainboard wird nur beim Wechsel einmal umgeschaltet – das schont den Controller-Speicher.");
        Add(c);
    }

    void BuildHardware()
    {
        var st = _svc.Settings;
        var hw = new SettingsCard(K);
        hw.Check("Alle Anschlüsse gleich einstellen", st.Sync, v => { st.Sync = v; st.Save(); RebuildSoon(); });
        string[] sources = { "CPU", "GPU", "Hotspot", "Max" };
        hw.Combo("„Temperatur als Farbe“ nach:", new[] { "CPU", "Grafikkarte", "GPU-Hot-Spot", "Höchster Wert von CPU und GPU" },
            Array.IndexOf(sources, st.TempSource), i => { st.TempSource = sources[i]; st.Save(); _svc.TickTemperature(force: true); });
        hw.Note("Temperatur-Farbe: unter 45 °C blau · 60 °C grün · 75 °C gelb · ab 88 °C rot");
        hw.Check("Beim Start von Toast Temperatur die Einstellungen anwenden", st.ApplyOnStart, v => { st.ApplyOnStart = v; st.Save(); });
        hw.Buttons(("Im Mainboard speichern", () =>
        {
            bool ok = _svc.Device!.Commit();
            MessageBox.Show(FindForm(), ok
                ? "Gespeichert. Die Beleuchtung bleibt jetzt auch ohne Toast Temperatur und nach einem Neustart so.\n(„Temperatur als Farbe“ funktioniert nur, solange Toast Temperatur läuft.)"
                : "Speichern fehlgeschlagen: " + _svc.Device!.LastError, "RGB");
        }));
        Add(hw);

        var zones = st.Sync ? _svc.Device!.Zones.Take(1).ToList() : _svc.Device!.Zones;
        foreach (var z in zones)
        {
            Add(new SectionHeader(st.Sync ? "Alle Anschlüsse" : z.Name, Theme.Muted) { Height = S(34), Margin = new Padding(S(6), S(10), S(6), S(2)) });
            Add(BuildZone(z, st.Sync));
        }
    }

    void BuildCustom() => BuildCustom(_svc.Settings.Effect, "Haupt-Effekt", e => _svc.Settings.Effect = e, main: true);

    /// Effekt-Einstellungen – für den Haupt-Effekt oder den Effekt einer Gruppe
    void BuildCustom(CustomEffect fx, string title, Action<CustomEffect> replace, bool main)
    {
        var st = _svc.Settings;
        void Save()
        {
            st.Save();
            if (main && _svc.BoardNative && _svc.Device != null) Debounce(() => Task.Run(_svc.ApplyBoardFromCustom));
        }

        if (main)
        {
            Add(new SectionHeader(st.Groups.Count > 0 ? "Haupt-Effekt (alles, was keiner Gruppe zugeordnet ist)" : "Eigener Effekt", Theme.Muted)
                { Height = S(34), Margin = new Padding(S(6), S(10), S(6), S(2)) });
            Add(new LedPreview(_svc.Engine) { Height = S(46), Margin = new Padding(S(6), S(2), S(6), S(4)) });
        }

        var c = new SettingsCard(K);
        var presetNames = new[] { "– Voreinstellung wählen –" }.Concat(CustomEffect.Presets.Select(p => p.Name)).ToArray();
        c.Combo("Voreinstellung:", presetNames, 0, i =>
        {
            if (i <= 0) return;
            replace(CustomEffect.Presets[i - 1].Effect.Clone());
            Save();
            RebuildSoon();
        });
        var types = Enum.GetValues<EffectType>();
        c.Combo("Effekt:", types.Select(CustomEffect.Name).ToArray(), Array.IndexOf(types, fx.Type), i => { fx.Type = types[i]; Save(); RebuildSoon(); });
        c.Note(fx.Type switch
        {
            EffectType.Breathing => "Wird heller und dunkler, bei jedem Atemzug die nächste Farbe.",
            EffectType.Wave => "Die Farben laufen als Welle durch die LEDs.",
            EffectType.RainbowWave => "Alle Regenbogenfarben laufen durch (Farben unten werden nicht genutzt).",
            EffectType.Gradient => "Farbverlauf über alle LEDs – bei Geschwindigkeit 0 steht er still.",
            EffectType.Comet => "Ein Lichtpunkt mit Schweif läuft durch. Farbe 1 = Komet, Farbe 2 = Hintergrund.",
            EffectType.Sparkle => "Zufällige LEDs funkeln auf. Letzte Farbe = Hintergrund (ab 3 Farben).",
            EffectType.ColorCycle => "Alle LEDs wechseln gemeinsam durch die Farben.",
            EffectType.Fire => "Flackern wie Feuer aus den gewählten Farben.",
            EffectType.LavaLamp => "Einzelne weiche Farbblasen (je Farbe eine) treiben langsam hin und her und verschmelzen, wo sie sich treffen. Breite = Größe der Blasen.",
            EffectType.Tide => "Brandung: das Wasser läuft den Streifen hinauf und zieht sich wieder zurück, vorne der helle Kamm (Farbe 1 = Tiefe, letzte = Gischt).",
            EffectType.Fireflies => "Einzelne weiche Lichter glimmen langsam auf, treiben ein Stück und verlöschen wieder. Letzte Farbe = Hintergrund (ab 3 Farben).",
            EffectType.Aurora => "Polarlicht: Farbbänder ziehen langsam in eine Richtung, helle Schleier wandern darüber hinweg – mit dunklen Lücken dazwischen.",
            EffectType.Stars => "Dunkler Himmel, einzelne Sterne funkeln langsam auf und verblassen wieder. Letzte Farbe = Himmel (ab 2 Farben).",
            EffectType.Rain => "Tropfen fallen an zufälligen Stellen, von jedem läuft ein Lichtring nach beiden Seiten und verklingt. Breite = wie weit die Ringe laufen.",
            EffectType.Mist => "Farbschwaden ziehen wie Nebel durch die LEDs – organisch, ohne erkennbares Muster.",
            EffectType.Wipe => "Eine Lichtfront läuft durch und schaltet alles an, danach eine dunkle Front, die alles wieder ausmacht – mit „Durchgehend“ " +
                                "z. B. erst die ganze Tastatur, dann weiter zur Maus und durch den PC. Mehrere Farben = jede neue Welle in der nächsten Farbe.",
            EffectType.Pendulum => "Ein weiches Licht schwingt wie ein Pendel hin und her und wechselt dabei die Farbe. Breite = Größe des Lichts.",
            EffectType.Ember => "Warme Glut, die ganz ruhig an- und abschwillt – jede LED ein wenig anders. Schön mit „Dunkelste Stufe“ 20–40 %.",
            _ => "Farbe zeigt die Temperatur (blau → rot), dazu eine sanfte Welle.",
        });
        Add(c);

        if (fx.Type is not (EffectType.RainbowWave or EffectType.TempWave))
        {
            Add(new SectionHeader("Farben", Theme.Muted) { Height = S(30), Margin = new Padding(S(6), S(6), S(6), S(2)) });
            Add(new ColorListEditor(fx.Colors, Save));
        }

        var p = new SettingsCard(K);
        p.Step = 0.5m;   // fein einstellbar: Pfeile = 0,5er-Schritte, eintippen auf 0,1 genau
        bool timed = fx.Type is EffectType.Comet or EffectType.Wipe;
        if (timed) p.Numbers(("Helligkeit", fx.Brightness, 1, 100, "%", (Action<float>)(v => { fx.Brightness = v; Save(); })));
        else p.Numbers(
            ("Geschwindigkeit", fx.Speed, 0, 500, "%", (Action<float>)(v => { fx.Speed = v; Save(); })),
            ("Helligkeit", fx.Brightness, 1, 100, "%", (Action<float>)(v => { fx.Brightness = v; Save(); })));
        p.Numbers(
            ("Dunkelste Stufe", fx.MinLevel, 0, 100, "%", (Action<float>)(v => { fx.MinLevel = v; Save(); })),
            ("Weichheit / Fade", fx.Softness, 0, 100, "%", (Action<float>)(v => { fx.Softness = v; Save(); })));
        p.Step = 1;
        p.Note("Geschwindigkeit: 100 % = Grundtempo, bis 500 % für ruhige Effekte. Dunkelste Stufe: 0 % = geht ganz aus. " +
               "Weichheit: 0 % = harte Wechsel, 100 % = ganz weich.");
        if (fx.Type == EffectType.Breathing)
        {
            p.Note("Atmen – Zeiten in Millisekunden (0 = automatisch aus der Geschwindigkeit):", muted: false);
            p.NumberWidth = 80;
            var a = p.Numbers(
                ("Einblenden", (float)fx.FadeInMs, 0, 20000, "ms", (Action<float>)(v => { fx.FadeInMs = (int)v; Save(); })),
                ("Hell halten", (float)fx.HoldOnMs, 0, 20000, "ms", (Action<float>)(v => { fx.HoldOnMs = (int)v; Save(); })));
            var b = p.Numbers(
                ("Ausblenden", (float)fx.FadeOutMs, 0, 20000, "ms", (Action<float>)(v => { fx.FadeOutMs = (int)v; Save(); })),
                ("Dunkel halten", (float)fx.HoldOffMs, 0, 20000, "ms", (Action<float>)(v => { fx.HoldOffMs = (int)v; Save(); })));
            p.NumberWidth = 0;
            foreach (var n in a.Concat(b)) n.Increment = 100;
            p.Note("Beispiel „nie ganz aus, höchstens 80 %“: Helligkeit 80 %, Dunkelste Stufe 30 %.");
        }
        else if (!timed)
        {
            p.Step = 0.5m;
            p.Numbers(("Breite (LEDs je Welle / Schweif / Blase)", fx.Width, 1, 300, "LEDs", (Action<float>)(v => { fx.Width = v; Save(); })));
            p.Step = 1;
            p.Note("Die Breite wird höchstens so groß wie der Streifen gerechnet (z. B. ein Lüfter mit 8 LEDs) – bei „Durchgehend“ zählt die Gesamtlänge.");
        }
        string? dens = fx.Type switch
        {
            EffectType.Rain => "Tropfen-Dichte",
            EffectType.Stars => "Sterne-Dichte",
            EffectType.Sparkle => "Funken-Dichte",
            EffectType.Fireflies => "Anzahl Glühwürmchen",
            EffectType.LavaLamp => "Anzahl Blasen",
            _ => null,
        };
        if (dens != null)
        {
            p.Step = 0.5m;
            p.Numbers((dens, fx.Density, 5, 500, "%  (100 = Standard)", (Action<float>)(v => { fx.Density = v; Save(); })));
            p.Step = 1;
        }
        p.Check("Richtung umkehren", fx.Reverse, v => { fx.Reverse = v; Save(); });
        p.Check("Von der Mitte aus (gespiegelt)", fx.Mirror, v => { fx.Mirror = v; Save(); });
        if (fx.Type == EffectType.Comet)
        {
            p.Step = 0.1m;
            p.Numbers(("Ein Durchlauf dauert", fx.CometPassSec, 0, 120, "s", (Action<float>)(v => { fx.CometPassSec = Math.Max(0.2f, v); Save(); })),
                      ("Abstand zur nächsten Welle", fx.GapSec, 0, 120, "s", (Action<float>)(v => { fx.GapSec = v; Save(); })));
            p.Numbers(("Eine LED leuchtet nach", fx.CometTailSec, 0, 30, "s", (Action<float>)(v => { fx.CometTailSec = v; Save(); })),
                      ("glimmt vorher an", fx.CometHeadSec, 0, 10, "s", (Action<float>)(v => { fx.CometHeadSec = v; Save(); })));
            p.Step = 1;
            p.Note("Abstand: so viele Sekunden nach der ersten Welle kommt die zweite hinterher (0 = erst, wenn die erste ganz durch ist) – " +
                   "kleiner als der Durchlauf = mehrere Wellen gleichzeitig. „Leuchtet nach“ = wie lange der Schweif an einer Stelle zu sehen ist, " +
                   "„glimmt vorher an“ = weiches Anlaufen (0 = springt an). Bei „Lüfter für Lüfter“ gilt der Durchlauf je Lüfter.");
            p.Check("Hin und her (statt immer in eine Richtung)", fx.Bounce, v => { fx.Bounce = v; Save(); });
        }
        if (fx.Type == EffectType.Wipe)
        {
            p.Step = 0.1m;
            p.NumberWidth = 72;
            p.Numbers(("Hell-Teil", fx.WipeOnPct, 1, 400, "%", (Action<float>)(v => { fx.WipeOnPct = v; Save(); })),
                      ("Dunkel-Teil", fx.WipeOffPct, 0, 400, "%", (Action<float>)(v => { fx.WipeOffPct = v; Save(); })));
            p.Numbers(("Front braucht für alles", fx.WipePassSec, 0, 120, "s", (Action<float>)(v => { fx.WipePassSec = Math.Max(0.2f, v); Save(); })),
                      ("Kante weich", fx.WipeEdgePct, 0, 100, "%", (Action<float>)(v => { fx.WipeEdgePct = v; Save(); })));
            p.NumberWidth = 0;
            p.Step = 1;
            float cyc = fx.WipePassSec * (fx.WipeOnPct + fx.WipeOffPct) / 100f;
            p.Note($"Längen in % des Streifens (bei „Durchgehend“: der ganzen Gruppe). 100 % hell + 100 % dunkel = erst geht alles an, dann alles aus. " +
                   $"20 % hell + 80 % dunkel = ein Fünftel leuchtet und wandert. Eine Runde dauert {cyc:0.#} s, jede LED ist {fx.WipePassSec * fx.WipeOnPct / 100f:0.#} s hell.");
        }
        if (CustomEffect.RhythmFits(fx.Type))
        {
            p.Check("Rhythmus: Effekt im Takt hell und dunkel werden lassen (Hell-/Dunkel-Welle)", fx.Rhythm, v => { fx.Rhythm = v; Save(); RebuildSoon(); });
            if (fx.Rhythm)
            {
                p.NumberWidth = 80;
                var r1 = p.Numbers(
                    ("Einblenden", fx.RhyInMs, 0, 60000, "ms", (Action<float>)(v => { fx.RhyInMs = v; Save(); })),
                    ("Hell halten", fx.RhyOnMs, 0, 60000, "ms", (Action<float>)(v => { fx.RhyOnMs = v; Save(); })));
                var r2 = p.Numbers(
                    ("Ausblenden", fx.RhyOutMs, 0, 60000, "ms", (Action<float>)(v => { fx.RhyOutMs = v; Save(); })),
                    ("Dunkel halten", fx.RhyOffMs, 0, 60000, "ms", (Action<float>)(v => { fx.RhyOffMs = v; Save(); })));
                var r3 = p.Numbers(("Versatz je LED", fx.RhyShiftMs, 0, 5000, "ms", (Action<float>)(v => { fx.RhyShiftMs = v; Save(); })));
                p.NumberWidth = 0;
                foreach (var nn in r1.Concat(r2).Concat(r3)) nn.Increment = 50;
                float per = (fx.RhyInMs + fx.RhyOnMs + fx.RhyOutMs + fx.RhyOffMs) / 1000f;
                p.Note($"Die Welle kommt alle {per:0.##} s und ist {(fx.RhyInMs + fx.RhyOnMs + fx.RhyOutMs) / 1000f:0.##} s zu sehen. " +
                       "Versatz je LED: 0 = alle gleichzeitig, höher = die Welle läuft langsamer durch (bei „Lüfter für Lüfter“ von Lüfter zu Lüfter). " +
                       "Dunkel = „Dunkelste Stufe“.");
            }
        }
        if (fx.Type == EffectType.TempWave)
        {
            string[] sources = { "CPU", "GPU", "Hotspot", "Max" };
            p.Combo("Temperatur von:", new[] { "CPU", "Grafikkarte", "GPU-Hot-Spot", "Höchster Wert von CPU und GPU" },
                Array.IndexOf(sources, st.TempSource), i => { st.TempSource = sources[i]; Save(); });
        }
        if (main) p.Note("Eigene Effekte laufen, solange Toast Temperatur läuft. Ohne Toast Temperatur: siehe Nollie-Speicher.");
        Add(p);
    }

    /// Gruppen wie in OpenRGB: Anschlüsse/Kanäle zusammenfassen, jede Gruppe mit eigenem Effekt
    void BuildGroups(List<IRgbTarget> targets)
    {
        var st = _svc.Settings;
        var list = targets.Where(t => t is not PolychromeTarget && _svc.IsEnabled(t)).ToList();
        if (list.Sum(t => t.Segments.Length) < 2 && st.Groups.Count == 0) return;

        BeginTab("Kanäle & Gruppen");
        BuildGroupAssign(list);
        BuildGroupEditors(list);
    }

    void BuildGroupAssign(List<IRgbTarget> list)
    {
        var st = _svc.Settings;
        var c = new SettingsCard(K);
        c.Note("Jedem Kanal einen Namen geben (z. B. „Radiator“, „Front oben“), angeben wie viele Lüfter daran hängen, und einer Gruppe zuordnen → " +
               "jede Gruppe bekommt ihren eigenen Effekt (darunter). „Haupt-Effekt“ = nicht gruppiert.");
        string[] Options() => new[] { "Haupt-Effekt" }.Concat(st.Groups.Select(g => g.Name)).Append("+ neue Gruppe").ToArray();
        foreach (var t in list)
        {
            var names = t.SegmentNames;
            for (int i = 0; i < t.Segments.Length; i++)
            {
                string key = t.SegmentKey(i);
                int gi = st.Groups.FindIndex(g => g.Members.Contains(key));
                string label = $"{t.Name}{(names[i].Length > 0 ? " · " + names[i] : "")} ({t.Segments[i]} LEDs)";
                var (_, box) = c.NameCombo(label, 250, st.Names.GetValueOrDefault(key, ""), "Name, z. B. Front oben",
                    n => { if (n.Length == 0) st.Names.Remove(key); else st.Names[key] = n; st.Save(); RebuildSoon(); },
                    Options(), gi + 1, sel =>
                {
                    foreach (var g in st.Groups) g.Members.Remove(key);
                    if (sel == st.Groups.Count + 1)
                    {
                        var ng = new RgbGroup { Name = $"Gruppe {st.Groups.Count + 1}", Effect = st.Effect.Clone() };
                        st.Groups.Add(ng);
                        ng.Members.Add(key);
                    }
                    else if (sel >= 1) st.Groups[sel - 1].Members.Add(key);
                    st.Groups.RemoveAll(g => g.Members.Count == 0 && !g.Keep);
                    st.Save();
                    RebuildSoon();
                }, st.FanCount.GetValueOrDefault(key, 1), v => { if (v <= 1) st.FanCount.Remove(key); else st.FanCount[key] = v; st.Save(); });
            }
        }
        Add(c);
    }

    void BuildGroupEditors(List<IRgbTarget> list)
    {
        var st = _svc.Settings;
        for (int gi = 0; gi < st.Groups.Count; gi++)
        {
            var g = st.Groups[gi];
            const string hint = "";
            string members = string.Join(", ", g.Members.Select(m => DescribeKey(list, m)));
            var fold = Fold.Header($"{g.Name}: {CustomEffect.Name(g.Effect.Type)}   ·   {members}{hint}", g.Open, K);
            Add(fold);
            int start = Controls.Count;
            var gc = new SettingsCard(K);
            var gg = g;
            var flow = gc.Combo("Ablauf:", new[] { "Jeder Kanal für sich", "Durchgehend (LED für LED, ein langer Streifen)", "Lüfter für Lüfter (nacheinander, LEDs einzeln)", "Lüfter für Lüfter (jeder Lüfter einfarbig)" },
                g.Mode, i => { gg.Flow = i; gg.Continuous = i > 0; st.Save(); });
            flow.Width = S(330);
            gc.Note("„Lüfter“ je Kanal (in der Liste oben) = Lüfter mit eigenen LEDs. Zeigen hintereinander gesteckte Lüfter ohnehin dasselbe Bild, dort 1 eintragen.");
            if (g.Members.Count > 1)
            {
                gc.Note("Reihenfolge (z. B. von unten nach oben) – mit ▲ ▼ verschieben:", muted: false);
                for (int mi = 0; mi < g.Members.Count; mi++)
                {
                    int idx = mi;
                    string mk = g.Members[mi];
                    gc.Buttons(($"▲  {mi + 1}. {DescribeKey(list, mk)}", () =>
                    {
                        if (idx == 0) return;
                        (gg.Members[idx - 1], gg.Members[idx]) = (gg.Members[idx], gg.Members[idx - 1]);
                        st.Save(); RebuildSoon();
                    }), ("▼", () =>
                    {
                        if (idx >= gg.Members.Count - 1) return;
                        (gg.Members[idx + 1], gg.Members[idx]) = (gg.Members[idx], gg.Members[idx + 1]);
                        st.Save(); RebuildSoon();
                    }));
                }
                gc.Note("Tipp Lauflicht: Effekt „Lauflicht (Komet)“, Ablauf „Lüfter für Lüfter“, Breite = LEDs von 1–2 Lüftern (z. B. 8–16), bei Bedarf „Hin und her“.");
            }
            gc.Buttons(("Gruppe auflösen", () => { st.Groups.Remove(gg); st.Save(); RebuildSoon(); }));
            Add(gc);
            BuildCustom(g.Effect, g.Name, e => gg.Effect = e, main: false);
            string text = $"{g.Name}: {CustomEffect.Name(g.Effect.Type)}   ·   {members}";
            Fold.Bind(fold, text, Controls.Cast<Control>().Skip(start).ToList(), g.Open, v => { gg.Open = v; st.Save(); });
        }
    }

    string DescribeKey(List<IRgbTarget> targets, string key)
    {
        if (_svc.Settings.Names.TryGetValue(key, out var custom)) return custom;
        foreach (var t in targets)
            for (int i = 0; i < t.Segments.Length; i++)
                if (t.SegmentKey(i) == key) return t.SegmentNames[i].Length > 0 ? t.SegmentNames[i] : t.Name;
        return "(nicht verbunden)";
    }

    Control BuildZone(RgbZone z, bool all)
    {
        var s = _svc.Settings.For(z.Index);
        var card = new SettingsCard(K);
        int modeIdx = Math.Max(0, Array.FindIndex(RgbService.Modes, m => m.Mode == s.Mode));

        void Changed()
        {
            if (all)
            {
                // Einstellungen der ersten Zone auf alle übertragen
                foreach (var other in _svc.Device!.Zones)
                {
                    var o = _svc.Settings.For(other.Index);
                    o.Mode = s.Mode; o.Color = s.Color; o.Speed = s.Speed;
                }
            }
            _svc.Settings.Save();
            Debounce(() => { if (all) _svc.ApplyAll(); else _svc.Apply(z); });
        }

        card.Combo("Effekt:", RgbService.Modes.Select(m => m.Name).ToArray(), modeIdx, i => { s.Mode = RgbService.Modes[i].Mode; Changed(); });
        Button? colorBtn = null;
        card.Buttons(("Farbe wählen …", () =>
        {
            using var dlg = new ColorDialog { Color = Color.FromArgb(s.Color), FullOpen = true };
            if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
            s.Color = dlg.Color.ToArgb();
            if (colorBtn != null) colorBtn.BackColor = dlg.Color;
            Changed();
        }));
        colorBtn = card.Controls.OfType<Button>().LastOrDefault();
        if (colorBtn != null) { colorBtn.BackColor = Color.FromArgb(s.Color); colorBtn.ForeColor = Color.FromArgb(s.Color).GetBrightness() > 0.55f ? Color.Black : Color.White; }
        card.Numbers(("Geschwindigkeit", (float)s.Speed, 0, 100, "%", (Action<float>)(v => { s.Speed = (int)v; Changed(); })));
        if (!_svc.Custom)
        {
            card.Note("Mainboard-Effekte kann das Mainboard nur mit Farbe und Tempo. Helligkeit, „nicht ganz aus“, " +
                      "Weichheit und die Atmen-Zeiten gibt es bei den eigenen Effekten – deine Auswahl wird übernommen:");
            card.Buttons(("Mit allen Einstellungen weiter →", () => ToCustom(s)));
        }
        if (!all && z.Kind == RgbZoneKind.Addressable)
            card.Numbers(("Anzahl LEDs", (float)z.LedCount, 1, 100, "", (Action<float>)(v => Debounce(() => _svc.Device!.SetLedCount(z, (int)v)))));
        return card;
    }

    /// Mainboard-Effekt in einen gleichwertigen eigenen Effekt übernehmen und umschalten
    void ToCustom(RgbZoneSettings z)
    {
        var fx = _svc.Settings.Effect;
        var c = Color.FromArgb(z.Color);
        (EffectType type, int softness) = z.Mode switch
        {
            0x02 => (EffectType.Breathing, 80),
            0x03 => (EffectType.Breathing, 0),
            0x04 => (EffectType.ColorCycle, 80),
            0x05 => (EffectType.Sparkle, 60),
            0x07 or 0x0E => (EffectType.RainbowWave, 80),
            0x08 or 0x0B or 0x0C => (EffectType.Comet, 70),
            0x0D => (EffectType.Wave, 80),
            RgbSettings.TempMode => (EffectType.TempWave, 80),
            _ => (EffectType.Gradient, 80),
        };
        fx.Type = type;
        fx.Softness = softness;
        fx.Speed = Math.Clamp(z.Speed, 1, 100);
        fx.Brightness = z.Mode == 0x00 ? 5 : Math.Max(fx.Brightness, 5);
        if (type is EffectType.Breathing or EffectType.Gradient or EffectType.Comet or EffectType.Wave or EffectType.Sparkle)
            fx.Colors = new List<int> { c.ToArgb() };
        _svc.SetCustom(true);
        RebuildSoon();
    }

    System.Windows.Forms.Timer? _debounce;
    Action? _pending;

    void Debounce(Action a)
    {
        _pending = a;
        _debounce ??= new System.Windows.Forms.Timer { Interval = 200 };
        _debounce.Stop();
        _debounce.Tick -= OnDebounce;
        _debounce.Tick += OnDebounce;
        _debounce.Start();
    }

    void OnDebounce(object? sender, EventArgs e)
    {
        _debounce?.Stop();
        var a = _pending;
        _pending = null;
        if (a != null) Task.Run(() => { try { a(); } catch (Exception ex) { RgbSettings.Log("Fehler: " + ex.Message); } });
    }

    bool _rebuild;
    /// Neu aufbauen, mehrere Anlässe kurz hintereinander nur einmal
    void RebuildSoon()
    {
        if (_rebuild || !IsHandleCreated) { if (!IsHandleCreated) Refill(Build); return; }
        _rebuild = true;
        BeginInvoke(() => { _rebuild = false; Refill(Build); });
    }
}

// ===========================================================================
// Eigene Effekte (laufen in Toast Temperatur, jede LED einzeln)
// ===========================================================================
// Neue Effekte immer hinten anhängen (gespeichert wird die Nummer)
enum EffectType { Breathing, Wave, RainbowWave, Gradient, Comet, Sparkle, ColorCycle, Fire, TempWave, LavaLamp, Tide, Fireflies, Aurora, Ember, Stars, Rain, Mist, Pendulum, Wipe }

sealed class CustomEffect
{
    public EffectType Type { get; set; } = EffectType.Wave;
    public List<int> Colors { get; set; } = new();
    public float Speed { get; set; } = 50;        // 0–500 %
    public float Brightness { get; set; } = 100;  // 1–100
    public float Width { get; set; } = 20;        // LEDs je Wellenlänge / Schweif
    public bool Reverse { get; set; }
    /// Dunkelste Stufe 0–100 (0 = geht ganz aus)
    public float MinLevel { get; set; }
    /// Weichheit / Fade 0–100 (0 = harte Wechsel, 100 = ganz weich)
    public float Softness { get; set; } = 80;
    /// Von der Mitte nach außen (gespiegelt)
    public bool Mirror { get; set; }
    /// Dichte / Anzahl in % (Tropfen, Sterne, Funken, Glühwürmchen, Blasen) – 100 = Standard
    public float Density { get; set; } = 100;
    /// Rhythmus (für alle Effekte außer Atmen): der Effekt wird in einem festen Takt ein- und ausgeblendet.
    /// Je LED zeitlich versetzt -> eine Hell-Dunkel-Welle läuft durch. Zeiten in ms.
    public bool Rhythm { get; set; }
    public float RhyInMs { get; set; } = 800;
    public float RhyOnMs { get; set; } = 1000;
    public float RhyOutMs { get; set; } = 800;
    public float RhyOffMs { get; set; } = 2000;
    /// Versatz je LED in ms (0 = alle LEDs gleichzeitig)
    public float RhyShiftMs { get; set; } = 120;
    /// Lauflicht in Sekunden: ein Durchlauf dauert …, eine LED leuchtet … nach, glimmt … vorher an
    public float CometPassSec { get; set; } = 3;
    public float CometTailSec { get; set; } = 0.8f;
    public float CometHeadSec { get; set; } = 0.15f;
    /// Lichtwelle (an/aus): Länge des hellen und des dunklen Teils in % der Streifenlänge, Durchlauf in s, weiche Kante in %
    public float WipeOnPct { get; set; } = 100;
    public float WipeOffPct { get; set; } = 100;
    public float WipePassSec { get; set; } = 4;
    public float WipeEdgePct { get; set; } = 15;
    /// Lauflicht: so viele LEDs vor dem Kopf glimmen schon an (0 = Kopf springt hart an)
    public float HeadSoft { get; set; } = 2;
    /// Lauflicht: Pause zwischen zwei Durchläufen in Sekunden
    public float GapSec { get; set; }
    /// Lauflicht: hin und her statt immer in eine Richtung
    public bool Bounce { get; set; }
    /// Atmen: Zeiten in Millisekunden (0 = automatisch aus der Geschwindigkeit)
    public int FadeInMs { get; set; }
    public int HoldOnMs { get; set; }
    public int FadeOutMs { get; set; }
    public int HoldOffMs { get; set; }

    double _clockT = double.NaN, _clockPhase;
    /// Laufende Phase des Effekts: wächst mit „rate“ pro Sekunde. Wird die Geschwindigkeit verstellt, läuft der
    /// Effekt von der aktuellen Stelle aus schneller/langsamer weiter, statt zu springen.
    public double Clock(double t, double rate)
    {
        if (double.IsNaN(_clockT) || t < _clockT || t - _clockT > 2) _clockT = t;
        _clockPhase += (t - _clockT) * rate;
        _clockT = t;
        return _clockPhase;
    }

    /// Rhythmus nur bei Effekten ohne eigenen Hell-Dunkel-Takt (sonst überlagern sich zwei Takte)
    public static bool RhythmFits(EffectType t) =>
        t is EffectType.Wave or EffectType.Gradient or EffectType.ColorCycle or EffectType.Fire or EffectType.Ember;

    public CustomEffect Clone() => new()
    {
        Type = Type, Colors = Colors.ToList(), Speed = Speed, Brightness = Brightness, Width = Width, Reverse = Reverse,
        MinLevel = MinLevel, Softness = Softness, Mirror = Mirror, Bounce = Bounce, Density = Density, HeadSoft = HeadSoft, GapSec = GapSec,
        CometPassSec = CometPassSec, CometTailSec = CometTailSec, CometHeadSec = CometHeadSec,
        WipeOnPct = WipeOnPct, WipeOffPct = WipeOffPct, WipePassSec = WipePassSec, WipeEdgePct = WipeEdgePct,
        Rhythm = Rhythm, RhyInMs = RhyInMs, RhyOnMs = RhyOnMs, RhyOutMs = RhyOutMs, RhyOffMs = RhyOffMs, RhyShiftMs = RhyShiftMs,
        FadeInMs = FadeInMs, HoldOnMs = HoldOnMs, FadeOutMs = FadeOutMs, HoldOffMs = HoldOffMs,
    };

    public static string Name(EffectType t) => t switch
    {
        EffectType.Breathing => "Atmen",
        EffectType.Wave => "Welle",
        EffectType.RainbowWave => "Regenbogen-Welle",
        EffectType.Gradient => "Farbverlauf",
        EffectType.Comet => "Lauflicht (Komet)",
        EffectType.Sparkle => "Funkeln",
        EffectType.ColorCycle => "Farbwechsel",
        EffectType.Fire => "Feuer",
        EffectType.LavaLamp => "Lavalampe (ruhig)",
        EffectType.Tide => "Meeresrauschen (ruhig)",
        EffectType.Fireflies => "Glühwürmchen (ruhig)",
        EffectType.Aurora => "Nordlicht-Schleier (ruhig)",
        EffectType.Ember => "Glut (ruhig)",
        EffectType.Stars => "Sternenhimmel (ruhig)",
        EffectType.Rain => "Regentropfen (ruhig)",
        EffectType.Mist => "Farbnebel (ruhig)",
        EffectType.Pendulum => "Pendel (ruhig)",
        EffectType.Wipe => "Lichtwelle (an / aus)",
        _ => "Temperatur-Welle",
    };

    static int C(int r, int g, int b) => System.Drawing.Color.FromArgb(r, g, b).ToArgb();

    public static readonly (string Name, CustomEffect Effect)[] Presets =
    {
        ("Ozean", new() { Type = EffectType.Wave, Colors = { C(0, 40, 255), C(0, 200, 255), C(0, 255, 160) }, Speed = 35, Width = 30 }),
        ("Polarlicht", new() { Type = EffectType.Wave, Colors = { C(0, 255, 120), C(40, 80, 255), C(190, 0, 255) }, Speed = 25, Width = 40 }),
        ("Feuer", new() { Type = EffectType.Fire, Colors = { C(255, 30, 0), C(255, 120, 0), C(255, 200, 40) }, Speed = 60, Width = 10 }),
        ("Neon-Atmen", new() { Type = EffectType.Breathing, Colors = { C(255, 0, 200), C(0, 230, 255) }, Speed = 40 }),
        ("Sonnenuntergang", new() { Type = EffectType.Gradient, Colors = { C(255, 60, 0), C(255, 0, 90), C(120, 0, 255) }, Speed = 15, Width = 30 }),
        ("Regenbogen", new() { Type = EffectType.RainbowWave, Speed = 45, Width = 30 }),
        ("Komet", new() { Type = EffectType.Comet, Colors = { C(255, 255, 255), C(0, 60, 255) }, Speed = 55, Width = 12 }),
        ("Sternenhimmel", new() { Type = EffectType.Sparkle, Colors = { C(255, 255, 255), C(120, 160, 255), C(10, 10, 40) }, Speed = 50 }),
        ("Farbwechsel", new() { Type = EffectType.ColorCycle, Colors = { C(255, 0, 0), C(0, 255, 0), C(0, 80, 255) }, Speed = 30 }),
        ("Temperatur-Welle", new() { Type = EffectType.TempWave, Speed = 30, Width = 25 }),
        ("Lavalampe", new() { Type = EffectType.LavaLamp, Colors = { C(255, 40, 120), C(255, 120, 0), C(120, 0, 255) }, Speed = 30, Width = 25, MinLevel = 15 }),
        ("Meeresrauschen", new() { Type = EffectType.Tide, Colors = { C(0, 20, 120), C(0, 140, 255), C(150, 240, 255) }, Speed = 30, Width = 30, MinLevel = 10 }),
        ("Glühwürmchen", new() { Type = EffectType.Fireflies, Colors = { C(200, 255, 60), C(255, 200, 40), C(0, 30, 10) }, Speed = 35, Width = 3 }),
        ("Nordlicht-Schleier", new() { Type = EffectType.Aurora, Colors = { C(0, 255, 140), C(0, 160, 255), C(160, 40, 255) }, Speed = 30, Width = 30, MinLevel = 8 }),
        ("Sternenhimmel", new() { Type = EffectType.Stars, Colors = { C(255, 255, 255), C(170, 200, 255), C(0, 0, 40) }, Speed = 40, Width = 10 }),
        ("Regentropfen", new() { Type = EffectType.Rain, Colors = { C(0, 180, 255), C(120, 80, 255), C(0, 10, 40) }, Speed = 40, Width = 12 }),
        ("Farbnebel", new() { Type = EffectType.Mist, Colors = { C(255, 0, 120), C(90, 0, 255), C(0, 160, 255) }, Speed = 40, Width = 12, MinLevel = 20 }),
        ("Pendel", new() { Type = EffectType.Pendulum, Colors = { C(255, 120, 0), C(255, 0, 90) }, Speed = 40, Width = 9, MinLevel = 4 }),
        ("Lichtwelle an/aus", new() { Type = EffectType.Wipe, Colors = { C(255, 0, 40), C(255, 90, 0) }, WipeOnPct = 100, WipeOffPct = 100, WipePassSec = 4, WipeEdgePct = 15 }),
        ("Glut", new() { Type = EffectType.Ember, Colors = { C(255, 70, 0), C(255, 25, 0), C(255, 140, 20) }, Speed = 30, Width = 10, MinLevel = 25 }),
    };
}

static class EffectRenderer
{
    static readonly Random Rnd = new();
    static readonly Dictionary<(int, int), float> Sparks = new();

    /// Farbe mit Nachkommastellen (0–255 je Kanal): gerechnet wird durchgehend genau, erst ganz am Ende wird auf die
    /// 256 Stufen der LEDs gerundet – sonst entstehen bei langsamen Übergängen sichtbare Helligkeits-Sprünge
    readonly record struct Rgbf(float R, float G, float B)
    {
        public static implicit operator Rgbf(Color c) => new(c.R, c.G, c.B);
    }

    static Rgbf Lerp(Rgbf a, Rgbf b, float f)
    {
        f = Math.Clamp(f, 0, 1);
        return new(a.R + (b.R - a.R) * f, a.G + (b.G - a.G) * f, a.B + (b.B - a.B) * f);
    }

    static Rgbf Scale(Rgbf c, float f)
    {
        f = Math.Clamp(f, 0, 1);
        return new(c.R * f, c.G * f, c.B * f);
    }

    static float Hash(float x)
    {
        float v = MathF.Abs(MathF.Sin(x * 12.9898f) * 43758.5453f);
        return v - MathF.Floor(v);
    }

    /// Weiches Rauschen in Ort und Zeit (0..1)
    static float Noise(float x, float y)
    {
        int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
        float fx = x - ix, fy = y - iy;
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        float H(int a, int b) => Hash(a * 57.31f + b * 131.7f + 0.37f);
        float top = H(ix, iy) + (H(ix + 1, iy) - H(ix, iy)) * fx;
        float bot = H(ix, iy + 1) + (H(ix + 1, iy + 1) - H(ix, iy + 1)) * fx;
        return top + (bot - top) * fy;
    }

    // Zeitliches Glätten der Rundung: der Rundungsrest einer LED wird ins nächste Bild mitgenommen, so entstehen
    // Zwischenstufen (z. B. 12,5 = abwechselnd 12 und 13) und langsame Übergänge wirken stufenlos
    static readonly Dictionary<(int, int), (float R, float G, float B)> Residue = new();

    static Color Quantize(int zone, int idx, Rgbf c)
    {
        Residue.TryGetValue((zone, idx), out var e);
        int Q(float v, ref float err)
        {
            v = Math.Clamp(v, 0, 255);
            if (v < 1.5f) { err = 0; return (int)MathF.Round(v); }   // ganz unten nicht flimmern lassen
            float want = v + err;
            int o = Math.Clamp((int)MathF.Round(want), 0, 255);
            err = Math.Clamp(want - o, -1f, 1f);
            return o;
        }
        int r = Q(c.R, ref e.R), g = Q(c.G, ref e.G), b = Q(c.B, ref e.B);
        Residue[(zone, idx)] = e;
        return Color.FromArgb(r, g, b);
    }

    static float _soft = 0.8f;

    /// Übergang formen: weich = linear, hart = Sprung in der Mitte
    static float Shape(float f)
    {
        float w = Math.Max(0.02f, _soft);
        return Math.Clamp((f - 0.5f) / w + 0.5f, 0, 1);
    }

    /// Farbe an Position p (0..1, zyklisch) im Farbverlauf der Palette
    static Rgbf Palette(List<Rgbf> pal, float p, bool cyclic = true)
    {
        if (pal.Count == 0) return Color.White;
        if (pal.Count == 1) return pal[0];
        p -= MathF.Floor(p);
        int n = cyclic ? pal.Count : pal.Count - 1;
        float x = p * n;
        int i = (int)x;
        return Lerp(pal[i % pal.Count], pal[(i + 1) % pal.Count], Shape(x - i));
    }

    public static Color Hue(float h)
    {
        h = (h % 360 + 360) % 360 / 60f;
        float x = 1 - MathF.Abs(h % 2 - 1);
        (float r, float g, float b) = (int)h switch
        {
            0 => (1f, x, 0f), 1 => (x, 1f, 0f), 2 => (0f, 1f, x), 3 => (0f, x, 1f), 4 => (x, 0f, 1f), _ => (1f, 0f, x),
        };
        return Color.FromArgb((int)(r * 255), (int)(g * 255), (int)(b * 255));
    }

    /// LED-Farben einer Zone zum Zeitpunkt t (Sekunden). temp = aktuelle Temperatur (für Temperatur-Effekte)
    /// unit/units: „Lüfter für Lüfter“ – dieser Streifen ist Lüfter Nr. unit von units; der Effekt läuft auf jedem Lüfter
    /// für sich (alle LEDs einzeln), aber zeitlich versetzt, sodass er von Lüfter zu Lüfter wandert
    public static Color[] Render(CustomEffect fx, int zone, int count, double t, float? temp, int unit = 0, int units = 1)
    {
        zone += unit * 31;
        var res = new Color[Math.Max(1, count)];
        var pal = fx.Colors.Select(a => (Rgbf)Color.FromArgb(a)).ToList();
        if (pal.Count == 0) pal.Add(Color.FromArgb(0, 120, 255));
        int n = res.Length;
        // Geschwindigkeit 0–500 % (100 % = Grundtempo des Effekts)
        float speed = Math.Clamp(fx.Speed, 0, 500) / 100f;
        // Länge, über die der Effekt läuft (gespiegelt: halber Streifen)
        int span = fx.Mirror ? (n + 1) / 2 : n;
        // Breite nie größer als der Streifen: sonst sähe man auf kurzen Streifen (z. B. ein Lüfter mit 8 LEDs)
        // nur eine einzige Farbe und alle Effekte wirkten gleich
        float width = Math.Clamp(fx.Width, 1, Math.Max(1, span));
        float bright = Math.Clamp(fx.Brightness, 1, 100) / 100f;
        float dir = fx.Reverse ? -1 : 1;
        float min = Math.Clamp(fx.MinLevel, 0, 100) / 100f;
        _soft = Math.Clamp(fx.Softness, 0, 100) / 100f;
        float Level(float l) => min + (1 - min) * Math.Clamp(l, 0, 1);

        // Atmen: Einblenden – hell halten – Ausblenden – dunkel halten (frei einstellbar, sonst aus der Geschwindigkeit)
        float auto = Math.Max(0.12f, (9f - Math.Min(speed, 1f) * 7.5f) / 2f / Math.Max(1f, speed));
        float fin = fx.FadeInMs > 0 ? fx.FadeInMs / 1000f : auto;
        float hon = fx.HoldOnMs / 1000f;
        float fout = fx.FadeOutMs > 0 ? fx.FadeOutMs / 1000f : auto;
        float hoff = fx.HoldOffMs / 1000f;
        float period = Math.Max(0.1f, fin + hon + fout + hoff);

        // Tempo des Effekts; die Phase läuft stetig weiter, auch wenn man die Geschwindigkeit verstellt (kein Springen)
        double rate = fx.Type switch
        {
            EffectType.Breathing => 1.0 / period,
            EffectType.Wave => 0.05 + speed * 1.2,
            EffectType.RainbowWave => 20 + speed * 300,
            EffectType.Gradient => speed * 0.15,
            EffectType.Comet or EffectType.Wipe => 1,   // läuft in Sekunden (eigene Zeiten)
            EffectType.ColorCycle => 0.02 + speed * 0.3,
            EffectType.Fire => 3 + speed * 9,
            EffectType.LavaLamp => 0.06 + speed * 0.5,
            EffectType.Tide => 0.10 + speed * 0.9,
            EffectType.Fireflies => 0.15 + speed * 0.8,
            EffectType.Aurora => 0.06 + speed * 0.5,
            EffectType.Ember => 0.1 + speed * 0.7,
            EffectType.Stars => 0.15 + speed * 1.0,
            EffectType.Rain => 0.08 + speed * 0.6,
            EffectType.Mist => 0.04 + speed * 0.4,
            EffectType.Pendulum => 0.2 + speed * 1.6,
            _ => 1 + speed * 6,
        };
        double ph = fx.Clock(t, rate);
        float density = Math.Clamp(fx.Density, 5, 500) / 100f;
        bool sequence = units > 1 && fx.Type == EffectType.Comet && !fx.Bounce;
        if (units > 1 && !sequence)
        {
            // Versatz: die Lüfter verteilen sich gleichmäßig über einen Durchlauf des Effekts
            double cycle = fx.Type switch
            {
                EffectType.Breathing or EffectType.Wave or EffectType.Gradient or EffectType.ColorCycle => 1,
                EffectType.RainbowWave => 360,
                EffectType.Comet => Math.Max(0.1, fx.CometPassSec),
                EffectType.Wipe => Math.Max(0.1, fx.WipePassSec) * (fx.WipeOnPct + fx.WipeOffPct) / 100.0,
                _ => Math.PI * 2,
            };
            ph += (fx.Reverse ? units - 1 - unit : unit) * cycle / units;
        }
        float pf = (float)(ph % 100000.0);

        // Rhythmus nur bei Effekten ohne eigenen Takt – beim Lauflicht würden sich zwei Takte überlagern (wildes Pulsieren)
        bool rhythm = fx.Rhythm && CustomEffect.RhythmFits(fx.Type);
        double rIn = Math.Max(0, fx.RhyInMs) / 1000.0, rOn = Math.Max(0, fx.RhyOnMs) / 1000.0,
               rOut = Math.Max(0, fx.RhyOutMs) / 1000.0, rOff = Math.Max(0, fx.RhyOffMs) / 1000.0;
        double rPeriod = Math.Max(0.05, rIn + rOn + rOut + rOff), shift = Math.Max(0, fx.RhyShiftMs) / 1000.0;

        for (int idx = 0; idx < n; idx++)
        {
            // Von der Mitte aus: beide Hälften laufen gespiegelt
            int i = fx.Mirror ? (int)MathF.Round(MathF.Abs(idx - (n - 1) / 2f)) : idx;
            float pos = i / width;
            Rgbf c;
            switch (fx.Type)
            {
                case EffectType.Breathing:
                {
                    int k = (int)Math.Floor(ph);
                    float x = (float)(ph - k) * period;
                    float level;
                    if (x < fin) level = x / Math.Max(0.001f, fin);
                    else if (x < fin + hon) level = 1;
                    else if (x < fin + hon + fout) level = 1 - (x - fin - hon) / Math.Max(0.001f, fout);
                    else level = 0;
                    // Weichheit: weich = sanfte Kurve, hart = lineares/abruptes Ein- und Ausblenden
                    level = _soft >= 0.5f ? (1 - MathF.Cos(level * MathF.PI)) / 2 : (_soft < 0.1f ? (level > 0.5f ? 1 : 0) : level);
                    // Wahrnehmung: das Auge sieht dunkle Stufen viel stärker -> quadratisch, damit das Ein-/Ausblenden gleichmäßig wirkt
                    level *= level;
                    var cur = pal[((k % pal.Count) + pal.Count) % pal.Count];
                    // Mehrere Farben und „nicht ganz aus“: beim Ausblenden weich zur nächsten Farbe überblenden statt zu springen
                    if (pal.Count > 1 && min > 0 && x >= fin + hon)
                    {
                        var next = pal[(((k + 1) % pal.Count) + pal.Count) % pal.Count];
                        float f = Math.Clamp((x - fin - hon) / Math.Max(0.001f, fout + hoff), 0, 1);
                        cur = Lerp(cur, next, (1 - MathF.Cos(f * MathF.PI)) / 2);
                    }
                    c = Scale(cur, Level(level));
                    break;
                }
                case EffectType.Wave:
                    c = Palette(pal, pos - dir * (float)(ph % 1000.0));
                    break;
                case EffectType.RainbowWave:
                    c = Hue(pos * 360f - dir * (float)(ph % 360.0));
                    break;
                case EffectType.Gradient:
                    // Farbverlauf einmal über den ganzen Streifen; steht bei Geschwindigkeit 0, sonst wandert er langsam
                    c = Palette(pal, (float)i / Math.Max(1, span - 1) * 0.999f - dir * (float)(ph % 1000.0), cyclic: speed > 0.004f);
                    break;
                case EffectType.Comet:
                {
                    // Alles in Sekunden: ein Durchlauf über den Streifen dauert CometPassSec
                    float ledsPerSec = span / Math.Max(0.1f, fx.CometPassSec);
                    width = Math.Max(0.5f, fx.CometTailSec * ledsPerSec);       // Nachleuchten
                    float lead = Math.Max(0, fx.CometHeadSec * ledsPerSec);     // Anglühen vor dem Kopf
                    double cph = ph * ledsPerSec;
                    float cspan = span + width + lead;          // ein Durchlauf: Anglühen, Durchlaufen, Schweif läuft aus
                    // Helligkeit an einer LED, deren Abstand zum Kopf d ist (> 0: im Schweif, < 0: vor dem Kopf)
                    float Glow(float d)
                    {
                        if (d >= 0 && d < width)
                        {
                            float tl = 1 - d / width;
                            return _soft < 0.3f ? 1 : MathF.Pow(tl, 2.5f - _soft * 1.5f);
                        }
                        if (d < 0 && lead > 0 && d > -lead)
                        {
                            float u = 1 + d / lead;             // 0 … 1, je näher der Kopf kommt
                            return u * u * (3 - 2 * u);         // weich ansteigen
                        }
                        return 0;
                    }
                    float tail = 0;
                    if (fx.Bounce)
                    {
                        // hin und her: Kopf läuft bis zum Ende und wieder zurück
                        float bspan = Math.Max(1, span - 1);
                        float bp = (float)(cph % (2 * bspan));
                        bool fwd = bp < bspan;
                        float head = fwd ? bp : 2 * bspan - bp;
                        bool back = fx.Reverse ? fwd : !fwd;
                        if (fx.Reverse) head = bspan - head;
                        tail = Glow(back ? i - head : head - i);
                    }
                    else
                    {
                        // Abstand zur nächsten Welle: so viele Sekunden nach der ersten startet die zweite (0 = erst wenn die erste
                        // ganz durch ist). Es können mehrere Wellen gleichzeitig unterwegs sein.
                        float length = sequence ? cspan * units : cspan;    // ganze Strecke (bei Lüfter für Lüfter über alle Lüfter)
                        float spacing = fx.GapSec > 0 ? Math.Max(0.5f, fx.GapSec * ledsPerSec) : length;
                        int xi = fx.Reverse ? span - 1 - i : i;
                        // Lage dieser LED auf der ganzen Strecke
                        float xg = sequence ? (fx.Reverse ? units - 1 - unit : unit) * cspan + lead + xi : lead + xi;
                        float h0 = (float)(cph % spacing);
                        for (float hd = h0; hd < length + spacing; hd += spacing)
                        {
                            if (hd > length) break;
                            float local = hd;
                            if (sequence)
                            {
                                // der Kopf ist gerade in einem bestimmten Lüfter – nur der leuchtet für diese Welle
                                int slotNow = (int)(hd / cspan);
                                int mySlot = fx.Reverse ? units - 1 - unit : unit;
                                if (slotNow != mySlot) continue;
                            }
                            tail = Math.Max(tail, Glow(local - xg + (sequence ? 0 : 0)));
                        }
                    }
                    var bg = pal.Count > 1 ? Scale(pal[1], Math.Max(min, 0.02f)) : Scale(pal[0], min);
                    c = Lerp(bg, pal[0], tail);
                    break;
                }
                case EffectType.Sparkle:
                {
                    var bg = Scale(pal.Count > 2 ? pal[^1] : Color.FromArgb(40, 40, 90), Math.Max(min, 0.05f));
                    var key = (zone, idx);
                    Sparks.TryGetValue(key, out float lvl);
                    // Weichheit = wie langsam ein Funke verglimmt
                    lvl = Math.Max(0, lvl - ((0.02f + (1 - _soft) * 0.25f) + Math.Min(speed, 2f) * 0.05f) * 0.5f);
                    if (Rnd.NextDouble() < (0.004 + speed * 0.03) * 0.5 * density) lvl = 1;
                    Sparks[key] = lvl;
                    var sparkCol = pal[(i * 7 + zone) % Math.Max(1, pal.Count > 2 ? pal.Count - 1 : pal.Count)];
                    c = Lerp(bg, sparkCol, lvl);
                    break;
                }
                case EffectType.ColorCycle:
                    c = Palette(pal, (float)(ph % 1000.0));
                    break;
                case EffectType.Fire:
                {
                    float noise = (float)(Math.Sin(i * 1.7 + pf) * 0.5 + Math.Sin(i * 0.6 - pf * 0.6) * 0.3 + Rnd.NextDouble() * 0.4);
                    c = Scale(Palette(pal, Math.Clamp(noise * 0.5f + 0.4f, 0, 0.999f), cyclic: false), Level(0.3f + noise * 0.6f));
                    break;
                }
                case EffectType.LavaLamp:
                {
                    // Einzelne weiche Farbblasen (je Farbe eine) treiben gemächlich hin und her, „atmen“ dabei und
                    // verschmelzen, wo sie sich treffen. Dazwischen bleibt es dunkel bzw. auf der dunkelsten Stufe.
                    int blobs = Math.Clamp((int)MathF.Round(Math.Clamp(pal.Count, 2, 4) * density), 1, 8);
                    float len = Math.Max(1, span - 1);
                    float radius = Math.Max(1.1f, width / 4f);
                    float wsum = 0, cr = 0, cg = 0, cb = 0;
                    for (int j = 0; j < blobs; j++)
                    {
                        float seed = j * 2.399f + zone * 0.9f;
                        float center = (0.5f + 0.5f * MathF.Sin(pf * (0.6f + 0.27f * j) + seed * 3.1f)) * len;
                        float size = radius * (0.85f + 0.35f * MathF.Sin(pf * 0.31f + seed));
                        float d = (i - center) / size;
                        float w = MathF.Exp(-d * d);
                        var bc = pal[j % pal.Count];
                        cr += bc.R * w; cg += bc.G * w; cb += bc.B * w; wsum += w;
                    }
                    var mix = wsum > 0.0001f ? new Rgbf(cr / wsum, cg / wsum, cb / wsum) : pal[0];
                    c = Scale(mix, Level(Math.Min(1f, wsum)));
                    break;
                }
                case EffectType.Tide:
                {
                    // Brandung: die Wasserkante läuft den Streifen hinauf und zieht sich wieder zurück (zwei überlagerte
                    // Rhythmen, damit keine Welle der anderen gleicht). Vorne der helle Kamm, dahinter tiefes Wasser.
                    float surge = 0.5f + 0.38f * MathF.Sin(pf) + 0.12f * MathF.Sin(pf * 2.3f + 1.1f + zone);
                    float front = surge * (span + 1) - 1f;
                    float x = fx.Reverse ? span - 1 - i : i;
                    float d = front - x;                       // > 0: im Wasser, < 0: trockener Strand
                    var deep = pal[0];
                    var crest = pal[^1];
                    var mid = pal.Count > 2 ? pal[pal.Count / 2] : Lerp(deep, crest, 0.45f);
                    if (d >= 0)
                    {
                        float depth = Math.Clamp(d / Math.Max(1f, width * 0.6f), 0, 1);
                        var col = depth < 0.35f ? Lerp(crest, mid, depth / 0.35f) : Lerp(mid, deep, (depth - 0.35f) / 0.65f);
                        c = Scale(col, Level(1f - 0.6f * depth));
                    }
                    else c = Scale(crest, Level(MathF.Exp(d / (0.6f + _soft))));   // Gischt läuft kurz aus
                    break;
                }
                case EffectType.Fireflies:
                {
                    // Feste Anzahl Glühwürmchen je Zone; jedes hat eigene Bahn, eigenes Tempo und eigenen Leuchtrhythmus
                    var bg = Scale(pal.Count > 2 ? pal[^1] : Color.FromArgb(0, 20, 8), Math.Max(min, 0.04f));
                    int flies = Math.Max(1, (int)MathF.Round(n / 7f * density));
                    float glowW = Math.Max(0.8f, Math.Min(width, 6f) / 2f);
                    float best = 0; var fc = pal[0];
                    for (int j = 0; j < flies; j++)
                    {
                        float seed = j * 12.9898f + zone * 78.233f;
                        float h = MathF.Abs(MathF.Sin(seed) * 43758.5453f) % 1f;
                        float center = (h + 0.18f * MathF.Sin(pf * (0.11f + h * 0.07f) + seed)) % 1f;
                        if (center < 0) center += 1;
                        float cx = center * (n - 1);
                        float d = (i - cx) / glowW;
                        float glow = MathF.Exp(-d * d);
                        float pulse = MathF.Sin(pf * (0.35f + h * 0.3f) + seed * 3f);
                        pulse = pulse > 0 ? MathF.Pow(pulse, 3) : 0;   // lange Pausen, sanftes Aufglimmen
                        float v = glow * pulse;
                        if (v > best) { best = v; fc = pal[j % Math.Max(1, pal.Count > 2 ? pal.Count - 1 : pal.Count)]; }
                    }
                    c = Lerp(bg, fc, best);
                    break;
                }
                case EffectType.Aurora:
                {
                    // Polarlicht: Farbbänder ziehen langsam in eine Richtung, zwei Helligkeits-Schleier schneller in
                    // entgegengesetzte Richtungen, dazu ein langsames gemeinsames Schimmern – mit dunklen Lücken dazwischen
                    float x = pos * MathF.PI * 2;
                    float curtain1 = 0.5f + 0.5f * MathF.Sin(x - dir * pf * 1.7f + zone);
                    float curtain2 = 0.5f + 0.5f * MathF.Sin(x * 2.3f + dir * pf * 1.1f + 1.9f);
                    float shimmer = 0.5f + 0.5f * MathF.Sin(pf * 0.6f + 3.3f);
                    float lvl = MathF.Pow(curtain1 * 0.6f + curtain2 * 0.4f, 2.2f) * (0.7f + 0.3f * shimmer);
                    var col = Palette(pal, pos * 0.5f + pf * 0.08f + curtain2 * 0.15f);
                    c = Scale(col, Level(lvl));
                    break;
                }
                case EffectType.Ember:
                {
                    // Glut: jede LED mit eigener, sehr langsamer Atmung; selten ein leichtes Aufflackern
                    float seed = (i * 0.618f + zone * 0.31f) * MathF.PI * 2;
                    float lvl = 0.55f + 0.25f * MathF.Sin(pf * 0.9f + seed) + 0.15f * MathF.Sin(pf * 0.37f + seed * 1.7f)
                                + 0.05f * MathF.Sin(pf * 2.3f + seed * 2.9f);
                    lvl = Math.Clamp(lvl, 0, 1);
                    var col = Palette(pal, 0.5f + 0.45f * MathF.Sin(pf * 0.2f + seed), cyclic: false);
                    c = Scale(col, Level(lvl * lvl));
                    break;
                }
                case EffectType.Wipe:
                {
                    // Helles und dunkles Stück (in % der Streifenlänge) wandern zusammen durch: erst geht alles an, dann wieder aus
                    float lOn = Math.Max(0.5f, fx.WipeOnPct / 100f * span), lOff = Math.Max(0, fx.WipeOffPct / 100f * span);
                    float per = lOn + lOff;
                    float edge = Math.Min(Math.Max(0, fx.WipeEdgePct / 100f * span), Math.Min(lOn, lOff > 0 ? lOff : lOn));
                    float v = span / Math.Max(0.1f, fx.WipePassSec);
                    int xi = fx.Reverse ? span - 1 - i : i;
                    float q = (float)(ph * v) - xi;                 // wie weit die Front schon an dieser LED vorbei ist
                    float k = MathF.Floor(q / per);
                    float u = q - k * per;                          // 0 … lOn: hell, danach dunkel
                    float lvl;
                    if (lOff <= 0) lvl = 1;
                    else if (u < lOn) lvl = edge > 0 ? Math.Min(1, u / edge) : 1;
                    else lvl = edge > 0 ? Math.Max(0, 1 - (u - lOn) / edge) : 0;
                    lvl = lvl * lvl * (3 - 2 * lvl);
                    int ci = ((int)k % pal.Count + pal.Count) % pal.Count;
                    c = Scale(pal[ci], Level(lvl));
                    break;
                }
                case EffectType.Stars:
                {
                    // Jede LED ist ein möglicher Stern mit eigenem Rhythmus; die meiste Zeit ist sie dunkel
                    Rgbf sky = pal.Count > 1 ? pal[^1] : (Rgbf)Color.FromArgb(0, 0, 40);
                    var bg = Scale(sky, Math.Max(min, 0.04f));
                    float h = Hash(idx * 1.37f + zone * 17.3f);
                    float tw = MathF.Sin(pf * (0.45f + h * 1.3f) + h * 40f);
                    tw = tw > 0 ? MathF.Pow(tw, Math.Clamp(5f / density, 1.5f, 10f)) : 0;
                    int starCols = Math.Max(1, pal.Count > 1 ? pal.Count - 1 : 1);
                    c = Lerp(bg, pal[(int)(h * 97) % starCols], Hash(idx * 3.7f + zone) < 0.7f * density ? tw : 0);
                    break;
                }
                case EffectType.Rain:
                {
                    // Tropfen: jeder „Platz“ lässt nacheinander Tropfen an wechselnden Stellen fallen; vom Einschlag läuft
                    // ein Ring nach beiden Seiten und wird dabei schwächer
                    Rgbf water = pal.Count > 2 ? pal[^1] : (Rgbf)Color.FromArgb(0, 8, 30);
                    var bg = Scale(water, Math.Max(min, 0.05f));
                    int slots = Math.Max(1, (int)MathF.Round(span / 6f * density));
                    int dropCols = Math.Max(1, pal.Count > 2 ? pal.Count - 1 : pal.Count);
                    float reach = Math.Max(1.5f, width * 0.5f);
                    float best = 0; var dc = pal[0];
                    for (int j = 0; j < slots; j++)
                    {
                        float hj = Hash(j * 7.1f + zone * 3.3f);
                        float local = pf * (0.7f + 0.5f * hj) + hj * 10f;
                        float cyc = MathF.Floor(local), u = local - cyc;
                        float center = Hash(j * 13.7f + cyc * 3.31f + zone) * Math.Max(1, span - 1);
                        float d = (MathF.Abs(i - center) - u * reach) / 0.9f;
                        float v = MathF.Exp(-d * d) * MathF.Pow(1 - u, 1.5f) * Math.Min(1f, u * 12f);
                        if (v > best) { best = v; dc = pal[(j + (int)cyc) % dropCols]; }
                    }
                    c = Lerp(bg, dc, best);
                    break;
                }
                case EffectType.Mist:
                {
                    // Zwei Schichten weiches Rauschen: eine bestimmt die Farbe, die andere die Helligkeit
                    float x = pos * 2f + zone * 5f;
                    float hue = Noise(x, pf) * 0.7f + Noise(x * 2.1f + 40f, pf * 1.6f) * 0.3f;
                    float lvl = Noise(x * 1.3f + 90f, pf * 1.3f + 7f);
                    c = Scale(Palette(pal, Math.Clamp((hue - 0.2f) / 0.6f, 0, 0.999f), cyclic: false), Level((1 - MathF.Cos(lvl * MathF.PI)) / 2));
                    break;
                }
                case EffectType.Pendulum:
                {
                    // Pendel: schwingt weich hin und her (an den Enden langsam, in der Mitte schnell)
                    float swing = 0.5f + 0.5f * MathF.Sin(pf + zone * 0.4f);
                    float d = (i - swing * Math.Max(1, span - 1)) / Math.Max(1f, width / 3f);
                    c = Scale(Palette(pal, swing * 0.999f, cyclic: false), Level(MathF.Exp(-d * d)));
                    break;
                }
                default:   // Temperatur-Welle
                {
                    var tc = RgbService.TempColor(temp ?? 50);
                    float wave = 0.5f + 0.5f * MathF.Sin(pos * MathF.PI * 2 - dir * pf);
                    c = Scale(tc, Level(_soft >= 0.98f ? wave : Shape(wave)));
                    break;
                }
            }
            if (rhythm)
            {
                // Hüllkurve: Einblenden – hell – Ausblenden – dunkel; jede LED (und jeder Lüfter) etwas später
                int li = fx.Reverse ? span - 1 - i : i;
                double tl = t - (unit * span + li) * shift;
                double x = tl - Math.Floor(tl / rPeriod) * rPeriod;
                float e;
                if (x < rIn) e = (float)(x / Math.Max(0.001, rIn));
                else if (x < rIn + rOn) e = 1;
                else if (x < rIn + rOn + rOut) e = 1 - (float)((x - rIn - rOn) / Math.Max(0.001, rOut));
                else e = 0;
                e = (1 - MathF.Cos(e * MathF.PI)) / 2;      // weiche Kurve
                e *= e;                                     // gleichmäßig fürs Auge
                c = Scale(c, min + (1 - min) * e);
            }
            res[idx] = Quantize(zone, idx, Scale(c, bright));
        }
        return res;
    }
}

/// Spielt den eigenen Effekt ab (ca. 20 Bilder pro Sekunde, eigener Hintergrund-Thread)
sealed class EffectEngine
{
    readonly RgbService _svc;
    Thread? _thread;
    volatile bool _run;
    public Color[]? Preview { get; private set; }

    public EffectEngine(RgbService svc) => _svc = svc;
    public bool Running => _run;

    public void Start()
    {
        if (_run) return;
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "RGB-Effekte" };
        _thread.Start();
    }

    public void Stop()
    {
        _run = false;
        _thread?.Join(3000);
        _thread = null;
    }

    readonly Dictionary<IRgbTarget, RgbWorker> _workers = new();
    public RgbWorker? Worker(IRgbTarget t) { lock (_workers) return _workers.GetValueOrDefault(t); }

    /// Feste Nummer je Abschnitt: Funken und Glut gehören zum Gerät, nicht zu seiner Position in der Liste
    readonly Dictionary<string, int> _slots = new();
    int Slot(string key) => _slots.TryGetValue(key, out int n) ? n : _slots[key] = 1000 + _slots.Count;

    long _previewWanted;
    /// Vorschau wird gerade angezeigt (sonst wird sie nicht berechnet)
    public void WantPreview() => Interlocked.Exchange(ref _previewWanted, Environment.TickCount64);

    void Loop()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var pause = new SmoothPause();
        long next = 0, lastErrorAt = 0;
        string? lastError = null;
        bool idle = false;
        while (_run)
        {
            long start = sw.ElapsedMilliseconds;
            try
            {
                var fx = _svc.Settings.Effect;
                float? temp = _svc.Temperature();
                double t = sw.Elapsed.TotalSeconds;
                bool preview = Preview == null || start == 0 || Environment.TickCount64 - Interlocked.Read(ref _previewWanted) < 1000;
                if (preview) Preview = EffectRenderer.Render(fx, 999, 60, t, temp);
                bool any = preview;

                List<IRgbTarget> targets;
                lock (_svc.Targets) targets = _svc.Targets.ToList();
                // Gruppen: Effekt je Abschnitt; „durchgehend“ = einmal über die Gesamtlänge rechnen und aufteilen
                var layout = _svc.Settings.Current;
                var groups = layout.Groups;
                var groupOf = layout.GroupOf;
                Dictionary<int, (Color[] Strip, Dictionary<string, int> Offset)>? strips = null;
                if (groupOf.Count > 0)
                {
                    var len = new Dictionary<string, int>();
                    foreach (var tg in targets)
                    {
                        if (!_svc.IsEnabled(tg)) continue;
                        var sg = tg.Segments;
                        for (int i = 0; i < sg.Length; i++) len[tg.SegmentKey(i)] = sg[i];
                    }
                    strips = new();
                    var fanCount = layout.FanCount;
                    for (int gi = 0; gi < groups.Length; gi++)
                    {
                        int mode = groups[gi].Mode;
                        if (mode == 0) continue;
                        var off = new Dictionary<string, int>();
                        int total = 0;
                        foreach (var m in groups[gi].Members) if (len.TryGetValue(m, out int n)) { off[m] = total; total += n; }
                        if (total == 0) continue;
                        Color[] strip;
                        if (mode == 2)
                        {
                            // Lüfter für Lüfter: jeder Lüfter spielt den Effekt auf seinen eigenen LEDs (alle einzeln),
                            // zeitlich versetzt – so wandert er von Lüfter zu Lüfter
                            strip = new Color[total];
                            var fans = new List<(int Start, int Len)>();
                            foreach (var (m, o) in off)
                            {
                                int n = len[m], f = Math.Clamp(fanCount.GetValueOrDefault(m, 1), 1, Math.Max(1, n));
                                for (int k = 0; k < f; k++)
                                    if ((k + 1) * n / f > k * n / f) fans.Add((o + k * n / f, (k + 1) * n / f - k * n / f));
                            }
                            for (int u = 0; u < fans.Count; u++)
                            {
                                var part = EffectRenderer.Render(groups[gi].Effect, 500 + gi, fans[u].Len, t, temp, u, fans.Count);
                                Array.Copy(part, 0, strip, fans[u].Start, fans[u].Len);
                            }
                        }
                        else strip = EffectRenderer.Render(groups[gi].Effect, 500 + gi, total, t, temp);
                        if (mode == 3)
                        {
                            // … bei „Lüfter für Lüfter“ bekommt jeder Lüfter eine Farbe: den Mittelwert seiner LEDs.
                            // So wandert der Effekt sichtbar von Lüfter zu Lüfter statt um jeden Ring herum.
                            foreach (var (m, o) in off)
                            {
                                int n = len[m], f = Math.Clamp(fanCount.GetValueOrDefault(m, 1), 1, Math.Max(1, n));
                                for (int k = 0; k < f; k++)
                                {
                                    int a0 = o + k * n / f, a1 = o + (k + 1) * n / f;
                                    if (a1 <= a0) continue;
                                    long r = 0, g = 0, b2 = 0;
                                    for (int j = a0; j < a1; j++) { r += strip[j].R; g += strip[j].G; b2 += strip[j].B; }
                                    var avg = Color.FromArgb((int)(r / (a1 - a0)), (int)(g / (a1 - a0)), (int)(b2 / (a1 - a0)));
                                    for (int j = a0; j < a1; j++) strip[j] = avg;
                                }
                            }
                        }
                        strips[gi] = (strip, off);
                    }
                }
                for (int ti = 0; ti < targets.Count; ti++)
                {
                    var target = targets[ti];
                    if (!_svc.IsEnabled(target)) { Drop(target); continue; }
                    any = true;
                    RgbWorker? worker;
                    lock (_workers)
                        if (!_workers.TryGetValue(target, out worker)) _workers[target] = worker = new RgbWorker(target);
                    var segs = target.Segments;
                    var frame = new List<Color[]>(segs.Length);
                    for (int si = 0; si < segs.Length; si++)
                    {
                        if (groupOf.Count > 0 && groupOf.TryGetValue(target.SegmentKey(si), out int gi))
                        {
                            if (strips != null && strips.TryGetValue(gi, out var st0) && st0.Offset.TryGetValue(target.SegmentKey(si), out int o))
                            {
                                var part = new Color[segs[si]];
                                Array.Copy(st0.Strip, o, part, 0, Math.Min(part.Length, st0.Strip.Length - o));
                                frame.Add(part);
                            }
                            else frame.Add(EffectRenderer.Render(groups[gi].Effect, Slot(target.SegmentKey(si)), segs[si], t, temp));
                        }
                        else frame.Add(EffectRenderer.Render(fx, Slot(target.SegmentKey(si)), segs[si], t, temp));
                    }
                    if (_svc.Alarm)
                    {
                        // Warnlicht: weich rot pulsieren (nie ganz aus)
                        double ph = 0.5 + 0.5 * Math.Sin(t * Math.PI * 2 * 0.8);
                        var red = Color.FromArgb((int)(255 * (0.25 + 0.75 * ph)), 0, 0);
                        foreach (var seg in frame) Array.Fill(seg, red);
                    }
                    else if (_svc.NightFactor < 1)
                    {
                        float nf = _svc.NightFactor;
                        foreach (var seg in frame)
                            for (int k = 0; k < seg.Length; k++) seg[k] = Color.FromArgb((int)(seg[k].R * nf), (int)(seg[k].G * nf), (int)(seg[k].B * nf));
                    }
                    if (target is not PolychromeTarget && layout.SwapRG.Contains(target.Id))   // Mainboard tauscht selbst (SwapRgFix)
                        foreach (var seg in frame)
                            for (int k = 0; k < seg.Length; k++) seg[k] = Color.FromArgb(seg[k].G, seg[k].R, seg[k].B);
                    worker.Submit(frame);
                }
                // entfernte Geräte beenden
                List<IRgbTarget> gone;
                lock (_workers) gone = _workers.Keys.Where(a => !targets.Contains(a)).ToList();
                foreach (var x in gone) Drop(x);
                idle = !any;
            }
            catch (Exception ex)
            {
                // gleicher Fehler höchstens einmal pro Minute ins Protokoll (sonst 40 Zeilen pro Sekunde)
                if (ex.Message != lastError || sw.ElapsedMilliseconds - lastErrorAt > 60000) { RgbSettings.Log("Effekt: " + ex.Message); lastErrorAt = sw.ElapsedMilliseconds; }
                lastError = ex.Message;
            }
            // ca. 40 Bilder/s in gleichmäßigem Takt; ohne aktives Gerät schlafen
            next = Math.Max(next + (idle ? 250 : 25), sw.ElapsedMilliseconds - 50);
            pause.Wait(next - sw.ElapsedMilliseconds);
        }
        List<RgbWorker> all;
        lock (_workers) { all = _workers.Values.ToList(); _workers.Clear(); }
        foreach (var w in all) w.Stop(0);
        foreach (var w in all) w.Stop(500);
    }

    void Drop(IRgbTarget t)
    {
        RgbWorker? w;
        lock (_workers) if (!_workers.Remove(t, out w)) return;
        w.Stop(0);
    }
}

/// Live-Vorschau des eigenen Effekts als Leiste
sealed class LedPreview : Control
{
    readonly EffectEngine _engine;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 50 };

    public LedPreview(EffectEngine engine)
    {
        _engine = engine;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Card;
        _timer.Tick += (_, _) => { if (Visible) { _engine.WantPreview(); Invalidate(); } };
        _timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var cols = _engine.Preview;
        if (cols == null || cols.Length == 0)
        {
            TextRenderer.DrawText(g, "Vorschau startet …", Font, ClientRectangle, Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        float w = (Width - 20f) / cols.Length;
        float d = Math.Min(w * 0.8f, Height - 16f);
        for (int i = 0; i < cols.Length; i++)
        {
            float x = 10 + i * w + (w - d) / 2, y = (Height - d) / 2;
            var c = cols[i];
            using (var glow = new SolidBrush(Color.FromArgb(60, c))) g.FillEllipse(glow, x - d * 0.3f, y - d * 0.3f, d * 1.6f, d * 1.6f);
            using var b = new SolidBrush(c);
            g.FillEllipse(b, x, y, d, d);
        }
    }
}

/// Farbliste: bis zu 6 Farben, anklicken zum Ändern, + / – zum Hinzufügen und Entfernen
sealed class ColorListEditor : CardPanel
{
    readonly List<int> _colors;
    readonly Action _save;
    float K => Dpi.K(this);
    int S(float px) => (int)(px * K);

    public ColorListEditor(List<int> colors, Action save)
    {
        _colors = colors;
        _save = save;
        if (_colors.Count == 0) _colors.Add(Color.FromArgb(0, 120, 255).ToArgb());
        BackColor = Theme.Card;
        Height = 60;
        Rebuild();
    }

    protected override void OnCreateControl()
    {
        base.OnCreateControl();
        Rebuild();
    }

    void Rebuild()
    {
        SuspendLayout();
        foreach (Control c in Controls.Cast<Control>().ToList()) { Controls.Remove(c); c.Dispose(); }
        int x = S(14), y = S(10), sz = S(40);
        for (int i = 0; i < _colors.Count; i++)
        {
            int idx = i;
            var col = Color.FromArgb(_colors[i]);
            var b = new FlatBtn
            {
                BackColor = col, FlatStyle = FlatStyle.Flat, Location = new Point(x, y), Size = new Size(sz, sz),
                Cursor = Cursors.Hand, Text = "",
            };
            b.FlatAppearance.BorderColor = Theme.Border;
            b.FlatAppearance.BorderSize = 2;
            Ui.Tip(b, $"Farbe {i + 1} – klicken zum Ändern, Rechtsklick zum Entfernen");
            b.Click += (_, _) =>
            {
                using var dlg = new ColorDialog { Color = col, FullOpen = true };
                if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
                _colors[idx] = dlg.Color.ToArgb();
                _save();
                BeginInvoke(Rebuild);
            };
            b.MouseUp += (_, e) =>
            {
                if (e.Button != MouseButtons.Right || _colors.Count <= 1) return;
                _colors.RemoveAt(idx);
                _save();
                BeginInvoke(Rebuild);
            };
            Controls.Add(b);
            x += sz + S(10);
        }
        if (_colors.Count < 6)
        {
            var add = PageBar.Button("+ Farbe", K, 100);
            add.Location = new Point(x + S(6), y + (sz - S(30)) / 2);
            add.Height = S(30);
            add.Click += (_, _) =>
            {
                var last = Color.FromArgb(_colors[^1]);
                // neue Farbe: Farbton der letzten um 60° weiterdrehen
                float h = last.GetHue() + 60;
                _colors.Add(EffectRenderer.Hue(h).ToArgb());
                _save();
                BeginInvoke(Rebuild);
            };
            Controls.Add(add);
            x = add.Right + S(14);
        }
        var hint = new Label
        {
            Text = "Klick = Farbe ändern · Rechtsklick = entfernen", ForeColor = Theme.Muted, AutoSize = true,
            Location = new Point(x + S(6), y + sz / 2 - S(8)), UseMnemonic = false,
        };
        Controls.Add(hint);
        Height = y + sz + S(10);
        ResumeLayout();
    }
}

/// Andere RGB-Programme, die gleichzeitig dieselben Geräte steuern würden
static class RgbRivals
{
    static readonly (string Process, string Name)[] Known =
    {
        ("RazerCentralService", "Razer Synapse"), ("Razer Synapse", "Razer Synapse"), ("Razer Synapse 3", "Razer Synapse"),
        ("RazerAppEngine", "Razer Synapse"), ("Synapse3", "Razer Synapse"), ("Razer Chroma SDK Service", "Razer Chroma"),
        ("ROCCAT_Swarm", "ROCCAT Swarm"), ("ROCCAT_Swarm_Monitor", "ROCCAT Swarm"), ("Roccat Swarm", "ROCCAT Swarm"),
        ("PolyChromeRGB", "ASRock Polychrome RGB"), ("ASRPolychromeRGB", "ASRock Polychrome RGB"), ("AsrPolychromeSync", "ASRock Polychrome RGB"),
        ("iCUE", "Corsair iCUE"), ("lghub", "Logitech G HUB"), ("lghub_agent", "Logitech G HUB"),
        ("ArmouryCrate", "ASUS Armoury Crate"), ("LightingService", "ASUS Aura"), ("MysticLight", "MSI Mystic Light"),
        ("SignalRgb", "SignalRGB"), ("NollieRGB", "NollieRGB"), ("Nollie", "NollieRGB"), ("NZXT CAM", "NZXT CAM"), ("SteelSeriesGG", "SteelSeries GG"),
    };

    public static List<string> Running()
    {
        try
        {
            var names = System.Diagnostics.Process.GetProcesses().Select(p => { using (p) return p.ProcessName; })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Known.Where(k => names.Contains(k.Process)).Select(k => k.Name).Distinct().ToList();
        }
        catch { return new List<string>(); }
    }
}
