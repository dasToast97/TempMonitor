using System.Diagnostics;

namespace TempMonitor;

/// Gerät, das sich nach einem Fehler (USB kurz weg, Energiesparmodus, anderes Programm) selbst neu verbinden kann
interface IReconnect
{
    /// Alte Verbindung schließen und das Gerät neu suchen
    bool Reconnect();
    /// Hängenden Aufruf abbrechen
    void Abort();
}

// ===========================================================================
// Ein Arbeiter je LED-Gerät: bekommt immer nur das neueste Bild und schickt es in eigenem Tempo.
// Früher schrieb ein einziger Thread reihum an alle – ein langsames oder hängendes Gerät ließ alle anderen stehen,
// und nach einem USB-Aussetzer blieb ein Gerät bis zum Neustart dunkel.
// ===========================================================================
sealed class RgbWorker
{
    public enum Link { Starting, Ok, Retrying }

    readonly IRgbTarget _t;
    readonly AutoResetEvent _wake = new(false);
    readonly Thread _thread;
    IReadOnlyList<Color[]>? _next;
    volatile bool _run = true;
    long _busySince;
    int _aborted;

    public IRgbTarget Target => _t;
    public Link State { get; private set; } = Link.Starting;
    public int Reconnects { get; private set; }

    public RgbWorker(IRgbTarget t)
    {
        _t = t;
        _thread = new Thread(Loop) { IsBackground = true, Name = "RGB " + t.Name };
        _thread.Start();
    }

    /// Neuestes Bild übergeben (ein noch nicht gesendetes älteres wird ersetzt)
    public void Submit(IReadOnlyList<Color[]> frame)
    {
        // Unverändertes Bild (statische Farbe): einmal pro Sekunde auffrischen genügt – entlastet USB und Prozessor
        long now = Environment.TickCount64;
        if (State != Link.Ok || _failing || now - _lastSubmit >= 1000 || !Same(_last, frame))
        {
            _last = frame;
            _lastSubmit = now;
            Volatile.Write(ref _next, frame);
            _wake.Set();
        }
        // Seit 5 s im selben Aufruf: USB-Gerät hängt -> abbrechen, damit es sich neu verbinden kann
        long b = Interlocked.Read(ref _busySince);
        if (b != 0 && Environment.TickCount64 - b > 5000 && Interlocked.Exchange(ref _aborted, 1) == 0)
        {
            RgbSettings.Log($"{_t.Name}: antwortet seit 5 s nicht – Verbindung wird getrennt");
            State = Link.Retrying;
            if (_t is IReconnect r) Task.Run(() => { try { r.Abort(); } catch { } });
        }
    }

    IReadOnlyList<Color[]>? _last;
    long _lastSubmit;
    volatile bool _failing;   // letztes Bild kam nicht an: gleich weiter versuchen, nicht erst nach einer Sekunde
    static bool Same(IReadOnlyList<Color[]>? a, IReadOnlyList<Color[]> b)
    {
        if (a == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (!a[i].AsSpan().SequenceEqual(b[i])) return false;
        return true;
    }

    public void Stop(int waitMs = 1500)
    {
        _run = false;
        _wake.Set();
        if (Thread.CurrentThread != _thread) _thread.Join(waitMs);
    }

    bool Guard(Func<bool> a)
    {
        Interlocked.Exchange(ref _busySince, Environment.TickCount64);
        try { return a(); }
        catch (Exception ex) { RgbSettings.Log($"{_t.Name}: {ex.Message}"); return false; }
        finally { Interlocked.Exchange(ref _busySince, 0); _aborted = 0; }
    }

    void Loop()
    {
        Guard(() => { _t.Begin(); return true; });
        int fails = 0, tries = 0;
        long firstFail = 0, last = 0;
        int gap = 1000 / Math.Max(1, _t.MaxFps);
        while (_run)
        {
            _wake.WaitOne(1000);
            if (!_run) break;
            long wait = last + gap - Environment.TickCount64;
            if (wait > 0) Thread.Sleep((int)wait);
            if (Interlocked.Exchange(ref _next, null) is not { } frame) continue;
            last = Environment.TickCount64;
            if (Guard(() => _t.Write(frame)))
            {
                if (State != Link.Ok)
                {
                    if (State == Link.Retrying) RgbSettings.Log($"{_t.Name}: wieder da");
                    State = Link.Ok;
                }
                fails = tries = 0;
                _failing = false;
                continue;
            }
            if (fails++ == 0) firstFail = last;
            _failing = true;
            // Einzelne Aussetzer übergehen; ab 5 Fehlern oder 2 Sekunden neu verbinden
            if (fails < 5 && last - firstFail < 2000) continue;
            if (State != Link.Retrying) RgbSettings.Log($"{_t.Name}: Bilder kommen nicht an – verbinde neu");
            State = Link.Retrying;
            Pause(tries switch { 0 => 300, 1 => 1000, 2 => 2000, 3 => 5000, _ => 10000 });
            if (!_run) break;
            tries++;
            bool ok = _t is not IReconnect rc || Guard(rc.Reconnect);
            if (ok)
            {
                Reconnects++;
                Guard(() => { _t.Begin(); return true; });
                fails = 0;
            }
        }
        Guard(() => { _t.End(); return true; });
    }

    void Pause(int ms)
    {
        for (var sw = Stopwatch.StartNew(); _run && sw.ElapsedMilliseconds < ms;) Thread.Sleep(50);
    }
}

/// Gleichmäßige kurze Pausen: Thread.Sleep springt unter Windows in 15-ms-Schritten, dadurch ruckelten die Effekte.
/// Nutzt den hochauflösenden Zeitgeber (ab Windows 10 1803), sonst normales Warten.
sealed class SmoothPause : IDisposable
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateWaitableTimerExW(IntPtr attr, IntPtr name, uint flags, uint access);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr cb, IntPtr arg, bool resume);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    IntPtr _h;
    public SmoothPause() { try { _h = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 2, 0x1F0003); } catch { } }

    public void Wait(long ms)
    {
        if (ms <= 0) { Thread.Yield(); return; }
        long due = -ms * 10000;
        if (_h == IntPtr.Zero || !SetWaitableTimer(_h, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) { Thread.Sleep((int)ms); return; }
        WaitForSingleObject(_h, (uint)ms + 50);
    }

    public void Dispose() { if (_h != IntPtr.Zero) CloseHandle(_h); _h = IntPtr.Zero; }
}
