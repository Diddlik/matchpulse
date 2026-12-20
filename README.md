<p align="center">
  <img src="docs/images/icon.png" width="96" height="96" alt="MatchPulse icon">
</p>

<h1 align="center">MatchPulse</h1>

<p align="center">
  <b>Turns your Battlefield 6 matches into events — kills, knockdowns, deaths, match start and end — and hands them to OBS, MQTT, webhooks and scripts.</b>
</p>

<p align="center">
  <a href="https://github.com/Diddlik/matchpulse/releases/latest"><img src="https://img.shields.io/github/v/release/Diddlik/matchpulse?label=download&color=2ea043" alt="Latest release"></a>
  <a href="https://github.com/Diddlik/matchpulse/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/Diddlik/matchpulse/build.yml?branch=main&label=build" alt="Build"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078d4" alt="Windows 10 and 11">
  <a href="LICENSE"><img src="https://img.shields.io/github/license/Diddlik/matchpulse?color=8957e5" alt="MIT licence"></a>
</p>

<p align="center">
  <img src="docs/images/screen-status.png" width="900" alt="MatchPulse overview: match running, kills this round, latest events, targets and problems">
</p>

MatchPulse runs quietly in the tray while you play. It watches the game on screen, recognises what happens and sends each moment as a small JSON event. Your recording software saves a clip of every kill, your overlay counts your kills, your script logs your matches — without you pressing a key.

- **Kills** in every mode, also under a Jammer, without counting kills your Squad finishes
- **Knockdowns** and **your death** in REDSEC
- **Matches** in REDSEC and multiplayer rounds (Conquest, Team Deathmatch, Escalation, Annihilation): start, victory, defeat
- **OBS plugin**: start and stop recording, save the replay buffer, chapter markers, scenes, texts, overlays, streaming
- **Match recording**: record every match and, at its end, an Outcome — victory, kills, full match, defeat, otherwise or no end — for REDSEC, multiplayer or both, in your own priority — keeps, moves or deletes each medium (recording, replays, highlight video), or hands the recording to OBS with a shortcut
- **Highlight video** of every match, cut from the saved replays, and a **stream overlay** (match timer, kill counter, kill animation) as an OBS browser source
- **MQTT** and **Home Assistant** (auto-discovered device with sensors and triggers), Node-RED and other automation tools
- **WLED** and **Philips Hue lights** that flash on a kill, and **sounds** for every event
- **Webhooks and scripts** for anything else
- **Live monitor**: a picture of every kill, also in a window of its own for a second screen
- **Auto-update**, German and English, light and dark

## How it works

<p align="center">
  <img src="docs/images/how-it-works.svg" width="100%" alt="1 You play Battlefield 6. 2 MatchPulse captures small areas of the screen 5 to 10 times per second and recognises cues: the kill marker, the skull in the score popup, the match HUD, the victory or defeat emblem and the spectate label. 3 It creates a game event as JSON: match_started, kill, knockdown, death or match_ended. 4 Webhooks, scripts, the OBS plugin and the MatchPulse window react to it.">
</p>

MatchPulse does not touch the game. It only copies small areas of the screen, the way recording software does, and compares them with images of the game's HUD symbols (template matching with OpenCV). It works at any 16:9 resolution and needs no API, no log files and no overlay inside the game.

### Telling your kills apart

<p align="center">
  <img src="docs/images/kill-rule.svg" width="100%" alt="Your kill: the red X around the crosshair, then within 1.5 seconds the skull in the score popup, gives a kill event. Your knockdown: the X, then the skull with an arrow, gives a knockdown and a kill event. Squad finished it: the skull without your X gives no event.">
</p>

The hit marker X appears on every hit that downs or kills, and the game shows the kill skull also when your Squad finishes an opponent you knocked down. Only your X followed by the skull counts as your kill. The X colour can be changed in the game, so you set the same colour in MatchPulse.

## Screenshots

| Events with their JSON | Targets: webhooks and scripts |
|---|---|
| <img src="docs/images/screen-events.png" alt="Events page: list of kills and match events with the selected event's JSON"> | <img src="docs/images/screen-sinks.png" alt="Targets page: webhooks and scripts with their last success, last failure and a test button"> |
| **OBS plugin rules** | **Settings** |
| <img src="docs/images/screen-plugins.png" alt="Plugins page: OBS control in tabs (Connection, Recording & Media, Rules) with rules such as kill → save replay buffer"> | <img src="docs/images/screen-setup.png" alt="Settings page: game language, interface language, theme and kill marker colour with preview"> |

## Install

