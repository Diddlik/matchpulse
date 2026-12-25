# MatchPulse UI – HTML/JS-Vorlage

Die Oberfläche von MatchPulse als statische Web-Seite. Sie ist für **WebView2** in der WinForms-App gedacht und läuft auch ohne App: `index.html` im Browser öffnen, dann antwortet ein Mock mit Demo-Daten (`?page=live` usw. öffnet direkt eine Seite).

Kein Framework, kein Build-Schritt, keine Netzwerkzugriffe.

## Dateien

| Datei | Inhalt | Ändern, wenn … |
|---|---|---|
| `index.html` | Gerüst: Seitenleiste, Inhaltsbereich, Skripte | sich das Grundlayout ändert |
| `css/tokens.css` | Farben (dunkel/hell), Schriften, Radien, Abstände | das Aussehen angepasst wird |
| `css/app.css` | Bausteine (Karten, Knöpfe, Listen, Formulare), nutzt nur Tokens | neue Bausteine nötig sind |
| `js/i18n.js` | Alle Texte, Deutsch und Englisch, gleiche Schlüssel | Texte oder Sprachen dazukommen |
| `js/mock-data.js` | Demo-Daten im Format der Nachricht `snapshot` | – (in der App entfernen) |
| `js/bridge.js` | Verbindung zum Host über `chrome.webview`, sonst Mock | sich das Nachrichtenformat ändert |
| `js/app.js` | Zustand, Seiten, Aktionen | Funktionen dazukommen |

Seiten: Übersicht, Ereignisse, Live-Monitor, Ziele, Plugins (OBS-Steuerung, MQTT, Home Assistant, WLED, Philips Hue, Sound, Stream-Overlay, Match-Notiz), Einstellungen, Diagnose, Protokoll.

Die Plugin-Seite zeigt OBS in drei Tabs: *Verbindung* (Host, Port, Passwort, Test) sowie *REDSEC* und *Multiplayer* (Aufnahme pro Spiel, Nachlaufzeit nach Sieg, Outcomes-Matrix mit Aktionsauswahl je Medium, Behalten/Löschen-Wahl für abgebrochene Matches, ⚙-Popover je Zeile für das Tastenkürzel und einklappbarer Bereich *Replays & Highlights* mit Replay-Triggern, Highlight-Video und „Replays nach erfolgreichem Export löschen“). Unter den Tabs steht die globale Option „Direkt löschen, ohne Papierkorb“; Tabs mit Problemen tragen einen Warmpunkt. Bilder kommen von `https://matchpulse.local/diagnostics/…` und `https://matchpulse.local/kills/…` (Ordner `%APPDATA%\MatchPulse`).

## Einbinden in WinForms (WebView2)

```csharp
// NuGet: Microsoft.Web.WebView2
await webView.EnsureCoreWebView2Async();
var core = webView.CoreWebView2;

// UI-Ordner und Bilder (Diagnose, Kill-Highlights) als virtuelle Hosts
core.SetVirtualHostNameToFolderMapping("app.matchpulse", uiFolder, CoreWebView2HostResourceAccessKind.DenyCors);
core.SetVirtualHostNameToFolderMapping("matchpulse.local", imagesFolder, CoreWebView2HostResourceAccessKind.DenyCors);

core.WebMessageReceived += (s, e) =>
{
    var msg = JsonDocument.Parse(e.WebMessageAsJson).RootElement;
    switch (msg.GetProperty("type").GetString())
    {
        case "ready":          Post("snapshot", BuildSnapshot()); break;
        case "saveSettings":   /* msg.payload → Settings */ break;
        case "saveSinks":      /* msg.payload → Liste der Ziele */ break;
        case "sendTestEvent":  /* msg.payload.sinkIds */ break;
        case "savePlugin":     /* msg.payload → Plugin */ break;
        case "testPlugin":     /* msg.payload.id */ break;
        case "setLiveMonitor": /* msg.payload.enabled */ break;
        // openLiveWindow, openDiagnosticsFolder, clearDiagnostics
    }
};

void Post(string type, object payload) =>
    core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type, payload }, jsonCamelCase));

webView.Source = new Uri("https://app.matchpulse/index.html");
```

Für die App `js/mock-data.js` aus `index.html` entfernen (er wird in WebView2 ohnehin nicht benutzt). Die CSP in `index.html` erlaubt Bilder von `https://matchpulse.local`. Passe sie an, wenn du einen anderen Hostnamen nimmst.

