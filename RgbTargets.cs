using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TempMonitor;

// ===========================================================================
// Ziele für die eigenen RGB-Effekte: alles, was LEDs einzeln (oder zumindest farbig) kann
// ===========================================================================
interface IRgbTarget
{
    /// Dauerhafte Kennung (für "an/aus" in den Einstellungen)
    string Id { get; }
    string Name { get; }
    string Kind { get; }
    /// LED-Anzahl je Abschnitt (jeder Abschnitt bekommt den Effekt über seine eigene Länge)
    int[] Segments { get; }
    /// Namen der Abschnitte (z. B. „Kanal 3“), leer = Gerät hat nur einen
    string[] SegmentNames => Segments.Length == 1 ? new[] { "" } : Enumerable.Range(1, Segments.Length).Select(i => $"Abschnitt {i}").ToArray();
    /// Dauerhafte Kennung eines Abschnitts (für Gruppen)
    string SegmentKey(int i) => $"{Id}#{i}";
    /// Höchstens so viele Bilder pro Sekunde verträgt das Gerät
    int MaxFps => 40;
    void Begin();
    bool Write(IReadOnlyList<Color[]> segments);
    void End();
}

// ---------------------------------------------------------------------------
// Mainboard: ASRock Polychrome USB
// ---------------------------------------------------------------------------
sealed class PolychromeTarget : IRgbTarget
{
    readonly PolychromeUsb _dev;
    readonly Func<bool> _perLed;
    bool _direct;
    readonly Dictionary<int, Color> _last = new();
    DateTime _lastSend;
    int _errors;

    readonly Func<int, bool> _zoneOn;
    readonly Func<int> _fps;
    public PolychromeTarget(PolychromeUsb dev, Func<bool> perLed, Func<int, bool> zoneOn, Func<int> fps) { _dev = dev; _perLed = perLed; _zoneOn = zoneOn; _fps = fps; }
    public string Id => "polychrome";
    public string Name => "Mainboard (ASRock Polychrome)";
    public string Kind => "Mainboard";
    public int[] Segments => _dev.Zones.Select(z => Math.Max(1, z.LedCount)).ToArray();

    public void Begin()
    {
        _direct = false;   // Direktmodus (jede LED einzeln) abgeschaltet – flackert und belastet den Controller
        _last.Clear();
        if (_direct) _dev.EnterDirect();
    }

    public bool Write(IReadOnlyList<Color[]> s)
    {

        if (_direct) return _dev.WriteFrame(s);

        // Standard: jede Zone bekommt eine Farbe über den normalen Statisch-Befehl.
        // Funktioniert mit jedem Controller und jedem Hub, Wellen laufen dann von Zone zu Zone.
        // Der Controller ist langsam: höchstens 12 Updates pro Sekunde, sonst verschluckt er sich (Fehlfarben)
        // Schonend: höchstens 5 Befehle pro Sekunde (der Controller speichert jede Änderung)
        if ((DateTime.Now - _lastSend).TotalMilliseconds < 1000.0 / Math.Clamp(_fps(), 1, 5)) return true;
        _lastSend = DateTime.Now;
        for (int i = 0; i < _dev.Zones.Count && i < s.Count; i++)
        {
            var z = _dev.Zones[i];
            if (!_zoneOn(z.Index)) continue;
            var seg = s[i];
            if (seg.Length == 0) continue;
            var c = seg[seg.Length / 2];
            // Nur sichtbare Änderungen senden – im Dunkeln feiner (kleine Stufen fallen dort auf), im Hellen gröber
            if (_last.TryGetValue(z.Index, out var l))
            {
                int diff = Math.Max(Math.Abs(l.R - c.R), Math.Max(Math.Abs(l.G - c.G), Math.Abs(l.B - c.B)));
                int peak = Math.Max(c.R, Math.Max(c.G, c.B));
                if (diff < Math.Max(1, peak / 25)) continue;
            }
            if (!_dev.SetZone(z, 0x01, c, 50))
            {
                if (++_errors <= 20) RgbSettings.Log($"Mainboard {z.Name}: Senden fehlgeschlagen ({_dev.LastError})");
                return false;
            }
            _errors = 0;
            _last[z.Index] = c;
        }
        return true;
    }

    public void End()
    {
        if (_direct) _dev.ExitDirect();
        _direct = false;
    }
}