1. Download **`MatchPulse-Setup-<version>.exe`** from the [latest release](https://github.com/Diddlik/matchpulse/releases/latest) and run it. No admin rights needed.
   The installer is not signed yet, so Windows SmartScreen may say *unknown publisher*: choose **More info → Run anyway**.
2. MatchPulse starts in the tray. Double-click the icon to open it.
3. In **Settings**, set the **kill marker colour** to the colour of the hit X in your game settings (red by default) and the **game language** (German or English).
4. Start Battlefield 6. The tray icon turns orange when the game runs and green during a match.

Requirements: Windows 10 (1809) or 11, x64, with the Edge WebView2 Runtime (included in Windows 11). Everything else is bundled. A portable zip is attached to every release too.

## Events

Every event is a JSON object, the same for every target:

```json
{
  "type": "kill",
  "matchId": "91fdb6ce4f2a4e0b9c1d7a3e52b8f0aa",
  "sequence": 4,
  "occurredAt": "2026-11-23T20:18:40.312+01:00",
  "data": { "kills": "3" }
}
```

| `type` | When | `data` |
|---|---|---|
| `match_started` | a REDSEC match or a multiplayer round begins | `mode`, `map`: the Match Name read in the lobby (missing when none was read); `game`: `redsec`, `multiplayer` |
| `kill` | you kill an opponent; in REDSEC already when you knock him down (finishing him later adds no second kill) | `kills`: your kills in this match so far |
| `knockdown` | you knock an opponent down (REDSEC), together with its `kill` | – |
| `death` | you are eliminated and spectate (REDSEC, German game language so far) | – |
| `match_ended` | victory or defeat screen, game closed, or the HUD gone for 2 minutes | `result`: `victory`, `defeat`, `unknown`; `reason`: `end_screen`, `hud_lost`, `game_exited`, `stopped`; `kills`; `game`: `redsec`, `multiplayer` |

`matchId` groups the events of one match; kills in regular multiplayer have `matchId: null`. `sequence` counts the events of a match from 1. `occurredAt` is when the moment was first seen. The **Send test event** button sends `"type": "test"`.

## Targets

**Webhooks** receive every event as an HTTP `POST` with the JSON body.

**Scripts** run once per event with the JSON on stdin. A PowerShell example that keeps a log of your kills:

```powershell
# kills.ps1 — add as target:  pwsh -NoProfile -File C:\Tools\kills.ps1
$e = $input | Out-String | ConvertFrom-Json
if ($e.type -eq 'kill') { "$($e.occurredAt)  kill #$($e.data.kills)" | Add-Content "$env:USERPROFILE\kills.txt" }
```

A failing, slow or hanging target never holds up detection or the other targets; its error shows on the Targets page.

## MQTT plugin

Under **Plugins → MQTT**, enter your broker (address, port, optional TLS, user name and password) and a topic prefix. MatchPulse then publishes:

| Topic | Payload |
|---|---|
| `matchpulse/events/<type>` | every event as JSON, e.g. `matchpulse/events/kill` — subscribe to `matchpulse/events/+` for all |
| `matchpulse/status` | `online` or `offline`, retained; the broker sets `offline` by Last Will if MatchPulse stops unexpectedly |
| `matchpulse/state/match` · `kills` · `knockdowns` · `deaths` · `last_event` | the current match, retained: `ON`/`OFF`, counts in the match, the last event type |

QoS 0, 1 or 2 can be chosen.

## Home Assistant

Turn on **Plugins → Home Assistant** (with the MQTT plugin pointing at your Home Assistant's broker, e.g. the Mosquitto add-on). Through MQTT discovery a device **MatchPulse** appears in Home Assistant by itself, with:

- **Sensors:** match running, kills, knockdowns and deaths in the match, last event, plus availability
- **Device triggers** for automations: match started, kill, knockdown, death, match ended

So an automation like *"when MatchPulse kill → flash the desk light red"* or *"when MatchPulse match started → turn off the doorbell chime"* takes a few clicks. Turning the plugin off removes the device again.

## OBS plugin

MatchPulse controls OBS directly over **OBS WebSocket** (built into OBS 28 and later). In OBS, turn on *Tools → WebSocket Server Settings*, then enter address, port and password under **Plugins** in MatchPulse and add rules *"when event → action"*:

| Action | Typical use |
|---|---|
| Save replay buffer *(optional file name)* | a clip of every kill, e.g. named `{date}_{match}_Kill-{kills}` |
| Start / stop replay buffer, start / stop / pause / resume recording | record whole matches |
| Split recording into a new file | one file per match |
| Add chapter marker | jump to every kill in one long recording (OBS 30.2+, Hybrid MP4) |
| Switch scene, set text, show a source for N seconds | overlays: kill counter, kill animation |
| Start / stop stream | |

Every rule can wait a few seconds first — for example, save the replay buffer 3 s after a kill, so the moment after it is in the clip. Placeholders: `{kills}`, `{match}`, `{n}`, `{result}`, `{mode}`, `{map}`, `{date}`, `{time}`.

**Match names.** Before a match, MatchPulse reads the mode and map from the lobby (top left) with the OCR built into Windows, in the game language. New names appear under Settings → Match names, one per line; correct a misreading there, and later reads that are nearly the same are replaced by your spelling.

**Highlight video**: turn on *Create a highlight video after each match* in the collapsible *Advanced* section of the OBS plugin's *Connection & Advanced* tab. With a rule like *kill → save replay buffer*, MatchPulse takes the last N seconds (default 10) of every replay saved in the match and joins them into `Highlights <date> <time>` in the replay folder, or in the *Subfolder* you set (for example `Highlights/{date}`; `{date}`, `{result}` and `{match}` are filled in, and an absolute path works too). Replays that overlap are used once. With *Delete replays after a successful export*, the source replays are deleted once the highlight is built. It needs [ffmpeg](https://ffmpeg.org) and OBS on the same PC; if ffmpeg is missing, the plugin offers to install it (`winget install Gyan.FFmpeg`, no restart needed); if winget is missing or fails, it downloads the same build from gyan.dev instead, checks its SHA-256 and keeps it in `%LOCALAPPDATA%\MatchPulse\ffmpeg`. MatchPulse re-encodes each cut, aligns the audio tracks to the video, and writes the joined reel with continuous frame timing.

**Match Recording**: in the OBS plugin's game tabs (*REDSEC*, *Multiplayer*), turn on *Record every Match*. MatchPulse starts an OBS recording at `match_started` and stops it at the end of the Match, for REDSEC, Multiplayer (one file per round) or both, read from `data.game`. At the end, one Outcome decides what happens with each medium — match recording, replays, highlight video. Each game tab lists its Outcomes by priority, and the *Connection & Advanced* tab lists *Defeat* and *Full match*; each row is limited to REDSEC, multiplayer or both games, and the row for the Match's game with the lowest priority number whose condition fits wins, *Otherwise* is the fallback. The conditions are *No end*, *Victory REDSEC* (even with 0 Kills), *≥ N Kills* (a threshold per game, default 5), *Full match* (any recognized end of its games) and *Defeat*. *No end* applies when the Match had no recognised end (game closed, MatchPulse stopped, or the next Match starts before an end arrives); under each game tab's outcomes a simple *Keep*/*Delete* choice sets it for all three media at once. Per medium you choose *Keep*, *Move* (to a folder) or *Delete*; a medium that is off, or not on for the Match's game, gets no action. The media are handled in a fixed order: recording stopped, delayed replays awaited, highlight video built and moved, replays moved or deleted, recording moved or deleted last. A move folder is relative to the medium's folder or absolute; `{date}`, `{kills}`, `{result}` and `{match}` are filled in; left empty it is `Victory`, `N+ Kills` or `Other`. Each row's ⚙ button edits its shortcut (for example `Ctrl+Alt+F9`, cleared with Delete); a shortcut needs the row's recording set to *Keep*. MatchPulse then presses it and OBS ends the recording itself, so the recording is kept while replays and the highlight video still get their actions. Set the same key as a hotkey in OBS (Settings → Hotkeys); if OBS has not stopped that recording by the next `match_started`, MatchPulse stops it and notes it in the log. A highlight video whose Outcome says *Delete* is not built. With *Delete replays after a successful export*, its replays are deleted once the video is where its Outcome puts it; MatchPulse refuses this setting while an Outcome keeps or moves those replays. Files go to the Recycle Bin when possible. MatchPulse permanently deletes files on network shares, when the Recycle Bin is disabled, or when a file is too large for it, with a warning in the log. After a REDSEC victory the recording goes on for 15 seconds (0 to 120, adjustable), so the first stats are in it; the next Match, or a *stop recording* rule of yours for the end of the Match, ends it sooner. A Match without end (game crashed, left early) is stopped at the next `match_started` or when the game closes, and its *No end* Outcome handles the files. The tabs show a warning dot when the connection is in error, the highlight video is on without a replay trigger or ffmpeg, or an Outcome conflicts with *Delete replays after a successful export*.

| Game tab (REDSEC / Multiplayer) | Connection & Advanced (Outcomes) |
|---|---|
| <img src="docs/images/screen-recording.png" alt="OBS control, game tab: record every match for REDSEC, multiplayer or both, the game's outcomes by priority with keep, move or delete per medium, and a keep/delete choice for an aborted match"> | <img src="docs/images/screen-highlight.png" alt="OBS control, Connection & Advanced tab: a collapsible Advanced section with replay triggers and the highlight video, plus the Defeat and Full match outcomes — each row with keep, move or delete per medium and a gear button for its shortcut"> |

## Stream overlay

Turn on **Plugins → Stream overlay** and add `http://localhost:4466/` in OBS as a *Browser* source (for example 1920 × 1080). The page has a transparent background and shows the match timer, the kill count and a big *KILL* pop on every kill. Add `?color=00ff88` to change the accent colour. The port can be changed in the plugin.

## WLED, Hue and sound

**WLED** — under **Plugins → WLED**, add one or more WLED controllers (name and address). Each controller has its own rules: *flash* a colour (solid, blink or strobe) for a moment, *load a preset*, *set a colour*, or turn the lights *on* or *off*. After a flash MatchPulse puts the lights back the way they were; several kills in a row restore the state from before the first.

**Philips Hue** — under **Plugins → Philips Hue**, add your Hue Bridge (its address is in the Hue app under *Settings → Bridges*), press the button on top of the bridge and click *Pair* within 30 seconds. *Test* then loads the bridge's rooms, zones and scenes. Each rule acts on one room or zone, or on all lights: *flash* a colour (solid or blink) for a moment, *recall a scene*, *set a colour*, or turn the lights *on* or *off*. After a flash MatchPulse puts every light back the way it was. MatchPulse talks to the bridge on your network only, through its local API.

**Sound** — under **Plugins → Sound**, pick a built-in sound (ding, double ding, low tone, fanfare) or your own WAV or MP3 file for any event, with its own volume. Sounds play on the Windows default output device without holding anything up; ▶ next to each rule plays it as a test.

## More

- **On/off with a hotkey** — **Ctrl+Alt+M** (changeable in Settings) pauses MatchPulse and turns it back on from anywhere, also in the game; a short notice shows above all windows. The same switch is in Settings and the tray menu. Paused means no capture and no events.
- **Live monitor** — with it turned on, MatchPulse saves a picture of the screen at every kill and shows it at once, also in a window of its own that never takes the focus from the game.
- **Diagnostic mode** — when a kill seems missing, MatchPulse saves a picture of every unclear moment (a skull without an X, an X without a skull) with the kill feed, so the cause can be found.
- **Updates** — With **Check for updates automatically** enabled, MatchPulse checks at startup and every 24 hours. By default, an installed copy shows the release notes from the installed version to the new version and offers **Install** or **Later**. Turn on **Install updates in the background** to install automatically after SHA-256 verification. Installation waits until the game closes. Windows asks for administrator approval when updating an installation for all users, including when background installation is enabled. A portable copy only reports the update. Both switches are in Settings → Updates and take effect without restarting MatchPulse.
- **Privacy** — MatchPulse sends data only to the targets you add. The default update sources are `github.com/Diddlik/matchpulse/releases` for release files and `api.github.com/repos/Diddlik/matchpulse/releases` for release notes. The `MATCHPULSE_UPDATE_URL` environment variable can override the release site. Settings and pictures stay in `%APPDATA%\MatchPulse`.

## Limits

- REDSEC: matches, kills, knockdowns, deaths. Regular multiplayer: rounds (start, victory, defeat) and kills; knockdowns and deaths follow.
- 16:9 screens; ultrawide (21:9) is planned.
- Death detection needs the German game language until an English *Spectating* image is added.
- A hit marker that shows for a single frame can be missed at 10 checks per second.

## Build from source

.NET SDK 11, Windows.

```powershell
dotnet test
dotnet run --project src/MatchPulse -- --show                 # tray app with the window open
dotnet run --project src/MatchPulse -- live                   # detection in the terminal
dotnet run --project src/MatchPulse -- replay <video.mkv>     # detection on a recording
```

The window is a plain HTML page in `src/MatchPulse/ui/`; open `index.html` in a browser to work on it with demo data. The fixture clips (`fixtures/clips/*.mkv`) are cut from private recordings and are not in this repository, only their `.expected.json` files; without them run `dotnet test --filter "FullyQualifiedName!~FixtureClipTests"`.

Releases are built by GitHub Actions when a tag `v<version>` is pushed: tests, self-contained publish, installer (Inno Setup, `installer/MatchPulse.iss`), portable zip and `latest.json` for the updater.

Design notes: [`GLOSSARY.md`](GLOSSARY.md), [`docs/adr/`](docs/adr), [`docs/ui-brief.md`](docs/ui-brief.md).

## Licence

MIT, see [`LICENSE`](LICENSE). Battlefield is a trademark of Electronic Arts. MatchPulse is not affiliated with or endorsed by EA.
