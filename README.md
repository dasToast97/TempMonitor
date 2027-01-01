# Toast Temperatur

Kleines Windows-11-Programm, das alle verfügbaren Temperatursensoren
(CPU, Grafikkarte, Mainboard, RAM, SSDs/Festplatten) live ausliest und
für jeden Sensor einen Verlaufsgraphen der letzten 5 Minuten zeigt.

- Aktualisierung jede Sekunde
- Farbe je nach Temperatur: grün < 50 °C, gelb < 70 °C, orange < 85 °C, rot darüber
- Min/Max pro Sensor (Rechtsklick auf eine Kachel)
- Leiste links: Seiten, Lüfterprofil mit einem Klick, Schutz-Anzeige; Strg+1 bis 5 wechselt die Seite
- „Immer im Vordergrund“ zum Mitlaufen beim Spielen/Rendern
- **Eingebauter Updater**: sucht beim Start nach neuen GitHub Releases, fragt nach
  („Jetzt aktualisieren“ / „Später“ / „Diese Version überspringen“) und installiert sich selbst neu
- Sucht außerdem **jede Minute** nach Updates (abschaltbar in den Einstellungen): bei offenem Fenster mit Nachfrage, im Hintergrund dezent als
  Hinweis im Infobereich (Klick darauf installiert). „Später“ fragt erst nach 2 Stunden wieder.

### Lüftersteuerung (Reiter „Lüfter“)

| Profil | Was es macht |
|---|---|
| Standard (BIOS) | Programm greift nicht ein |
| Energiesparend | Smart-Automatik, so leise wie möglich |
| Ausgewogen | Smart-Automatik, ruhig und kühl |
| Leistung | Smart-Automatik, kühl für Spiele & Rendern |
| Maximale Kühlung | Alle Lüfter 100 % |
| Eigene Kurve | Kurve pro Lüfter mit der Maus ziehen |

- Jeder Lüfter regelt nach **CPU, GPU und/oder Mainboard** (Häkchen auf der Karte) – das Bauteil,
  das gerade mehr Kühlung braucht, bestimmt die Drehzahl. Gehäuselüfter regeln standardmäßig nach CPU + GPU.
- **Mainboard-Grenze** (Standard 65 °C): Das Mainboard regelt nicht mit, dreht die Mainboard-Lüfter aber hoch,
  sobald es wärmer wird – so bleiben die Lüfter im Alltag leise.
- **Zieltemperaturen** für CPU, GPU und Mainboard sind je Profil einstellbar.
- Lüfter lassen sich **umbenennen**, als **Lüfter oder Pumpe** kennzeichnen und per **„Erkennen“**
  (5 Sekunden 100 %) zuordnen. Pumpen haben eine einstellbare Mindestleistung.
- Leere Anschlüsse ohne Lüfter werden ausgeblendet.
- Die **Smart-Automatik** lernt je Bauteil, welche Drehzahl bei welcher Auslastung die Zieltemperatur hält,
  und reagiert dadurch schon beim Lastanstieg. Gespeichert in `%AppData%\TempMonitor\fans.json`.

**Lüftergruppen:** Lüfter einer Gruppe drehen gemeinsam – der führende regelt, die anderen übernehmen seine Leistung.
„Automatisch gruppieren“ erkennt gleich benannte Lüfter (Front 1, Front 2 …), Pumpen und Lüfter mit gleichen
Temperaturquellen; oder per „Gruppe“ auf jeder Lüfter-Karte selbst zusammenstellen.

**Automatischer Profilwechsel** (Reiter Einstellungen): beim Spielen (Steam, Epic, GOG, Xbox, EA, Ubisoft, Riot,
Battle.net werden automatisch erkannt, eigene Programme lassen sich hinzufügen) und/oder nach Zeitplan mit Wochentagen.
Wer selbst ein Profil wählt, behält es, bis das Spiel bzw. der Zeitraum endet.

**XMG Oasis (externe Wasserkühlung für XMG-/Tongfang-/Uniwill-Laptops):** wird per Bluetooth gefunden
(Mk1 LCT21001 und Mk2 LCT22002). Lüfter und Pumpe erscheinen als eigene Karten im Reiter Lüfter und regeln nach CPU + GPU
wie alle anderen. Der Durchfluss wird überwacht (Warnung bei Störung). Pumpenspannung und die Werte beim Beenden sind einstellbar.
Das XMG Control Center sollte die Wasserkühlung nicht gleichzeitig steuern. Protokoll: `%AppData%\TempMonitor\oasis.log`.

