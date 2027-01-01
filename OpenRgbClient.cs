using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace TempMonitor;

// ===========================================================================
// OpenRGB: über dessen SDK-Server (Port 6742) alle Geräte, die OpenRGB kennt
// Protokoll-Version 1: Kopf "ORGB" + Geräte-ID + Paket-ID + Größe (je 4 Byte, little endian)
//
// Ein einziger Lese-Thread verteilt alles, was hereinkommt. Früher lasen Verbindungsaufbau und Lese-Thread
// nacheinander: Meldete OpenRGB genau dazwischen „Geräteliste geändert“, ging das verloren – und antwortete ein
// Gerät zu langsam, fehlte es still bis zum nächsten Neustart. Das war der Grund, warum mal Geräte fehlten.
// ===========================================================================
sealed class OpenRgbClient : IDisposable
{
    const uint ReqCount = 0, ReqData = 1, ReqVersion = 40, SetName = 50, DeviceListUpdated = 100,
               ResizeZoneId = 1000, UpdateLeds = 1050, SetCustomMode = 1100;
    const int MaxPacket = 1 << 24;

    public sealed class OpenRgbDevice
    {
        public uint Index;
        public string Name = "";
        public int Type;
        public List<(string Name, int Leds, int Min, int Max)> Zones = new();
        /// Hat Zonen, deren LED-Anzahl man einstellen muss (z. B. ARGB-Controller wie Nollie: Kanäle starten oft mit 0 LEDs)
        public bool Resizable => Zones.Any(z => z.Max > z.Min);
        public int TotalLeds;
    }

    /// Eine Verbindung. Neue Verbindung = neues Objekt, damit sich alt und neu nie vermischen.
    sealed class Link
    {
        public required TcpClient Tcp; public required NetworkStream Net;
        public readonly BlockingCollection<(uint Dev, uint Id, byte[] Data)> Replies = new();
        public volatile bool Dead;
        public void Close()
        {
            Dead = true;
            try { Net.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
            try { Replies.CompleteAdding(); } catch { }
        }
    }

    readonly int _port;
    readonly object _sendGate = new();
    volatile Link? _link;
    uint _proto;

    public OpenRgbClient(int port = 6742) => _port = port;

    public IReadOnlyList<OpenRgbDevice> Devices { get; private set; } = Array.Empty<OpenRgbDevice>();
    public bool Connected => _link is { Dead: false };
    /// Geräteliste hat sich geändert (Nummern können sich verschieben) oder Verbindung weg -> neu einlesen
    public volatile bool NeedsRefresh;
    /// Geräte, die beim letzten Einlesen nicht geantwortet haben
    public int Missing { get; private set; }
    public string Status { get; private set; } = "nicht verbunden";
    /// Sofort Bescheid geben, statt auf die nächste Suche zu warten
    public event Action? Changed;

    public bool Connect()
    {
        Dispose();
        Link? link = null;
        try
        {
            var tcp = new TcpClient { NoDelay = true, SendTimeout = 2000 };
            var task = tcp.ConnectAsync("127.0.0.1", _port);
            // Fehler beim Verbinden (OpenRGB läuft nicht) still abfangen – sonst meldet .NET später einen Fehler
            task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            bool ok = false;
            try { ok = task.Wait(600) && tcp.Connected; } catch { }
            if (!ok) { tcp.Dispose(); Status = "OpenRGB läuft nicht (oder SDK-Server aus)"; return false; }

            link = new Link { Tcp = tcp, Net = tcp.GetStream() };
            _link = link;
            var mine = link;
            new Thread(() => ReadLoop(mine)) { IsBackground = true, Name = "OpenRGB-Lesen" }.Start();

            Send(link, 0, SetName, Encoding.ASCII.GetBytes("Toast Temperatur\0"));
            var v = Ask(link, 0, ReqVersion, BitConverter.GetBytes(1u), 1500);
            _proto = v is { Length: >= 4 } ? Math.Min(1u, BitConverter.ToUInt32(v, 0)) : 0;
            return ReadDevices(link);
        }
        catch (Exception ex)
        {
            Status = "Fehler: " + ex.Message;
            RgbSettings.Log("OpenRGB: " + ex.Message);
            link?.Close();
            if (_link == link) _link = null;
            return false;
        }
    }