Das Design folgt `prefers-color-scheme`, also dem Windows-Design, solange die Einstellung „Wie Windows“ gewählt ist.

## Nachrichten

Jede Nachricht ist `{ "type": "…", "payload": … }`. Zeiten sind ISO 8601 mit Offset.

### Host → UI

| type | payload | Wann |
|---|---|---|
| `snapshot` | ganzer Zustand, siehe unten | Antwort auf `ready` |
| `state` | `{ appState, match }` | Zustandswechsel (Spiel startet, Match beginnt/endet) |
| `gameEvent` | Game Event, genau wie an die Ziele | bei jedem Ereignis |
| `killHighlight` | `{ matchId, sequence, capturedAt, imageUrl }` | nach einem Kill, wenn der Live-Monitor an ist |
| `livePreview` | `{ capturedAt, imageUrl }` (JPEG-Data-URL) | etwa jede Sekunde, solange `askLivePreview` kommt |
| `sinks` | Liste der Ziele | nach jedem Senden (Erfolg/Fehler) |
| `pluginStatus` | `{ id, status }` | Verbindungsänderung eines Plugins |
| `testResult` | `{ id, ruleId?, device?, kind: "rule" \| "steady", ok, error }` | Ergebnis eines Regel- oder Dauerlicht-Tests (`testRule` / `testSteady`) |
| `plugin` | ein Plugin wie gespeichert; bei WLED und Hue zusätzlich `error` (Text) | OBS: nach jedem `savePlugin`; WLED und Hue: nur wenn das Speichern abgelehnt wurde |
| `wledConnection` | `{ devices: { <id>: { connection, protocol, lastContactAt, ledCount, maxSegments, presets?, testProtocol? } } }` | Live-Verbindungsdaten von WLED ohne Toast und ohne Neuaufbau (`connection`: `connecting`, `websocket`, `http`, `reconnecting`, `disconnected` oder `null`; `protocol`: `websocket`, `http` oder `null`; `ledCount`/`maxSegments`: gemeldete LED- und Segment-Limits oder `null`; `presets` nur bei Änderung; `testProtocol` nach Test und als `null` beim Zurücksetzen nach Adresswechsel: Der Host setzt es nur bei einer tatsächlich anderen Adresse zurück, nicht bei einer anderen Schreibweise wie `http://wled.local/` statt `wled.local`; die UI löscht den Wert nicht selbst) |
| `settings` | Einstellungen | wenn sie sich außerhalb der UI ändern |
| `diagnostics` | Liste der Fälle | neuer Fall, Ordner geleert |
| `hostProblems` | `["capture_failed", "no_picture", "mpo_on", "mpo_restart", "config_invalid"]` | wenn sich Probleme ändern |
| `log` | Liste von Log-Zeilen | neue Zeilen |
| `navigate` | `{ page }` | z. B. Klick auf Windows-Benachrichtigung → `"sinks"` |
| `ffmpeg` | `{ found, winget, installing, error }` (`installing`: winget läuft; `error`: Text oder `null`) | Highlight-Video eingeschaltet, `checkFfmpeg`, `installFfmpeg` gestartet und fertig, `openFfmpegDownload` fehlgeschlagen |

### UI → Host