**Tongfang-Laptops (XMG NEO u. a.):** Über die Firmware-Schnittstelle des Control Centers zeigt Toast Temperatur die
Drehzahlen der Laptop-Lüfter und stellt den Leistungsmodus passend zum Lüfterprofil ein (Leise / Ausgewogen / Leistung,
Lüfter-Boost bei „Maximale Kühlung“). Eine eigene Lüfterkurve bietet die Firmware nicht. Protokoll: `%AppData%\TempMonitor\laptop.log`.

**Kalibrierung:** misst je Lüfter die Höchstdrehzahl und ab wie viel Prozent er sicher anläuft – diese Grenze wird
danach als Untergrenze genutzt, damit kein Lüfter bei niedriger Leistung stehen bleibt.

**Lautlos im Leerlauf:** kalibrierte Lüfter bleiben in „Energiesparend“ und „Ausgewogen“ ganz stehen, solange CPU und GPU
unter der eingestellten Temperatur sind (Standard 50 °C), und laufen 4 °C darüber mit kurzem Anschub wieder an. Nie für Pumpen.

**Automatischer Profilwechsel** – Vorrang: Spiel → Programm-Regel (z. B. Blender → Leistung) → Leerlauf (keine Eingabe
seit X Minuten) → Zeitplan.

**Sparmodus** (Standard an): Laufwerke und Netzwerk werden seltener abgefragt; im Hintergrund ohne Lüftersteuerung
misst das Programm nur alle 2 Sekunden.

### Analyse

- **Verlauf** aus den Aufzeichnungen: Tag oder letzte 7 Tage wählen, Werte an-/abhaken, mit dem Mausrad zoomen,
  Bereich ziehen, Doppelklick zeigt wieder alles.
- **Gesundheits-Check:** Temperaturen unter Last und ihr Trend über 14 Tage, Abstand GPU ↔ Hot Spot
  (Hinweis auf alternde Wärmeleitpaste), SSD-Restlebensdauer und -Temperatur, Lüfter ohne Steuerung.
- **Kühlungs-Test:** lastet den Prozessor 3/5/10 Minuten voll aus, misst Höchst- und Dauertemperatur, Leistung,
  Heruntertakten und vergleicht mit früheren Tests (z. B. vor/nach dem Entstauben).

**Sicherheit (Notkühlung standardmäßig an):** Notkühlung mit einstellbaren Grenzwerten für CPU, GPU und Mainboard
und Stillstand-Erkennung. Beim Beenden übernimmt wieder das BIOS.

- Messen und Regeln laufen in eigenen Threads: Eine hängende Oberfläche, ein Laufwerk oder der Grafiktreiber hält die Lüfter nicht auf.
- Fehlt ein Temperaturwert 6 Sekunden lang oder steht er trotz wechselnder Last still, laufen die Lüfter vorsorglich schneller.
- Kommt 12 Sekunden lang kein Regel-Durchlauf, stellt ein Wächter alle Lüfter auf sichere Leistung (mindestens 70 %, Pumpen 100 %).
- **Absturz-Wächter** (zweiter kleiner Prozess, abschaltbar): startet das Programm nach einem Absturz oder Hänger neu. Die Mainboard-Lüfter
  laufen dann mit mindestens 60 % (Pumpen 100 %), bis der PC neu startet – erst dann kann das BIOS wieder übernehmen.

### RGB

Eigene Effekte für Mainboard (ASRock Polychrome), Nollie-Controller, Laptop-Beleuchtung und alle Geräte, die OpenRGB kennt.
Jedes Gerät läuft in eigenem Takt und verbindet sich nach einem Aussetzer selbst neu; der Zustand steht unter RGB → Geräte.
Protokoll: `%AppData%\TempMonitor\rgb.log`.

**AMD-Grafikkarten ab RX 6000:** Die Lüfter werden über AMD Overdrive 8 gesteuert (wie das Lüfter-Tuning
der AMD Software): Für die gewünschte Leistung werden alle 5 Kurvenpunkte auf diesen Wert gesetzt. Nur Lüfterwerte
und der Tuning-Modus werden verändert, nie Takt oder Spannung. Beim Beenden werden die ursprünglichen Werte
zurückgeschrieben. Lüfter, die trotzdem nicht reagieren, erkennt das Programm und meldet sie.

