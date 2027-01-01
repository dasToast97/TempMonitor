## Neu in 3.0.0

Komplett überarbeitet. Alle Funktionen, Einstellungen, Gruppen und gelernten Werte bleiben erhalten.

**Neue Oberfläche**
- Leiste links mit allen Seiten, **Lüfterprofil mit einem Klick** und einer Schutz-Anzeige, die sofort sagt, ob alles in Ordnung ist. Strg+1 bis 5 wechselt die Seite.
- Lange Seiten sind in Unterreiter aufgeteilt (z. B. Lüfter → Ziele, Lautlos, Kalibrierung, Sicherheit).
- Kacheln zeigen auf einer Leiste, wie weit ein Wert vom Bereich „warm“ und „heiß“ entfernt ist.

**Lüfter: Sicherheit zuerst**
- **Messen und Regeln laufen getrennt von der Oberfläche.** Ein hängendes Laufwerk, ein hängender Grafiktreiber oder ein Fehler im Fenster hält die Lüfter nicht mehr auf.
- **Sensor weg oder eingefroren:** Die Lüfter laufen vorsorglich schneller statt langsamer.
- **Notkühlung** gilt für alle Mainboard-Lüfter und Pumpen, egal was angehakt ist. Sie endet erst, wenn es 10 Sekunden lang 5 °C kühler ist. In den letzten 8 °C davor steigt die Leistung schon gleichmäßig.
- **Absturz-Wächter:** Stürzt Toast Temperatur ab oder hängt es, startet ein kleiner zweiter Prozess es neu, und die Mainboard-Lüfter gehen sofort auf sichere Leistung (mindestens 60 %, Pumpen 100 %). Abschaltbar unter Lüfter → Sicherheit.
- Ein Lüfter, der nicht reagiert, wird nach 1, 5, 15 und dann alle 30 Minuten erneut versucht, statt bis zum Neustart auszufallen.
- Wirft ein einzelner Treiber beim Start einen Fehler, fehlt nur dieses Bauteil statt aller Sensoren und Lüfter.
- Kalibrieren und Erkennen brechen ab, sobald es beim Anhalten zu warm wird.

**LED-Geräte fallen nicht mehr aus**
- Jedes Gerät hat seinen eigenen Takt: Ein langsames oder hängendes hält die anderen nicht mehr auf.
- Nach einem USB-Aussetzer verbindet sich ein Gerät selbst neu. Unter RGB → Geräte steht bei jedem, ob es verbunden ist.
- **OpenRGB:** Langsame Geräte und Geräte, die erst nach dem Start dazukommen, gingen bisher verloren. Jetzt werden sie erneut abgefragt. Fehlt ein bekanntes Gerät, wird OpenRGB einmal neu gestartet; stürzt OpenRGB ab, startet es wieder.
- Mehrere gleiche Geräte (z. B. RAM-Riegel) werden auseinandergehalten.

## Neu in 2.26.0

**Vorrang beim Kühlen: Hauptkühler zuerst, Gehäuse-Lüfter helfen**
Gilt für „Energiesparend“, „Ausgewogen“ und „Leistung“. Notkühlung und Mainboard-Grenze bleiben unverändert.
- **CPU:** Der Radiator-Lüfter kühlt zuerst. Gehäuse-Lüfter helfen erst mit, wenn der Radiator **65 %** erreicht (einstellbar unter „Gehäuse-Lüfter helfen ab“), und steigen dann langsam ein (höchstens 1,5 % pro Sekunde, gleichmäßig mit dem Radiator bis 100 %).
- **Grafikkarte:** Der Grafikkarten-Lüfter kühlt zuerst. Gehäuse-Lüfter helfen ebenso erst ab 65 % mit.
- **Pumpe:** Hält dauerhaft ihre Drehzahl („Pumpe mindestens“) und dreht nur im Notfall mit hoch, ab 90 % des Radiators.
- **Wasserkühlung ist träge:** Bei der CPU wird die Temperatur ruhiger ausgewertet. Kurze Spitzen (z. B. 59 → 63 °C für eine Minute) treiben Radiator und Gehäuse-Lüfter nicht mehr sofort hoch.
- Auf jeder Lüfter-Karte: **„Vorrang“** – automatisch, Hauptkühler oder Helfer. Automatisch erkennt den Radiator am Namen (Radiator, AIO, CPU) oder an der gemessenen Wirkung auf die CPU.
- Die Lüfter-Karte zeigt, ob ein Helfer gerade wartet oder mithilft.

**Aufzeichnung**
- Kam im Lauf des Tages ein Sensor dazu, rutschten die Werte in der CSV in die falsche Spalte. Jetzt wird dann eine neue Kopfzeile geschrieben, und der Verlauf liest auch die älteren Dateien richtig ein.

## Neu in 2.25.3

- **„Eigene Kurve“ wieder wie vor 2.25.2:** Gehäuse- und Radiator-Lüfter mit Quelle „GPU“ beachten den GPU-Hot-Spot wieder auf ihrer Kurve.
- Beibehalten: Fahren Lüfter wegen Notkühlung oder Mainboard-Grenze hoch, steht der Grund im Fehler-Logbuch und auf der Lüfter-Karte. Das Diagnose-Paket enthält die Temperatur-Aufzeichnungen von heute und gestern.

## Neu in 2.25.2

**Lüfter drehen nicht mehr unnötig voll auf**
- Bei „Eigene Kurve“ haben Gehäuse- und Radiator-Lüfter mit Quelle „GPU“ auch den **GPU-Hot-Spot** auf ihre Kurve gelegt. Der Hot Spot liegt 15–30 °C über der GPU-Temperatur – die Kurve lief dadurch beim Spielen schnell auf 80–100 %. Jetzt bestimmt bei diesen Lüftern die GPU-Temperatur die Kurve; der Hot Spot zählt nur noch für die Notkühlung (ab der eingestellten Grenze, Standard 105 °C). Der Grafikkarten-Lüfter selbst regelt weiter nach dem Hot Spot.
- **Nachvollziehbar:** Fahren Lüfter wegen Notkühlung oder Mainboard-Grenze hoch, steht jetzt im Fehler-Logbuch, warum und bei welchen Temperaturen. Die Lüfter-Karte zeigt den Grund direkt an (z. B. „Notkühlung – Grafikkarte 86 °C ≥ 85 °C“).
- Das **Diagnose-Paket** enthält jetzt auch die Temperatur-Aufzeichnungen von heute und gestern.