// ---------------------------------------------------------------------------
// XMG Oasis: Pumpenkopf- und Lüfter-LEDs (über Bluetooth – nur bei Änderung, höchstens 5× pro Sekunde)
// ---------------------------------------------------------------------------
sealed class OasisLedTarget : IRgbTarget
{
    readonly OasisLink _link;
    readonly Color?[] _last = new Color?[2];
    DateTime _lastSend = DateTime.MinValue;
    public OasisLedTarget(OasisLink link) => _link = link;
    public string Id => "oasis";
    public string Name => "XMG Oasis (Pumpenkopf + Lüfter)";
    public string Kind => "Oasis";
    public int[] Segments => new[] { 1, 1 };
    public void Begin() { _last[0] = _last[1] = null; }
    public bool Write(IReadOnlyList<Color[]> s)
    {
        if (!_link.Connected) return true;
        if ((DateTime.Now - _lastSend).TotalMilliseconds < 200) return true;
        for (int i = 0; i < 2 && i < s.Count; i++)
        {
            var c = s[i].Length > 0 ? s[i][0] : Color.Black;
            if (_last[i] is Color l && Math.Abs(l.R - c.R) + Math.Abs(l.G - c.G) + Math.Abs(l.B - c.B) < 9) continue;
            _link.SetLed(i == 0 ? 0x1E : 0x33, c);
            _last[i] = c;
            _lastSend = DateTime.Now;
        }
        return true;
    }
    public void End() { }
}

// ---------------------------------------------------------------------------
// Laptop-Tastatur mit ITE-829x-Controller (048d:8910, z. B. XMG/TUXEDO mit Einzeltasten-RGB)
// Feature-Bericht CC <cmd> <d0..d3>: 0x09 = Helligkeit (0–10), 0x01 = Taste (id = Zeile<<5 | Spalte) R G B
// ---------------------------------------------------------------------------
sealed class IteKeyboardTarget : IRgbTarget, IReconnect, IDisposable
{
    const int Rows = 6, Cols = 20;
    SafeFileHandle _h;
    int _len;
    readonly Color[] _last = new Color[Rows * Cols];
    bool _first = true;

    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);

    IteKeyboardTarget(SafeFileHandle h, int len) { _h = h; _len = len; }

    static (SafeFileHandle Handle, int FeatureLength, string Path)? Open() => Hid.OpenFeature(0x048D, new ushort[] { 0x8910 }, 6);

    public bool Reconnect()
    {
        _h.Dispose();
        if (Open() is not { } r) return false;
        (_h, _len) = (r.Handle, r.FeatureLength);
        return true;
    }
    public void Abort() => Hid.Cancel(_h);

    public static IteKeyboardTarget? Probe()
    {
        try
        {
            var r = Open();
            if (r == null) return null;
            RgbSettings.Log($"Tastatur ITE 829x gefunden ({r.Value.Path})");
            return new IteKeyboardTarget(r.Value.Handle, r.Value.FeatureLength);
        }
        catch (Exception ex) { RgbSettings.Log("Tastatur: " + ex.Message); return null; }
    }

    bool SendCmd(byte cmd, byte d0, byte d1, byte d2, byte d3)
    {
        var b = new byte[Math.Max(6, _len)];
        b[0] = 0xCC; b[1] = cmd; b[2] = d0; b[3] = d1; b[4] = d2; b[5] = d3;
        return HidD_SetFeature(_h, b, b.Length);
    }

    public string Id => "ite829x";
    public string Name => "Laptop-Tastatur (Einzeltasten-RGB)";
    public string Kind => "Tastatur";
    public int[] Segments => new[] { Rows * Cols };
    public void Begin() { SendCmd(0x09, 10, 0x02, 0, 0); _first = true; }

    public bool Write(IReadOnlyList<Color[]> s)
    {
        var cols = s.Count > 0 ? s[0] : Array.Empty<Color>();
        for (int i = 0; i < Rows * Cols && i < cols.Length; i++)
        {
            var c = cols[i];
            var l = _last[i];
            if (!_first && Math.Abs(l.R - c.R) + Math.Abs(l.G - c.G) + Math.Abs(l.B - c.B) < 6) continue;
            byte id = (byte)(((i / Cols) & 0x07) << 5 | ((i % Cols) & 0x1F));
            if (!SendCmd(0x01, id, c.R, c.G, c.B)) return false;
            _last[i] = c;
        }
        _first = false;
        return true;
    }

    public void End() { }
    public void Dispose() => _h.Dispose();
}