| type | payload |
|---|---|
| `ready` | – |
| `saveSettings` | Einstellungen |
| `saveSinks` | Liste der Ziele (gilt sofort) |
| `sendTestEvent` | `{ sinkIds: [...] }` |
| `savePlugin` | ein Plugin (gilt sofort) |
| `testPlugin` | `{ id }` (WLED und Hue: `{ id, device }`; WLED prüft zusätzlich WebSocket und sendet `testProtocol` über `wledConnection`) |
| `testRule` | `{ id, ruleId }`: führt eine WLED-, Hue- oder Sound-Regel sofort aus und meldet das Ergebnis per `testResult` |
| `testSteady` | `{ id, device, health, plates, dead }`: zeigt den gewählten Dauerlicht-Zustand 3 s lang auf WLED oder Hue an und stellt die Lichter danach wieder her; Ergebnis per `testResult` |
| `pairHue` | `{ device }`: koppelt die Hue Bridge, deren Knopf gerade gedrückt wurde |
| `setLiveMonitor` | `{ enabled }` |
| `matchNotePreview` | – (zeigt die Match-Notiz als verschiebbare Vorschau auf dem gewählten Monitor) |
| `matchNoteDone` | – (speichert die Position der Vorschau und schließt sie) |
| `askLivePreview` | – (jede Sekunde, solange das Live-Bild offen ist; ohne sie endet `livePreview` nach 3 s) |
| `openLiveWindow`, `openDiagnosticsFolder`, `clearDiagnostics`, `disableMpo` | – |
| `checkFfmpeg` | – (Plugin-Seite geöffnet, Highlight-Video an; Antwort `ffmpeg`) |
| `installFfmpeg` | – (`winget install Gyan.FFmpeg` in sichtbarer Konsole; davor und danach `ffmpeg`; ignoriert, solange winget läuft) |
| `openFfmpegDownload` | – (öffnet https://ffmpeg.org/download.html im Browser) |

### snapshot

```jsonc
{
  "appState": "off | game | match",
  "match": { "matchId": "91fdb6ce…", "startedAt": "2026-11-23T20:15:02+01:00" },   // oder null
  "hostProblems": [],
  "events": [ { "type": "kill", "matchId": "…", "sequence": 2, "occurredAt": "…", "data": {} } ],
  "sinks": [ { "id": "s1", "kind": "webhook | script", "target": "…",
               "lastSuccessAt": "…|null", "lastFailureAt": "…|null",
               "lastError": { "code": "timeout | script_timeout | …", "message": "…" } } ],
  "plugins": [
    { "id": "obs", "enabled": true, "status": "connected | disconnected | error",
      "config": { "host": "localhost", "port": 4455, "password": "…",
                  "recording": { "enabled": true, "games": "both" }, "replays": { … }, "highlight": { … },
                  "outcomes": [ { "condition": "victory | kills | full_match | defeat | otherwise | no_end", "priority": 1, "game": "redsec | multiplayer | both",
                                  "recording": { "action": "keep | move | delete", "folder": "" }, "replays": { … }, "highlight": { … }, "shortcut": "" } ],
                  "modeOutcomes": [ { "game": "redsec | multiplayer", "condition": "victory | kills | otherwise | no_end",
                                      "recording": { "action": "keep | move | delete", "folder": "" }, "replays": { … }, "highlight": { … }, "shortcut": "" } ],
                  "killThreshold": 5, "killThresholdRedsec": 5, "killThresholdMultiplayer": 5,
                  "replayTriggers": [ { "id": "t1", "event": "kill", "delaySeconds": 0, "fileName": "" } ], "deleteReplaysAfterExport": false,
                  "deleteReplaysAfterExportRedsec": false, "deleteReplaysAfterExportMultiplayer": false,
                  "deletePermanently": false,
                  "recordMatches": true, "victory": { "handler": "matchpulse", "fileAction": "keep", … }, … },   // Legacy-Schlüssel, aus dem neuen Schema
      "rules": [],
      "legacyRules": [ { "id": "t1", "event": "kill", "action": "save_replay", "param": "" } ] },   // Kombinierte Liste für den bestehenden Regeleditor
    // savePlugin "obs" akzeptiert beide Schemata. Die bestehende Weboberfläche sendet editLegacyObs: true und
    // legacyBase: { config, rules } (das Plugin vor der Änderung). Übernommen wird nur, was sich gegenüber legacyBase geändert hat.
    // Der Payload ist ein Patch: Fehlende Schlüssel behalten den gespeicherten Wert (z. B. { id: "obs", config: { host: "obs-pc" } }).
    // outcomes werden über condition zusammengeführt; action und folder je Medium einzeln (eine neue action behält den Ordner).
    // Nennt ein Payload eine condition doppelt, wird er abgelehnt ("there is more than one OBS outcome '…'").
    // Genauso abgelehnt: unbekannte condition/action, doppelte Priorität, ein fehlendes Pflicht-Outcome otherwise oder no_end,
    // und ein Outcome mit shortcut, das die Aufnahme nicht auf keep lässt ("the recording must be kept, not set to …").
    // Legacy-Schlüssel (recordMatches, recordGames, highlightReel, deleteReplays) ändern nur ihren Teil (recordMatches behält recording.games).
    // Ein Legacy-Outcome ist ebenfalls ein Patch: { config: { otherwise: { folder: "Neu" } } } ändert nur den Ordner, fileAction bleibt.
    // Ein neues Outcome ohne priority (z. B. victory aus der Outcome-Zeile) bekommt eine freie Priorität vor otherwise/no_end.
    // Die Checkbox sendet nur den Schlüssel für ihren Modus, z. B. config: { deleteReplaysAfterExportRedsec: true }.
    // Nach erfolgreichem Highlight-Export hat diese Einstellung Vorrang vor der Replay-Aktion der Regelmatrix.
    // deletePermanently (globale Checkbox unter den OBS-Tabs, Standard false) löscht jede vom OBS-Plugin gelöschte Datei
    // direkt (Aufnahmen, Replays nach dem Export) ohne Papierkorb, in beiden Spielmodi. Ein Payload ohne den Schlüssel
    // behält den gespeicherten Wert; ein editLegacyObs-Payload überschreibt ihn nicht.
    // Ein Matrix-Patch enthält nur das geänderte Medium:
    // { id: "obs", config: { modeOutcomes: [ { game: "redsec", condition: "otherwise", recording: { action: "move", folder: "Other" } } ] } }.
    // modeOutcomes werden anhand von game und condition zusammengeführt. Victory gibt es nur in REDSEC.
    // killThresholdRedsec/killThresholdMultiplayer (immer feste Werte 1–99) fehlen in einem Payload, wenn sie nicht geändert wurden.
    // Nach dem Speichern sendet der Host "plugin" (das OBS-Plugin wie gespeichert), und die Oberfläche ersetzt damit ihre Kopie.
    { "id": "audio", "enabled": false, "status": "ready",
      "config": { "apps": [ { "name": "Spotify.exe", "volume": 20 } ], "restoreOnExit": true },
      "rules": [ { "id": "r4", "event": "match_started", "action": "duck", "param": "" } ] }
  ],
  "settings": { "gameLanguage": "de", "uiLanguage": "de", "theme": "system | light | dark",
                "killMarkerColor": "#FF3030", "checksPerSecond": 10, "matchEndWithoutHudSeconds": 120,
                "diagnosticMode": true, "notifyOnProblems": true, "liveMonitor": false,
                "captureSource": "windows | obsVirtualCamera", "autoSwitchToObsCamera": false },
  "highlights": [ { "matchId": "…", "sequence": 2, "capturedAt": "…", "imageUrl": "https://matchpulse.local/kills/….png" } ],
  "diagnostics": [ { "id": "d1", "capturedAt": "…", "kind": "skull_without_marker | marker_without_skull", "imageUrl": "…|null" } ],
  "log": [ { "at": "…", "level": "INFO | EVENT | WARN | ERROR", "message": "…" } ]
}
```

Match-Notiz (`id: "matchnote"`, nach dem Stream-Overlay): `config: { monitor: "auto" | Gerätename, width: 200–600, fontSize: 10–32, opacity: 0.3–1 }`, dazu `monitors: [ { id, number, width, height, primary } ]` (die angeschlossenen Monitore). `savePlugin` ändert die Position nicht; die setzt nur `matchNoteDone`.

WLED-Geräte (`id: "wled"`, Liste `devices`) und Hue-Bridges (`id: "hue"`, Liste `devices`) tragen neben den Regeln ein
`steady`:
`{ "mode": "off | spectrum | health | sectors", "behavior": "continuous | brief", "displaySeconds": 3, "flashOnChange": false, "flashEffect": "blink | strobe", "flashSeconds": 1, "spectrum": [9 Farben], "health": [3 Farben], "plateColor": "#A020F0", "deadColor": "#FFFFFF", "deadBrightness": 40, "sectors": [] }`.
`off` (Standard, auch was eine Config ohne `steady` hat) zeigt nichts. `spectrum` wählt die Farbe nach Gesundheit und
Panzerplatten (`spectrum` in der Reihenfolge full/0 Platten, full/1, full/2, middle/0, …, critical/2), `health` nur nach
der Gesundheit (`health` in der Reihenfolge full, middle, critical) und `sectors` zeigt Gesundheit und Platten auf
eigenen Bereichen (siehe unten). Ein anderer `mode` ändert die übrigen Felder nicht. Alle Farben sind `#RRGGBB`, `deadBrightness` liegt zwischen 1 und 255. Das Dauerlicht
gilt ab `match_started` eines REDSEC-Matches bis zu seinem Ende; die Regeln blenden darüber weiter und holen die Farbe
danach zurück. Fehlende Felder behalten diese Standardwerte.

Im Modus `sectors` liegt die Anzeige auf `sectors`: `[ { "id": "health", "role": "health | plate1 | plate2", "from": 1, "to": 30, "lights": ["1"] } ]`.
Die Rolle sagt, was der Bereich zeigt (`health` die Farbe der Gesundheit, `plate1` ab einer Platte und `plate2` ab zwei
Platten die `plateColor`, bei Tod überall die `deadColor`); unbekannt oder nicht erreicht ist der Bereich dunkel. Auf WLED
ist `from`/`to` der LED-Bereich (1-basiert, beide eingeschlossen, ohne Überlappung), auf Hue sind `lights` die
Lampen-Ids (je Lampe höchstens ein Bereich, mindestens eine Lampe pro Bereich). Der Modus braucht mindestens einen
Bereich. Regeln tragen ein `target`: die Id eines Bereichs, auf dem der Flash im Modus `sectors` läuft; leer lässt ihn
auf dem ganzen Gerät bzw. im Raum der Regel laufen. Nach dem Match hat WLED seine ursprünglichen Segmente wieder
(Grenzen, Farben, Effekte), Hue seine ursprünglichen Lampenzustände.

Eine Hue-Bridge trägt zusätzlich `steadyGroup`: die Nummer des Raums oder der Zone, in der das Dauerlicht gezeigt wird,
`"0"` (Standard) für alle Lampen; im Modus `sectors` wird sie nicht verwendet. Die Nummer steht in der `rooms`-Liste der
Bridge. Der App-Key einer Bridge wird dem Fenster nie gesendet (`paired` zeigt nur, ob eine Bridge gekoppelt ist) und
bleibt beim Speichern erhalten, solange die Adresse gleich bleibt. Der Zustand einer Bridge enthält neben `rooms` und
`scenes` auch `lights` (Id und Name jeder Lampe); alle drei Listen kommen mit dem Test-Knopf.

`savePlugin` für WLED und Hue enthält immer das ganze Plugin mit allen `devices`. Lehnt der Host es ab (z. B. überlappende
Bereiche oder ein `target` ohne Bereich), bleibt `config.json` unverändert, und er sendet `plugin` mit dem gespeicherten
Stand (`devices` samt Status und Listen) und dem Grund in `error` (Englisch). Die Oberfläche übernimmt `devices`, zeigt den
Fehler und behält das abgelehnte Dauerlicht als Entwurf. Sie prüft die Bereiche vorher selbst (`sectorErrors` in `app.js`,
dieselben Regeln wie `Config.SectorProblem`) und sendet einen unfertigen Entwurf nicht. Wird ein Bereich entfernt, leert sie
im selben `savePlugin` jedes `target`, das auf ihn zeigt.

WLED (`id: "wled"`): Jedes Gerät in `devices` trägt zusätzlich die Laufzeitfelder `connection` (`connecting | websocket | http | reconnecting | disconnected | null`), `protocol` (`websocket | http | null`), `lastContactAt` (ISO-8601 oder `null`), `ledCount` (Zahl oder `null`), `maxSegments` (Zahl oder `null`), `testProtocol` (`websocket | http | null`) und `presets` (`{ "<nr>": "<name>" }` oder `null`). Diese Felder werden beim Speichern nicht in die Konfiguration übernommen.

Plugin-Aktionen: OBS `start_recording`, `stop_recording`, `save_replay`, `switch_scene` (`param` = Name der Szene). Audio `duck` (senkt die Programme auf ihre `volume` in Prozent), `restore`.

`imageUrl: null` zeigt einen Platzhalter. Das ist nützlich, solange die Bildaufnahme noch fehlt.

## Erweitern

- **Text:** Schlüssel in `de` und `en` von `js/i18n.js` ergänzen, im Code `t('schlüssel')`.
- **Seite:** Funktion `pageXyz()` in `app.js`, in `PAGES` und `NAV` eintragen, Icon-Pfad in `ICONS`, Text `nav_xyz`.
- **Plugin:** Eintrag im `snapshot`, Texte `pl_<id>`, `pl_<id>_d`, Icon `ICONS.<id>`, Aktionsliste in `pagePlugins()` und eigener Konfigurationsblock.
- **Ereignis:** neue Art in `MP_EVENTS` in `js/app.js` (daraus bildet sich die Regelliste `RULE_EVENTS`), in `ObsSettings.Events` und – wenn sie ein eigenes Topic bekommt – in `HomeAssistant.Triggers`; Texte `ev_<art>` in `i18n.js`.
- **Aktion:** Element bekommt `data-act="name"`, Funktion in `ACT`. Feldänderungen über `data-change` (`CHG`), Tippen ohne Neuaufbau über `data-input` (`INP`).