Mainboard-Lüfter brauchen den Treiber **PawnIO** (der Installer bietet ihn an). Hersteller-Tools
(Armoury Crate, MSI Center, iCUE …) sollten nicht gleichzeitig die Lüfter steuern.

### Hintergrund & Aufzeichnung

- Das **X schließt nicht**, sondern versteckt das Fenster – das Programm läuft im Infobereich weiter.
  Öffnen per Doppelklick auf das Symbol, **Beenden nur per Rechtsklick → Beenden**.
- **Aufzeichnung:** alle Temperaturen, Auslastungen, CPU-Leistung und Lüfter werden alle 5 Sekunden in
  `Dokumente\Toast Temperatur\Toast-Temperatur_JJJJ-MM-TT.csv` geschrieben (öffnet sich direkt in Excel).
  Ein-/ausschalten und Ordner öffnen über das Rechtsklick-Menü.
- **Mit Windows starten:** im Installer oder im Rechtsklick-Menü. Startet unsichtbar im Hintergrund.

Sensoren kommen aus [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor).

## Benutzen

1. Unter **Releases** die neueste `TempMonitor-Setup.exe` herunterladen und ausführen.
2. Der Installer legt das Programm in „Programme“ ab, erstellt einen Startmenü-Eintrag,
   auf Wunsch eine Desktop-Verknüpfung und Autostart – und eine Deinstallation unter
   „Einstellungen → Apps“.
3. Beim Start fragt Windows nach Administratorrechten (nötig für CPU- und Mainboard-Sensoren).
4. Fehlen CPU- oder Mainboard-Werte: den Treiber **PawnIO** von https://pawnio.eu installieren
   und das Programm neu starten.

Ohne Installation geht es auch: `TempMonitor.exe` aus dem Release direkt starten (portable).

Windows SmartScreen kann beim ersten Start warnen, weil die Dateien nicht signiert sind:
„Weitere Informationen“ → „Trotzdem ausführen“.

## Neue Version veröffentlichen

Der Workflow in `.github/workflows/release.yml` erledigt alles automatisch.
Du musst nur einen Versions-Tag pushen:

```bash
git add .
git commit -m "Was sich geändert hat"
git tag v1.1.0
git push && git push --tags
```

GitHub baut dann `TempMonitor-Setup.exe` (plus portable `TempMonitor.exe`) und erstellt das Release. Alle installierten Programme
bieten das Update beim nächsten Start an.

Die Versionsnummer kommt nur aus dem Tag – sie muss nirgends im Code geändert werden.

## Selbst bauen (optional)

Benötigt das [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet run
```

Lokal gebaute Versionen haben keine Update-Quelle; der Updater ist dort deaktiviert.

Oberfläche mit erfundener Hardware ansehen (steuert keine echten Lüfter):

```bash
dotnet run -p:Demo=true
```

### Tests

Prüft Notkühlung, Sensorausfall, Pumpen-Wächter, Kalibrierung, Smart-Automatik, OpenRGB- und LED-Verbindungen mit erfundener
Hardware. Echte Einstellungen werden dabei nicht angefasst.

```bash
dotnet run --project tests -c Release
```

## Lizenz

MIT – siehe [LICENSE](LICENSE). Verwendet [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- **Committers and reviewers:** [dasToast97](https://github.com/dasToast97)
- **Approvers:** [dasToast97](https://github.com/dasToast97)

Jedes Release wird automatisch aus diesem Repository von GitHub Actions gebaut und erst nach manueller Freigabe signiert.

## Datenschutz

Dieses Programm überträgt keine Informationen an andere Systeme, außer wenn der Nutzer oder die Person, die es installiert,
dies ausdrücklich anfordert. Einzige Netzwerkverbindung: die Suche nach Updates auf GitHub (Releases dieses Repositorys)
und – nur auf Wunsch im Installer – der Download des Treibers PawnIO sowie – nur auf Klick im Reiter RGB – der einmalige Download von OpenRGB (codeberg.org/OpenRGB). Messwerte, Einstellungen und Protokolle bleiben auf dem
eigenen PC (`%AppData%\TempMonitor`, `Dokumente\Toast Temperatur`).

*This program will not transfer any information to other networked systems unless specifically requested by the user or the
person installing or operating it.*