// ---------------------------------------------------------------------------
// ITE 8291 (048d:600b u. a.): Einzeltasten-RGB vieler Tongfang/Uniwill-Laptops (XMG, MIFCOM, TUXEDO …)
// Feature-Bericht (8 Byte): 08 02 33 00 <Helligkeit 0–50> 00 00 00 = Benutzermodus,
// 16 00 <Zeile> … = Zeile wählen, danach Ausgabebericht 00 00 B×21 G×21 R×21. 6 Zeilen × 21 Spalten.
// ---------------------------------------------------------------------------
sealed class Ite8291Keyboard : IRgbTarget, IReconnect, IDisposable
{
    const int Rows = 6, Cols = 21;
    SafeFileHandle _h;
    int _feat, _out;
    readonly byte[][] _lastRows = new byte[Rows][];
    bool _first = true;
    int _fails;

    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(SafeFileHandle h, byte[] buf, int len, out int written, IntPtr ov);

    Ite8291Keyboard(SafeFileHandle h, int feat, int outLen) { _h = h; _feat = feat; _out = outLen; }

    static (SafeFileHandle Handle, int FeatureLength, int OutLength, string Path)? Open()
    {
        foreach (ushort pid in new ushort[] { 0x600B, 0x6004, 0x6006, 0xCE00 })
        {
            var r = Hid.OpenUsage(0x048D, pid, 0xFF03);
            if (r == null) continue;
            if (r.Value.FeatureLength >= 9 && r.Value.OutLength >= 65) return r;
            r.Value.Handle.Dispose();
        }
        return null;
    }

    public bool Reconnect()
    {
        _h.Dispose();
        if (Open() is not { } r) return false;
        (_h, _feat, _out) = (r.Handle, r.FeatureLength, r.OutLength);
        return true;
    }
    public void Abort() => Hid.Cancel(_h);

    public static Ite8291Keyboard? Probe()
    {
        try
        {
            if (Open() is not { } r) return null;
            RgbSettings.Log($"Tastatur ITE 8291 gefunden (Feature {r.FeatureLength}, Out {r.OutLength})");
            return new Ite8291Keyboard(r.Handle, r.FeatureLength, r.OutLength);
        }
        catch (Exception ex) { RgbSettings.Log("ITE 8291: " + ex.Message); }
        return null;
    }

    bool Feature(params byte[] cmd)
    {
        var b = new byte[_feat];               // b[0] = Berichtsnummer 0
        Array.Copy(cmd, 0, b, 1, Math.Min(cmd.Length, _feat - 1));
        return HidD_SetFeature(_h, b, b.Length);
    }

    public string Id => "ite8291";
    public string Name => "Laptop-Tastatur (Einzeltasten-RGB)";
    public string Kind => "Tastatur";
    public int[] Segments => new[] { Rows * Cols };

    public void Begin()
    {
        bool ok = Feature(0x08, 0x02, 0x33, 0x00, 50, 0x00, 0x00, 0x00);
        if (!ok) RgbSettings.Log($"ITE 8291: Benutzermodus abgelehnt (Fehler {Marshal.GetLastWin32Error()})");
        _first = true;
        _fails = 0;
        Array.Clear(_lastRows);
    }

    public bool Write(IReadOnlyList<Color[]> s)
    {
        var cols = s.Count > 0 ? s[0] : Array.Empty<Color>();
        for (int row = 0; row < Rows; row++)
        {
            var buf = new byte[_out];
            for (int c = 0; c < Cols; c++)
            {
                int i = row * Cols + c;
                if (i >= cols.Length) break;
                var col = cols[i];
                buf[2 + c] = col.B;
                buf[2 + Cols + c] = col.G;
                buf[2 + 2 * Cols + c] = col.R;
            }
            if (!_first && _lastRows[row] is byte[] last && Same(last, buf)) continue;
            if (!Feature(0x16, 0x00, (byte)row, 0, 0, 0, 0, 0) || !WriteFile(_h, buf, buf.Length, out _, IntPtr.Zero))
            {
                if (++_fails == 1) RgbSettings.Log($"ITE 8291: Schreiben fehlgeschlagen (Fehler {Marshal.GetLastWin32Error()})");
                return false;   // der Arbeiter verbindet nach mehreren Fehlern neu
            }
            _lastRows[row] = buf;
        }
        _first = false;
        return true;
    }