    /// Geräteliste über die bestehende Verbindung neu einlesen
    public bool Refresh()
    {
        if (_link is not { Dead: false } link) return Connect();
        try { return ReadDevices(link); }
        catch (Exception ex)
        {
            RgbSettings.Log("OpenRGB: " + ex.Message);
            return Connect();
        }
    }

    bool ReadDevices(Link link)
    {
        var list = new List<OpenRgbDevice>();
        int missing = 0;
        // Ändert sich die Liste, während sie gelesen wird (OpenRGB sucht beim Start noch), noch einmal von vorn
        for (int round = 0; round < 4; round++)
        {
            NeedsRefresh = false;
            list.Clear();
            missing = 0;
            var c = Ask(link, 0, ReqCount, Array.Empty<byte>(), 3000) ?? throw new IOException("keine Antwort");
            uint count = Math.Min(BitConverter.ToUInt32(c, 0), 256);
            for (uint i = 0; i < count && !NeedsRefresh; i++)
            {
                byte[] ask = _proto >= 1 ? BitConverter.GetBytes(_proto) : Array.Empty<byte>();
                var d = Ask(link, i, ReqData, ask, 3000) ?? Ask(link, i, ReqData, ask, 4000);   // ein zweiter Versuch
                if (d == null) { missing++; RgbSettings.Log($"OpenRGB: Gerät {i + 1} von {count} antwortet nicht"); continue; }
                if (Parse(d, i) is not OpenRgbDevice dev) { RgbSettings.Log($"OpenRGB: Gerät {i + 1} nicht lesbar"); continue; }
                if (dev.TotalLeds > 0 || dev.Resizable) list.Add(dev);
            }
            if (link.Dead) throw new IOException("Verbindung getrennt");
            if (!NeedsRefresh) break;
            Thread.Sleep(400);
        }
        Devices = list.ToArray();
        Missing = missing;
        Status = $"verbunden · {list.Count} Geräte" + (missing > 0 ? $" · {missing} antworten nicht" : "");
        RgbSettings.Log($"OpenRGB: Protokoll {_proto}, Geräte: " + string.Join(", ", list.Select(x => $"{x.Name} ({x.TotalLeds} LEDs)")));
        return true;
    }

