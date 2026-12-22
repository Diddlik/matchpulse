# Wählbare Bildquelle für die BF6-Live-Erkennung

## Ziel und Ausgangslage

Spieler wählen, woher MatchPulse die Bilder für die HUD-Erkennung bezieht. Die bestehende Windows-Aufnahme bleibt der Standard. Zwei zusätzliche Modi decken unterschiedliche Installationen ab.

| Menüeintrag | Liefert das Spielbild über | Voraussetzung |
| --- | --- | --- |
| Windows-Bildschirmaufnahme | Den vorhandenen Windows-Capture-Pfad | Wie bisher |
| OBS Virtual Camera | Die virtuelle Kamera einer laufenden OBS-Instanz | OBS gibt die Spielquelle über die virtuelle Kamera aus |
| Spielaufnahme (ohne OBS Studio) | Einen mit MatchPulse ausgelieferten Game-Capture-Anbieter | Für BF6 geeigneter und eigenständig betreibbarer Anbieter |

Beim Vorfall vom 30. November 2026 lieferte die Monitoraufnahme den Desktop und der Fenstertest keine BF6-Frames. Später wurde am Spielfenster `WDA_EXCLUDEFROMCAPTURE` gemessen. Die OBS-Spielaufnahme aus demselben Abend enthält Gameplay. Damit ist die OBS-Spielquelle auf diesem Rechner belegt. Die Übertragung über eine virtuelle Kamera und die eigenständige Variante benötigen jeweils einen eigenen Praxistest. [Ursprünglicher Fehlerbericht](../live-capture-no-picture/findings.md)

## Auswahl und Wechsel

- **Tray → Bildquelle** bietet die drei Einträge als Gruppe mit genau einer markierten Auswahl. **Einstellungen → Erkennung → Bildquelle** verwendet dieselben Werte. Die Auswahl ist per Tastatur bedienbar und in den vorhandenen UI-Sprachen verfügbar.
- Im Tray gilt der Klick sofort, in den Einstellungen gilt **Speichern**. Beide Ansichten lesen denselben gespeicherten Wert. `Config.captureSource` erhält die JSON-Werte `windows`, `obsVirtualCamera` und `gameCapture`. Ein fehlender Wert ergibt `windows`. Einen unbekannten Wert meldet die bestehende Konfigurationsvalidierung mit Feldname und zulässigen Werten.
- Ein Wechsel bei laufendem BF6 wirkt ohne Neustart. Der Watcher beendet die alte Quelle, verwirft ausstehende Frames und öffnet ausschließlich die zuletzt gewählte Quelle. Bei pausiertem Watcher oder beendetem Spiel wird lediglich die Auswahl gespeichert.
- Der Status im Hauptfenster nennt die gewählte Quelle und ihren Zustand, etwa „OBS Virtual Camera · wartet auf Bild“. Eine ausgefallene Quelle bleibt ausgewählt – Ausnahme: Ist unter Einstellungen → Erkennung „Bei fehlendem Bild automatisch auf OBS Virtual Camera wechseln“ (`config.autoSwitchToObsCamera`, Standard aus) aktiv, liefert die Windows-Aufnahme und ist die OBS Virtual Camera installiert, wechselt MatchPulse nach zwei aufeinanderfolgenden Ausfällen ohne brauchbares Bild dazwischen (Monitoraufnahme und Fensteraufnahme, etwa 20–25 s; ein wieder geliefertes Bild beginnt die Zählung von neuem) selbst auf `obsVirtualCamera`, speichert die Auswahl und meldet sie kurz. Ohne diese Einstellung oder ohne installierte OBS Virtual Camera bleibt die Quelle `windows` und der vorhandene NoPicture-Hinweis erscheint. MatchPulse bietet die anderen verfügbaren Modi im Menü an. Ein noch nicht mitgelieferter Game-Capture-Anbieter erscheint deaktiviert mit Begründung.

## Gemeinsamer Vertrag für Bildquellen