    static bool Same(byte[] a, byte[] b)
    {
        for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > 2) return false;
        return true;
    }

    public void End() { }
    public void Dispose() => _h.Dispose();
}

// ---------------------------------------------------------------------------
// ITE 8291 Lichtleiste (048d:7001, z. B. vorne/hinten am Laptop): eine Farbe für die ganze Leiste.
// Farbe 1 setzen: 14 00 01 R G B 00 00, dann einfarbig: 08 02 01 05 <Helligkeit 0–100> 01 00 00
// ---------------------------------------------------------------------------
// ---------------------------------------------------------------------------
// Nollie 8 (ARGB-Controller, 8 Kanäle à max. 126 LEDs) – direkt über USB, ohne OpenRGB
// Protokoll wie OpenRGB (NollieController): 65-Byte-Berichte, Byte 1 = Paket + Kanal × 6, danach 21 LEDs als G,R,B;
// zum Schluss Byte 1 = 0xFF = „anzeigen“.
// ---------------------------------------------------------------------------
sealed class NollieTarget : IRgbTarget, IReconnect, IDisposable
{
    public const int Channels = 8, MaxLeds = 126, PerPacket = 21, PacketsPerChannel = 6;
    SafeFileHandle _h;
    int _out;
    readonly Func<IReadOnlyList<int>> _leds;
    readonly string _model;
    byte[][]? _last;
    int _fails;
    DateTime _lastFull;

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(SafeFileHandle h, byte[] buf, int len, out int written, IntPtr ov);

    NollieTarget(SafeFileHandle h, int outLen, string model, Func<IReadOnlyList<int>> leds) { _h = h; _out = outLen; _model = model; _leds = leds; }

    static (SafeFileHandle Handle, int Out, string Model, bool Os2, string Path)? Open()
    {
        // 16D2 = Nollie, 16D5 = Nollie mit OS2-Firmware; 1F01 = Nollie 8, 2A08 = Nollie 8 (OS2.1)
        foreach (var (vid, pid, name) in new (ushort, ushort, string)[] { (0x16D2, 0x1F01, "Nollie 8"), (0x16D5, 0x1F01, "Nollie 8 (OS2)"), (0x16D5, 0x2A08, "Nollie 8 (OS2.1)") })
        {
            if (Hid.OpenUsage(vid, pid, 0xFF00) is not { } r) continue;
            if (r.OutLength >= 65) return (r.Handle, r.OutLength, name, vid == 0x16D5, r.Path);
            RgbSettings.Log($"{name}: Bericht zu klein ({r.OutLength})");
            r.Handle.Dispose();
        }
        return null;
    }

    public bool Reconnect()
    {
        lock (_io)
        {
            _h.Dispose();
            if (Open() is not { } r) return false;
            (_h, _out) = (r.Handle, r.Out);
            _last = null;
            return true;
        }
    }
    public void Abort() => Hid.Cancel(_h);