    /// Frage stellen und auf genau die passende Antwort warten (gleiche Paket-ID und gleiches Gerät)
    byte[]? Ask(Link link, uint dev, uint id, byte[] payload, int timeoutMs)
    {
        while (link.Replies.TryTake(out _)) { }   // verspätete Antworten früherer Fragen
        Send(link, dev, id, payload);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!link.Replies.TryTake(out var r, (int)Math.Max(1, timeoutMs - sw.ElapsedMilliseconds)))
            {
                if (link.Dead) throw new IOException("Verbindung getrennt");
                return null;
            }
            if (r.Id == id && (id != ReqData || r.Dev == dev)) return r.Data;
        }
        return null;
    }

    void Send(Link link, uint dev, uint id, byte[] payload)
    {
        var buf = new byte[16 + payload.Length];
        "ORGB"u8.CopyTo(buf);
        BitConverter.TryWriteBytes(buf.AsSpan(4), dev);
        BitConverter.TryWriteBytes(buf.AsSpan(8), id);
        BitConverter.TryWriteBytes(buf.AsSpan(12), (uint)payload.Length);
        payload.CopyTo(buf, 16);
        try { lock (_sendGate) link.Net.Write(buf, 0, buf.Length); }
        catch
        {
            // Halb gesendetes Paket: die Verbindung ist danach nicht mehr im Takt -> neu aufbauen
            Lost(link);
            throw;
        }
    }

    void Lost(Link link)
    {
        if (link.Dead) return;
        link.Close();
        if (_link != link) return;
        NeedsRefresh = true;
        Status = "Verbindung getrennt – wird neu aufgebaut";
        Changed?.Invoke();
    }

    void ReadLoop(Link link)
    {
        try
        {
            var head = new byte[16];
            while (!link.Dead)
            {
                link.Net.ReadExactly(head);
                if (head[0] != 'O' || head[1] != 'R' || head[2] != 'G' || head[3] != 'B') break;
                uint dev = BitConverter.ToUInt32(head, 4), pid = BitConverter.ToUInt32(head, 8), size = BitConverter.ToUInt32(head, 12);
                if (size > MaxPacket) break;
                var data = new byte[size];
                link.Net.ReadExactly(data);
                if (pid == DeviceListUpdated)
                {
                    NeedsRefresh = true;
                    RgbSettings.Log("OpenRGB: Geräteliste geändert – lese neu ein");
                    Changed?.Invoke();
                }
                else link.Replies.Add((dev, pid, data));
            }
        }
        catch { }
        Lost(link);
    }

    OpenRgbDevice? Parse(byte[] d, uint index)
    {
        try
        {
            int p = 4;   // data_size
            int I32() { int v = BitConverter.ToInt32(d, p); p += 4; return v; }
            ushort U16() { ushort v = BitConverter.ToUInt16(d, p); p += 2; return v; }
            string Str() { int len = U16(); string s = len > 0 ? Encoding.UTF8.GetString(d, p, Math.Max(0, len - 1)) : ""; p += len; return s; }

            var dev = new OpenRgbDevice { Index = index };
            dev.Type = I32();
            dev.Name = Str();
            if (_proto >= 1) Str();          // vendor
            Str(); Str(); Str(); Str();      // description, version, serial, location
            int modes = U16();
            I32();                           // active_mode
            for (int m = 0; m < modes; m++)
            {
                Str();
                p += 4 * 9;                  // value, flags, speed min/max, colors min/max, speed, direction, color_mode
                int nc = U16();
                p += 4 * nc;
            }
            int zones = U16();
            for (int z = 0; z < zones; z++)
            {
                string zn = Str();
                I32();                       // type
                int min = I32(), max = I32();
                int cnt = I32();
                int matrix = U16();
                p += matrix;
                dev.Zones.Add((zn, cnt, min, max));
            }
            dev.TotalLeds = U16();
            return dev;
        }
        catch { return null; }
    }

    /// LED-Anzahl einer Zone setzen (z. B. Kanal eines ARGB-Controllers) – danach Geräteliste neu einlesen
    public bool ResizeZone(OpenRgbDevice dev, int zone, int size)
    {
        if (_link is not { Dead: false } link) return false;
        try
        {
            var buf = new byte[8];
            BitConverter.TryWriteBytes(buf, zone);
            BitConverter.TryWriteBytes(buf.AsSpan(4), size);
            Send(link, dev.Index, ResizeZoneId, buf);
            NeedsRefresh = true;
            RgbSettings.Log($"OpenRGB: {dev.Name} Zone {zone} auf {size} LEDs gesetzt");
            return true;
        }
        catch { return false; }
    }

    public bool CustomMode(OpenRgbDevice dev)
    {
        if (NeedsRefresh || _link is not { Dead: false } link) return false;
        try { Send(link, dev.Index, SetCustomMode, Array.Empty<byte>()); return true; } catch { return false; }
    }

    public bool Write(OpenRgbDevice dev, Color[] colors)
    {
        if (_link is not { Dead: false } link) return false;
        if (NeedsRefresh) return true;   // Nummern evtl. verschoben: nichts an falsche Geräte schicken
        try
        {
            int n = dev.TotalLeds;
            var buf = new byte[4 + 2 + 4 * n];
            BitConverter.TryWriteBytes(buf, (uint)buf.Length);
            BitConverter.TryWriteBytes(buf.AsSpan(4), (ushort)n);
            for (int i = 0; i < n && i < colors.Length; i++)
            {
                var c = colors[i];
                buf[6 + i * 4] = c.R; buf[7 + i * 4] = c.G; buf[8 + i * 4] = c.B;
            }
            Send(link, dev.Index, UpdateLeds, buf);
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        var l = _link;
        _link = null;
        l?.Close();
    }
}

