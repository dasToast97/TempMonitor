using System.Diagnostics;

namespace TempMonitor;

// ===========================================================================
// Uhr für die Steuerung: läuft gleichmäßig weiter, auch wenn Windows die Uhrzeit verstellt
// (Zeitumstellung, Abgleich nach dem Start). In Tests lässt sie sich von Hand vorstellen.
// ===========================================================================
static class Uhr
{
    static readonly DateTime Start = DateTime.Now;
    static readonly Stopwatch Watch = Stopwatch.StartNew();
    public static Func<DateTime>? Test;
    public static DateTime Now => Test?.Invoke() ?? Start + Watch.Elapsed;
}

// ===========================================================================
// Überwacht einen Messwert (CPU, GPU, Hot Spot, Mainboard):
//   - zu heiß      -> Notkühlung, mit Nachlauf, damit sie nicht an- und ausgeht
//   - weg          -> Sensor antwortet nicht mehr, obwohl er schon einmal da war
//   - eingefroren  -> Wert steht minutenlang exakt gleich, obwohl sich die Last stark ändert
// Im Zweifel zählt immer die sichere Seite: lieber etwas lauter als zu warm.
// ===========================================================================
sealed class TempWatch
{
    public const int LostAfter = 6;            // Messungen ohne Wert
    public const float ReleaseBelow = 5f;      // °C unter der Grenze
    public const double ReleaseSeconds = 10;
    const double FrozenSeconds = 120;

    public bool Hot { get; private set; }
    public bool Lost { get; private set; }
    public bool Frozen { get; private set; }
    /// Messwert ist gerade nicht vertrauenswürdig
    public bool Blind => Lost || Frozen;
    public float? Last { get; private set; }
    /// Langsam geglättet – Grundlage für die Vorstufe vor der Notkühlung
    public float? Slow { get; private set; }

    int _hotTicks, _missing;
    DateTime? _coolSince, _sameSince;
    float _sameValue = float.NaN, _load, _loadMin, _loadMax;

    public void Update(float? value, float? load, float critical, bool canFreeze, DateTime now)
    {
        if (value is not float v)
        {
            // Nie gesehen = das Bauteil gibt es nicht, kein Fehler
            if (Last != null && ++_missing >= LostAfter) Lost = true;
            _coolSince = null;   // ohne Messwert wird eine laufende Notkühlung nicht beendet
            return;
        }
        _missing = 0;
        Lost = false;
        Last = v;
        Slow = Slow is float s ? s + (v > s ? 0.12f : 0.2f) * (v - s) : v;

        // --- zu heiß: knapp darüber zwei Messungen lang, deutlich darüber sofort ---
        _hotTicks = v >= critical ? _hotTicks + 1 : 0;
        if (_hotTicks >= 2 || v >= critical + 3) Hot = true;
        if (Hot && v < critical - ReleaseBelow)
        {
            _coolSince ??= now;
            if ((now - _coolSince.Value).TotalSeconds >= ReleaseSeconds) { Hot = false; _coolSince = null; }
        }
        else _coolSince = null;

        // --- eingefroren: exakt gleicher Wert, obwohl sich die Last um mindestens 40 Punkte bewegt hat ---
        float l = load ?? 0;
        if (v != _sameValue)
        {
            _sameValue = v; _sameSince = now; _load = _loadMin = _loadMax = l;
            Frozen = false;
            return;
        }
        _load += 0.1f * (l - _load);
        _loadMin = Math.Min(_loadMin, _load);
        _loadMax = Math.Max(_loadMax, _load);
        Frozen = canFreeze && load != null && _sameSince is DateTime t && (now - t).TotalSeconds >= FrozenSeconds && _loadMax - _loadMin >= 40;
    }

    /// Mindestleistung, solange der Messwert fehlt oder nicht stimmt
    public float BlindFloor(Component c, float critical)
    {
        if (!Blind) return 0;
        if (Hot || Last >= critical - 10) return 100;
        return c switch
        {
            Component.Cpu => 70,
            // Eine abgeschaltete Grafikkarte (Laptop, Ruhezustand) meldet auch nichts – war sie kühl, genügt wenig
            Component.Gpu or Component.Hotspot => Last < 60 ? 45 : 70,
            _ => 50,
        };
    }

    /// Vorstufe: in den letzten 8 °C vor der Grenze steigt die Mindestleistung gleichmäßig auf 100 %,
    /// statt erst bei der Grenze schlagartig aufzudrehen. Kurze Spitzen zählen wegen der Glättung kaum.
    public float ApproachFloor(float critical) =>
        Slow is float s ? Math.Clamp((s - (critical - 8f)) / 8f * 100f, 0f, 100f) : 0f;
}

// ===========================================================================
// Merkt sich auf der Platte, dass Toast Temperatur gerade Lüfter steuert. Liegt die Datei beim nächsten
// Start noch da (und der PC lief durch), wurde das Programm hart beendet: Die Lüfter stehen dann noch auf
// dem letzten Wert und NICHT auf der BIOS-Regelung.
// ===========================================================================
static class FanSession
{
    public static string FilePath = Path.Combine(AppPaths.Config, "steuerung-aktiv.txt");
    static volatile bool _active;

    /// Letzte Sitzung endete ohne sauberes Zurückgeben der Lüfter
    public static bool Unclean { get; internal set; }

    /// Beim Start einmal prüfen, bevor irgendetwas gesteuert wird
    public static void Check()
    {
        Unclean = false;
        try
        {
            if (!File.Exists(FilePath)) return;
            var boot = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            // Nach einem echten Neustart hat das BIOS die Lüfter längst wieder selbst
            Unclean = File.GetLastWriteTimeUtc(FilePath) > boot;
            if (!Unclean) File.Delete(FilePath);
        }
        catch { }
    }

    public static void Begin()
    {
        if (_active) return;
        _active = true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, $"Toast Temperatur steuert die Lüfter seit {DateTime.Now:dd.MM.yyyy HH:mm:ss}");
        }
        catch { }
    }

    /// Lüfter sind zurückgegeben. Nach einem Absturz bleibt der Vermerk bis zum nächsten PC-Neustart liegen,
    /// denn so lange kann das BIOS nicht wieder übernehmen.
    public static void End()
    {
        _active = false;
        if (Unclean) return;
        try { File.Delete(FilePath); } catch { }
    }
}