    public static NollieTarget? Probe(Func<IReadOnlyList<int>> leds)
    {
        try
        {
            if (Open() is not { } r) return null;
            RgbSettings.Log($"{r.Model} gefunden (Out {r.Out}) – wird direkt gesteuert");
            if (r.Os2) Task.Run(() => LogInfo(r.Path, r.Model));
            return new NollieTarget(r.Handle, r.Out, r.Model, leds) { SupportsMemory = r.Os2 };
        }
        catch (Exception ex) { RgbSettings.Log("Nollie: " + ex.Message); }
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    /// Nur LESEN (keine Einstellung wird verändert): Firmware, Modus und gespeicherte Effekt-Einstellungen der neuen
    /// Nollie-Firmware (OS2) abfragen und ins RGB-Protokoll schreiben – Grundlage, um später die eingebauten
    /// Effekte und den Speicher des Nollie zu nutzen. Befehle wie beim OS2-Protokoll (GET_CONFIG FC, GET_EFFECT F9,
    /// GET_CORE F5); Bootloader-/Update-Befehle werden nie gesendet.
    static void LogInfo(string path, string model)
    {
        try
        {
            Thread.Sleep(1500);
            using var h = CreateFile(path, 0xC0000000, 0x3, IntPtr.Zero, 3, 0x40000000 /* OVERLAPPED */, IntPtr.Zero);
            if (h.IsInvalid) { RgbSettings.Log($"{model}: Abfrage nicht möglich (Fehler {Marshal.GetLastWin32Error()})"); return; }
            using var fs = new FileStream(h, FileAccess.ReadWrite, 1, true);
            string? Get(string what, params byte[] cmd)
            {
                var b = new byte[65];
                cmd.CopyTo(b, 1);
                fs.Write(b, 0, b.Length);
                var r = new byte[65];
                var t = fs.ReadAsync(r, 0, r.Length);
                if (!t.Wait(400)) return $"{what}: keine Antwort";
                int n = t.Result;
                int len = Math.Min(n, 40);
                return $"{what}: " + BitConverter.ToString(r, 1, Math.Max(0, len - 1));
            }
            var lines = new List<string?>
            {
                Get("Version", 0xFC, 0x01),
                Get("Firmware", 0xFC, 0x02),
                Get("Modus", 0xF9, 0x01),
                Get("Effekt Canvas 0", 0xF9, 0x02, 0x00),
                Get("Canvas-Zahl", 0xF9, 0x04),
                Get("Start-Canvas-Zahl", 0xF9, 0x05),
                Get("LED-Zahlen", 0xF9, 0x08),
                Get("Start-Ablauf", 0xF9, 0x13),
                Get("Leerlauf-Zeit", 0xF5, 0x16),
            };
            RgbSettings.Log($"{model} – Geräte-Infos (nur gelesen): " + string.Join(" | ", lines.Where(x => x != null)));
        }
        catch (Exception ex) { RgbSettings.Log($"{model}: Abfrage fehlgeschlagen: {ex.Message}"); }
    }

    /// Effekt-Einstellungen in den Nollie schreiben (je Befehl ein Bericht, kurze Pausen – der Nollie speichert jeden Befehl)
    public bool WriteMemory(List<byte[]> cmds)
    {
        if (!SupportsMemory) return false;
        bool ok = true;
        foreach (var c in cmds)
        {
            var buf = new byte[_out];
            Array.Copy(c, 0, buf, 1, Math.Min(c.Length, _out - 1));
            ok &= Send(buf);
            Thread.Sleep(40);
        }
        _last = null;   // danach wieder alles live senden
        return ok;
    }

    /// Kanäle mit LEDs (0 = Kanal aus)
    int[] Active()
    {
        var l = _leds();
        var res = new List<int>();
        for (int c = 0; c < Channels; c++) if (c < l.Count && l[c] > 0) res.Add(c);
        return res.ToArray();
    }

    public string Id => "nollie8";
    public string Name => _model;
    public string Kind => "ARGB-Controller";
    public int[] Segments
    {
        get
        {
            var l = _leds();
            return Active().Select(c => Math.Clamp(l[c], 1, MaxLeds)).ToArray();
        }
    }

    public string[] SegmentNames => Active().Select(c => $"Kanal {c + 1}").ToArray();
    public string SegmentKey(int i) { var a = Active(); return i < a.Length ? $"{Id}#ch{a[i] + 1}" : $"{Id}#{i}"; }
    public void Begin() { _last = null; _fails = 0; }

    readonly object _io = new();
    /// Neue Firmware (OS2): kann Effekte im Nollie speichern
    public bool SupportsMemory { get; private set; }

    bool Send(byte[] buf)
    {
        bool ok;
        lock (_io) ok = WriteFile(_h, buf, buf.Length, out _, IntPtr.Zero);
        if (ok) { _fails = 0; return true; }
        if (++_fails == 1) RgbSettings.Log($"{_model}: Senden fehlgeschlagen (Fehler {Marshal.GetLastWin32Error()})");
        return false;
    }

    public bool Write(IReadOnlyList<Color[]> s)
    {
        var act = Active();
        // Alle Pakete bauen, unveränderte weglassen (spart USB-Last); alle 2 s trotzdem alles senden
        bool full = _last == null || (DateTime.Now - _lastFull).TotalSeconds >= 2;
        var sent = _last ??= new byte[Channels * PacketsPerChannel][];
        bool any = false, ok = true;
        for (int i = 0; i < act.Length && i < s.Count; i++)
        {
            int ch = act[i];
            var cols = s[i];
            int n = Math.Min(cols.Length, MaxLeds);
            int packets = (n + PerPacket - 1) / PerPacket;
            for (int p = 0; p < packets; p++)
            {
                var buf = new byte[_out];
                buf[1] = (byte)(p + ch * PacketsPerChannel);
                for (int k = 0; k < PerPacket; k++)
                {
                    int li = p * PerPacket + k;
                    if (li >= n) break;
                    var c = cols[li];
                    buf[2 + k * 3] = c.G; buf[3 + k * 3] = c.R; buf[4 + k * 3] = c.B;
                }
                int slot = ch * PacketsPerChannel + p;
                if (!full && sent[slot] is byte[] prev && prev.AsSpan().SequenceEqual(buf)) continue;
                if (!Send(buf)) return false;   // beim nächsten Bild noch einmal senden
                sent[slot] = buf;
                any = true;
            }
        }
        if (any)
        {
            var show = new byte[_out];
            show[1] = 0xFF;
            ok &= Send(show);
        }
        if (full) _lastFull = DateTime.Now;
        return ok;
    }

    public void End() { }
    public void Dispose() => _h.Dispose();
}

sealed class Ite8291Lightbar : IRgbTarget, IReconnect, IDisposable
{
    SafeFileHandle _h;
    int _feat;
    Color? _last;
    DateTime _lastSend;
    bool _logged;