sealed class OpenRgbTarget : IRgbTarget
{
    readonly OpenRgbClient _client;
    volatile OpenRgbClient.OpenRgbDevice _dev;
    Color[]? _sent;
    long _lastMode, _lastSend;

    public OpenRgbClient.OpenRgbDevice Device => _dev;
    public OpenRgbClient Client => _client;
    public OpenRgbTarget(OpenRgbClient client, OpenRgbClient.OpenRgbDevice dev, string key) { _client = client; _dev = dev; Name = key; }

    /// Kennungen für alle Geräte: gleiche Modelle (z. B. vier RAM-Riegel) bekommen „(2)“, „(3)“ … – das erste behält
    /// seine bisherige Kennung, damit gespeicherte Gruppen und Häkchen weiter passen
    public static List<(string Key, OpenRgbClient.OpenRgbDevice Dev)> Keys(IEnumerable<OpenRgbClient.OpenRgbDevice> devs)
    {
        var count = new Dictionary<string, int>();
        var res = new List<(string, OpenRgbClient.OpenRgbDevice)>();
        foreach (var d in devs)
        {
            int n = count[d.Name] = count.GetValueOrDefault(d.Name) + 1;
            res.Add((n == 1 ? d.Name : $"{d.Name} ({n})", d));
        }
        return res;
    }

    /// Nach erneutem Einlesen: gleiches Gerät, evtl. andere Nummer
    public bool Rebind(OpenRgbClient.OpenRgbDevice dev)
    {
        bool same = dev.TotalLeds == _dev.TotalLeds && dev.Zones.SequenceEqual(_dev.Zones);
        _dev = dev;
        _sent = null;
        _lastMode = 0;
        return same;
    }

    public string Id => "openrgb:" + Name;
    public string Name { get; }
    public string Kind => "OpenRGB";
    public int MaxFps => 30;
    public int[] Segments
    {
        get
        {
            var d = _dev;
            var z = d.Zones.Where(x => x.Leds > 0).Select(x => x.Leds).ToArray();
            return z.Length > 0 ? z : d.TotalLeds > 0 ? new[] { d.TotalLeds } : Array.Empty<int>();
        }
    }
    public string[] SegmentNames
    {
        get
        {
            var z = _dev.Zones.Where(x => x.Leds > 0).Select(x => x.Name).ToArray();
            return z.Length > 1 ? z : new[] { "" };
        }
    }
    public string SegmentKey(int i) { var z = _dev.Zones.Where(x => x.Leds > 0).ToList(); return i < z.Count ? $"{Id}#{z[i].Name}" : $"{Id}#{i}"; }

    public void Begin()
    {
        _sent = null;
        if (_client.CustomMode(_dev)) _lastMode = Environment.TickCount64;
    }

    public bool Write(IReadOnlyList<Color[]> s)
    {
        if (!_client.Connected) return false;
        long now = Environment.TickCount64;
        // Manche Geräte fallen nach einem Neustart/Standby aus dem Direktmodus -> alle 10 s erneut setzen
        if (_lastMode == 0 || now - _lastMode >= 10000) Begin();
        var flat = s.Count == 1 ? s[0] : s.SelectMany(x => x).ToArray();
        // Nur senden, wenn sich etwas geändert hat; jede Sekunde trotzdem einmal (falls ein Bild verloren ging)
        if (_sent != null && now - _lastSend < 1000 && _sent.AsSpan().SequenceEqual(flat)) return true;
        if (!_client.Write(_dev, flat)) return false;
        _sent = flat;
        _lastSend = now;
        return true;
    }
    public void End() { }
}