Der `GameWatcher` steuert Quelle und Lebensdauer. Die Quellen liefern zeitgestempelte Frames im vom vorhandenen Detektor erwarteten BGR-Format und der tatsächlichen Bildgröße. Die konfigurierte Rate von 5 bis 10 Prüfungen pro Sekunde gilt für alle Quellen. Beim Lesen eines Videostreams wird das jüngste verfügbare Bild ausgewertet. Alte Frames dürfen sich während einer Verzögerung nicht aufstauen.

Vorschau, Kill-Bilder und Diagnose beziehen vollständige Bilder auf Anforderung aus derselben Quelle. Bei Quellverlust erhält der Detektor keine synthetischen Schwarzbilder oder wiederholten alten Frames. Ein Quellenwechsel oder eine Unterbrechung erzeugt für sich allein kein Spielereignis. Eine erkannte Runde behält Match-ID, Ereignisfolge und Kill-Zähler. Zeitlücken und ein Auflösungswechsel müssen bei der Fortsetzung berücksichtigt werden, insbesondere beim HUD-Timeout und bei einer noch ausstehenden Kill-Bestätigung.

Das Log enthält Quelle, Zustandswechsel, Auflösung des ersten gültigen Bilds und konkrete Fehlergründe. Gleiche Fehler werden zusammengefasst. Die vorhandene Schutzabfrage bleibt eine Beobachtung des BF6-Fensters. Ob die gewählte Quelle Bilder liefert, wird unabhängig davon gemessen. Der Replay-Modus liest weiterhin die angegebene Datei. Die OBS-Aktionsregeln sind für beide neuen Eingänge optional. [Architektur der Ereigniserkennung](../../docs/adr/0002-event-source-not-recorder.md)

## Variante A – OBS Virtual Camera