    [DllImport("hid.dll", SetLastError = true)] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);

    Ite8291Lightbar(SafeFileHandle h, int feat) { _h = h; _feat = feat; }

    static (SafeFileHandle Handle, int FeatureLength, int OutLength, string Path)? Open()
    {
        var r = Hid.OpenUsage(0x048D, 0x7001, 0xFF03);
        if (r is { FeatureLength: < 9 }) { r.Value.Handle.Dispose(); return null; }
        return r;
    }

    public bool Reconnect()
    {
        _h.Dispose();
        if (Open() is not { } r) return false;
        (_h, _feat) = (r.Handle, r.FeatureLength);
        return true;
    }
    public void Abort() => Hid.Cancel(_h);

    public static Ite8291Lightbar? Probe()
    {
        try
        {
            var r = Open();
            if (r == null) return null;
            RgbSettings.Log("Lichtleiste ITE 8291 gefunden (048D:7001)");
            return new Ite8291Lightbar(r.Value.Handle, r.Value.FeatureLength);
        }
        catch (Exception ex) { RgbSettings.Log("Lichtleiste: " + ex.Message); return null; }
    }

    bool Feature(params byte[] cmd)
    {
        var b = new byte[_feat];
        Array.Copy(cmd, 0, b, 1, Math.Min(cmd.Length, _feat - 1));
        return HidD_SetFeature(_h, b, b.Length);
    }

    public string Id => "ite8291-lightbar";
    public string Name => "Laptop-Lichtleiste";
    public string Kind => "Lichtleiste";
    public int[] Segments => new[] { 1 };
    public void Begin() { _last = null; }

    public bool Write(IReadOnlyList<Color[]> s)
    {
        if (s.Count == 0 || s[0].Length == 0) return true;
        var c = s[0][0];
        if (_last is Color l && Math.Abs(l.R - c.R) + Math.Abs(l.G - c.G) + Math.Abs(l.B - c.B) < 6) return true;
        if ((DateTime.Now - _lastSend).TotalMilliseconds < 60) return true;
        bool ok = Feature(0x14, 0x00, 0x01, c.R, c.G, c.B, 0, 0) && Feature(0x08, 0x02, 0x01, 0x05, 100, 0x01, 0x00, 0x00);
        if (!ok && !_logged) { _logged = true; RgbSettings.Log($"Lichtleiste: Befehl abgelehnt (Fehler {Marshal.GetLastWin32Error()})"); }
        _lastSend = DateTime.Now;
        if (!ok) return false;   // nicht als gesendet merken – sonst blieb die Leiste auf der alten Farbe stehen
        _logged = false;
        _last = c;
        return true;
    }

    public void End() { }
    public void Dispose() => _h.Dispose();
}