1. Der Spieler wählt in OBS am Zahnrad der virtuellen Kamera den Ausgabetyp **Quelle**, wählt seine BF6-Spielquelle und startet die virtuelle Kamera. Das vollständige HUD muss im Bild sein. OBS-WebSocket, Aufnahme und Streaming sind dafür optional. [OBS-Anleitung](https://obsproject.com/kb/virtual-camera-guide)
2. MatchPulse ermittelt das Windows-Videogerät anhand seiner Geräteidentität. Ein wechselnder Kameraindex darf nie dazu führen, dass eine physische Webcam geöffnet wird. Der Leser übernimmt das ausgehandelte Format, erhält das Seitenverhältnis und konvertiert die Frames für die Erkennung.
3. Fehlt das Gerät, zeigt die Oberfläche „OBS Virtual Camera nicht gefunden“. Bei belegtem Gerät oder ausbleibenden Frames zeigt sie den ermittelten Zustand und verweist auf die Kameraausgabe in OBS. Ein geliefertes Platzhalterbild kann ein gültiger Videoframe sein. Die Live-Vorschau ermöglicht die Sichtprüfung der gewählten OBS-Quelle.
4. Nach Kamera-Stopp und erneutem Start versucht der Watcher die Verbindung in begrenzter Frequenz erneut. Bei Pause, Spielende oder Quellenwechsel gibt er das Gerät frei. Ist die OBS-Verbindung (OBS-WebSocket) eingeschaltet, startet MatchPulse die virtuelle Kamera selbst, wenn sie aus ist, höchstens alle 10 Sekunden. MatchPulse stoppt sie nie; Ausgabetyp und Quelle bleiben die Einstellung des Nutzers in OBS.
5. Liefert die virtuelle Kamera über zehn Sekunden kein Bild, nur ein schwarzes oder nur ein unverändertes Bild, während BF6 im Vordergrund ist – auch nach zuvor brauchbaren Bildern –, steht oben links auf dem Spielmonitor, dass kein Bild erkannt wird und OBS neu gestartet werden soll. Der Hinweis nimmt keinen Fokus, lässt Klicks durch und bleibt bei wiederholten Versuchen sichtbar, bis ein Bild zurückkommt; bei Quellenwechsel, Pause, Spielende oder Beenden verschwindet er.

## Variante B – Spielaufnahme ohne OBS Studio

**Abnahmekriterium für „ohne OBS Studio“:** Auf einem Windows-System ohne installierte OBS-Anwendung, virtuellen Kameratreiber und OBS-WebSocket muss MatchPulse BF6 als einzige Zielanwendung auswählen und aktuelle Spielbilder an den Detektor liefern. Das Starten einer versteckten OBS-Instanz erfüllt dieses Kriterium nicht.

**Machbarkeit vor der Integration.** OBS dokumentiert Game Capture als eigene Spielquelle. Der erfolgreiche Test mit OBS belegt nur diese konkrete Kombination. Für einen eigenständigen Anbieter sind drei Fragen offen: Unterstützt er den Betrieb im Produkt eines Dritten? Welche Komponenten und Weitergabebedingungen gehören zur Distribution? Gibt es einen vom Anbieter beziehungsweise Spielehersteller unterstützten Betriebsweg für BF6 mit aktivem Anti-Cheat? Die bisherige Architekturentscheidung sieht ausschließlich dokumentierte Windows-Aufnahme ohne Zugriff auf den Spielprozess vor. Eine abweichende Anbieterintegration braucht eine explizite neue Architekturentscheidung. [OBS Game Capture](https://obsproject.com/kb/game-capture-source) · [Bestehende Architekturentscheidung](../../docs/adr/0001-screen-capture-instead-of-overwolf.md)

**Integrationsumfang.** Der gewählte Anbieter muss BF6 als Ziel identifizieren, Bilder und Größenänderungen melden, einen Abbruch zulassen und Ressourcen beim Spielende freigeben. MatchPulse kapselt diese Funktionen hinter demselben Frame-Vertrag wie die virtuelle Kamera. Installation und Update umfassen die tatsächlich benötigten Komponenten in einer gemeinsam getesteten Version. Fehlt eine Komponente oder verweigert der Anbieter die Aufnahme, zeigt MatchPulse den Grund. Der Modus setzt keine Änderung der BF6-Schutz- oder Anti-Cheat-Einstellungen voraus.

**Freigabeentscheidung.** Erst ein erfolgreicher BF6-Praxistest ohne OBS Studio macht diesen Menüpunkt auswählbar. Lässt sich kein unterstützter Anbieter nachweisen, bleibt diese Variante als offen gekennzeichnet. Die virtuelle Kamera kann unabhängig davon ausgeliefert werden.

## Umsetzung und Abnahme

| Schritt | Nachweis |
| --- | --- |
| 1. Auswahl und gemeinsamer Frame-Vertrag | Alte Konfiguration startet mit Windows-Aufnahme. Tray, Einstellungen und gespeicherter Wert stimmen nach Wechsel und Neustart überein. Schnell aufeinanderfolgende Wechsel hinterlassen genau eine aktive Quelle. |
| 2. Virtuelle Kamera | Einen vorhandenen BF6-Testclip in OBS als Quelle ausgeben. Bei 5 und 10 Prüfungen/s erkannte Ereignisse mit dem Replay desselben Clips vergleichen. Für kurzen Kill-Hinweis, Matchende, Bildgröße und Vorschau die Ergebnisse festhalten. Mit aktiver BF6-Spielquelle auf dem Zielrechner wiederholen. |
| 3. Unterbrechungen | Kamera stoppen, wieder starten, Auflösung wechseln und während einer erkannten Runde die Quelle wechseln. Keine alten Vorschauframes, doppelten Kills oder allein durch die Unterbrechung ausgelösten Matchgrenzen. Pause und Spielende geben die Quelle frei. |
| 4. Eigenständige Spielaufnahme | Auf sauberem Windows mit laufendem BF6 und aktivem Anti-Cheat Menüauswahl, erstes Bild, fortlaufende HUD-Änderungen und erneuten Spielstart prüfen. Ein Lauf mit gemessenem `0x11` ist für die Aussage erforderlich, dass dieser Modus den ursprünglichen Fehlerfall abdeckt. Bis dahin den Nachweis als offen führen. |
| 5. Vergleich auf Zielhardware | Für zehn Minuten pro verfügbarer Quelle bei 2560×1440 und zehn Prüfungen/s Bildalter, tatsächlich erreichte Prüfrate, Bildlücken und CPU-/GPU-Last protokollieren. Mit denselben HUD-Sequenzen prüfen, ob kurze Ereignisse verloren gehen. |
