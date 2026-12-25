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
- **Armour plates** and **health levels** in REDSEC, as soon as they change
- **Matches** in REDSEC and multiplayer rounds (Conquest, Team Deathmatch, Escalation, Annihilation): start, victory, defeat
- **OBS plugin**: start and stop recording, save the replay buffer, chapter markers, scenes, texts, overlays, streaming
- **Match recording**: set separate outcomes for REDSEC and multiplayer. Each outcome keeps, moves or deletes the recording, replays and highlight video, or hands the recording to OBS with a shortcut
- **Highlight video** of every match, cut from the saved replays, and a **stream overlay** (match timer, kill counter, kill animation) as an OBS browser source
- **Match Note**: a click-through floating card on a second monitor showing mode, map, kills, live duration and the match result
- **MQTT** and **Home Assistant** (auto-discovered device with sensors and triggers), Node-RED and other automation tools
- **WLED** and **Philips Hue lights** with flashes, presets, scenes and a steady light for your health and armour plates, plus **sounds** for every event
- **Webhooks and scripts** for anything else
- **Live monitor**: a picture of every kill, also in a window of its own for a second screen
- **OBS Virtual Camera** as an alternative capture source, with optional automatic fallback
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
| <img src="docs/images/screen-events.png" alt="Events page: list of kills, knockdowns, plates and match events with the selected event's JSON"> | <img src="docs/images/screen-sinks.png" alt="Targets page: webhooks and scripts with their last success, last failure and a test button"> |
| **OBS control: Match recording & outcomes** | **WLED: live status, steady light & rules** |
| <img src="docs/images/screen-plugins.png" alt="Plugins page: OBS control with Connection, REDSEC and Multiplayer tabs, match recording toggle, outcomes matrix and aborted match setting"> | <img src="docs/images/screen-wled.png" alt="Plugins page: WLED controller showing live WebSocket status, last contact, steady light sectors and rules with preset names"> |
| **Philips Hue: steady light & rules** | **Settings** |
| <img src="docs/images/screen-hue.png" alt="Plugins page: Philips Hue bridge showing paired status, steady light spectrum colours and rules"> | <img src="docs/images/screen-setup.png" alt="Settings page: active toggle, hotkey, game language, interface language, theme and kill marker colour preview"> |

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
| `plates_zero`, `plates_one`, `plates_two` | your armour plates in REDSEC changed to 0, 1 or 2; a damaged plate counts until it is empty (the first value of a match is only learned, not sent; not paused while spectating with the English game language, see Limits) | `plates`: `0`, `1`, `2` |
| `health_full`, `health_middle`, `health_critical` | your health in REDSEC crossed a level: full at 80 % and above, middle from 25 %, critical below (the first level of a match is only learned, not sent; not paused while spectating with the English game language, see Limits) | `health`: your health as a whole percent |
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
- **Device triggers** for automations: match started, kill, knockdown, death, 0, 1 or 2 armour plates, full, medium or critical health, match ended

So an automation like *"when MatchPulse kill → flash the desk light red"* or *"when MatchPulse match started → turn off the doorbell chime"* takes a few clicks. Turning the plugin off removes the device again.

## OBS plugin

MatchPulse controls OBS directly over **OBS WebSocket** (built into OBS 28 and later). In OBS, turn on *Tools → WebSocket Server Settings*, then enter address, port and password under **Plugins → OBS control** in MatchPulse. The UI organises OBS into three tabs: **Connection**, **REDSEC**, and **Multiplayer** (each mode has its own Match Recording, Outcomes, and *Replays & highlights* triggers). Additional OBS actions such as scenes, texts, overlays, chapter markers, and streaming are configured via OBS rules in `config.json`:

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

**Highlight video**: turn on *Create a highlight video after each match* under *Replays & highlights* in either OBS game tab. With a rule like *kill → save replay buffer*, MatchPulse takes the last N seconds (default 10) of every Replay saved in the Match and joins them into `Highlights <date> <time>` in the replay folder, or in the *Subfolder* you set (for example `Highlights/{date}`; `{date}`, `{result}` and `{match}` are filled in, and an absolute path works too). Replays that overlap are used once. With *Delete replays after a successful export*, the source Replays are deleted once the Highlight Video is in its destination. This setting is separate for each mode and overrides the replay action in the outcome table. When export fails, the Replays stay available for a retry. It needs [ffmpeg](https://ffmpeg.org) and OBS on the same PC; if ffmpeg is missing, the plugin offers to install it (`winget install Gyan.FFmpeg`, no restart needed); if winget is missing or fails, it downloads the same build from gyan.dev instead, checks its SHA-256 and keeps it in `%LOCALAPPDATA%\MatchPulse\ffmpeg`. MatchPulse re-encodes each cut, aligns the audio tracks to the video, and writes the joined reel with continuous frame timing. MatchPulse automatically detects and probes H.264 hardware encoders in the background (NVIDIA NVENC `h264_nvenc`, AMD AMF `h264_amf`, Intel QSV `h264_qsv`), falling back cleanly to CPU encoding (`libx264`) if no supported hardware encoder is available or if hardware encoding fails at runtime, and logs the encoder used (and any fallback reason) with the exported Highlight Video.

**Match Recording**: enable *Record match* in either OBS game tab. At match start, MatchPulse takes the recording and outcome settings for that mode. At a regular end REDSEC checks *Victory REDSEC*, then *Kills ≥ N*, then *Otherwise*. Multiplayer checks *Kills ≥ N*, then *Otherwise*. The first matching row selects all three media actions. A match interrupted before a confirmed end uses the mode's separate *Keep* or *Delete* setting for an aborted match. The kill threshold defaults to 5 and can be set for each mode.

Select *Keep*, *Move* or *Delete* for each medium. A move folder can be relative to the source file or absolute. It can include placeholders such as `{date}`, `{kills}`, `{result}` or `{match}`. The gear button sets an optional OBS shortcut for a row whose recording is set to *Keep*. Assign the same shortcut in OBS (Settings → Hotkeys) if OBS should stop that recording. If OBS has not stopped it by the next match, MatchPulse stops it and logs the stop.

After a victory, the recording can continue for 0 to 120 seconds to capture the stats (default 15). The next match can shorten that time while the victory outcome stays selected. MatchPulse stops the recording, waits for pending replay saves, builds and places the highlight, applies the replay action, and finishes the recording's file action. A highlight set to *Delete* is skipped. Files go to the Recycle Bin, and MatchPulse logs a warning only when the Recycle Bin cannot be used (a network share, it is turned off or the file is too big) and the deletion ends up permanent. *Delete directly, without the Recycle Bin* (in every OBS tab, key `deletePermanently`, off by default) deletes every recording and replay MatchPulse deletes — including the replays removed after a highlight export — for good in both game modes; deleted files cannot be restored.

## Stream overlay

Turn on **Plugins → Stream overlay** and add `http://localhost:4466/` in OBS as a *Browser* source (for example 1920 × 1080). The page has a transparent background and shows the match timer, the kill count and a big *KILL* pop on every kill. Add `?color=00ff88` to change the accent colour. The port can be changed in the plugin.

## Match Note

Turn on **Plugins → Match Note** to show a click-through floating card with the current Match Name (mode and map), kill count and live match duration. When the match ends it shows the result (victory or defeat) and stays on screen until the next match starts or the game closes.

- **Monitor**: *Automatic* places it on another monitor and never on the game monitor. With only one monitor it appears over the game (BF6 must run in borderless fullscreen for Windows to show it on top).
- **Appearance**: adjust width (200–600 px), font size (10–32 pt) and opacity (30–100 %).
- **Position**: click *Set position* to drag a preview onto the spot you want, then click *Done* to save it.

## WLED, Hue and sound

**WLED** — under **Plugins → WLED**, add one or more WLED controllers (name and address). Each controller shows its live connection state, active protocol (WebSocket or HTTP), and last contact time right under its address without interrupting edits. Clicking *Test* checks HTTP reachability and reports whether WebSocket or HTTP can be used (controllers without WebSocket still pass with HTTP). MatchPulse also caches each controller's effects, palettes and presets in the background and shows known preset names next to preset rule numbers. Each controller has its own rules: *flash* a colour (solid, blink or strobe) for a moment, *load a preset*, *set a colour*, or turn the lights *on* or *off*, and a **Test** button next to each rule runs it right away with status feedback. After a flash MatchPulse puts the lights back the way they were; several kills in a row restore the state from before the first.

**Steady light** — a WLED controller or a Hue Bridge can show the Player's own status during a REDSEC Match as one steady colour: green, yellow or red for full, middle and critical health, darker and warmer with fewer armour plates, and dimmed white while the Player is dead. You can choose **Behaviour** between *Steady (whole match)* (lit from match start to end, restoring afterwards; flashes run on top of it) and *Brief on change* (shows each status update for 0.5–30 s, then restores your lights without blocking other rules). Enabling **Also flash briefly on change** flashes the new colour (`blink` or `strobe` on WLED, `blink` on Hue) for 0.1–10 s before settling to solid. A **Preview** row under the steady light settings includes a live visual preview (LED strip for WLED, glowing lamps for Philips Hue) with an **Animate** loop, and lets you pick any health, armour plate or dead state and click **Test steady light** to see it on your lights before restoring them automatically. For WLED sectors, the controller's maximum LED and segment counts are shown and validated automatically. It is off until you choose a display for the device under **Plugins → WLED** or **Plugins → Philips Hue**, *Steady light*:

| Display | Shows |
|---|---|
| Spectrum | one colour for health and plates together: nine colours, one per health level and plate count |
| Health only | one of three colours for the health level |
| Sectors | health, plate 1 and plate 2 on their own LEDs or lamps, with the three health colours and one plate colour |

Every colour can be changed, and so can the brightness while the Player is dead. A Hue Bridge shows *Spectrum* and *Health only* in the room or zone you choose. Switching the display keeps all colours, sectors and rules.

For *Sectors*, add a sector for each part of the status and give it a range of LEDs (WLED, counted from 1) or its lamps (Hue, click *Test connection* first to load them). Ranges must not overlap, and a lamp belongs to one sector only. Unfinished sectors are marked and not saved; until they are complete the saved settings stay in force. A *flash* rule can then target one sector. Removing a sector also removes it as the target of its rules.

Limits of the steady light:

- Only *flash* rules run on top of it. Rules that load a preset, set a scene or a colour, or turn the lights on or off are skipped while it runs in a REDSEC Match; they are marked in the rule list.
- There is no steady light in multiplayer.
- With the English game language deaths are not detected (see Limits), so the colour for a dead Player does not appear.
- Neighbouring spectrum colours can look alike on LEDs and lamps; choose clearly different ones if you cannot tell them apart.

Every rule reacts to exactly one event, and a flash is a moment, not a permanent state: a critical health level does not keep the lights red. When two flashes overlap on the same controller, the newer one takes over right away and the older one is not continued; after the last flash the lights come back to what was on before the first. If plates and health change in the same frame, MatchPulse sends the plates event first and the health event after, so the health colour is what stays visible. When more than one flash rule matches the same event, they run in list order and the bottom one wins. Each flash runs for the time you set (0.1–30 s) or until a newer flash takes over, whichever comes first — so a running flash can be replaced before its duration has elapsed. For example:

| Event | Action | Effect | Colour | Duration |
|---|---|---|---|---|
| `plates_zero` | flash | blink | `#FF0000` | 2 s |
| `plates_one` | flash | blink | `#FFFF00` | 2 s |
| `plates_two` | flash | blink | `#00FF00` | 2 s |
| `health_critical` | flash | solid | `#FF0000` | 5 s |
| `health_middle` | flash | solid | `#FFFF00` | 5 s |

**Philips Hue** — under **Plugins → Philips Hue**, add your Hue Bridge (its address is in the Hue app under *Settings → Bridges*), press the button on top of the bridge and click *Pair* within 30 seconds. *Test* then loads the bridge's rooms, zones, scenes and lamps. Each rule acts on one room or zone, or on all lights: *flash* a colour (solid or blink) for a moment, *recall a scene*, *set a colour*, or turn the lights *on* or *off*. After a flash MatchPulse puts every light back the way it was. The same rules apply as for WLED — a newer flash in the same room takes over the running one and the lights return to what was on before the first — but flashes in different rooms do not replace each other, and all rooms are restored after the last flash. A bridge can show the steady light of the Player's status as well, in one room or zone or on sectors of lamps. MatchPulse talks to the bridge on your network only, through its local API.

**Sound** — under **Plugins → Sound**, pick a built-in sound (ding, double ding, low tone, fanfare) or your own WAV or MP3 file for any event, with its own volume. Sounds play on the Windows default output device without holding anything up; **Test** next to each rule plays it right away with status feedback.

## More

- **On/off with a hotkey** — **Ctrl+Alt+M** (changeable in Settings) pauses MatchPulse and turns it back on from anywhere, also in the game; a short notice shows above all windows. The same switch is in Settings and the tray menu. Paused means no capture and no events.
- **Capture source** — choose between Windows screen capture and the **OBS Virtual Camera** under *Settings → Detection* or in the tray menu. You can also let MatchPulse switch to the OBS Virtual Camera automatically if Windows capture receives no picture. When Windows Multi-Plane Overlay (MPO) interferes with capture, MatchPulse offers a one-click helper to disable it.
- **Live monitor** — with it turned on, MatchPulse saves a picture of the screen at every kill and shows it at once, also in a window of its own that never takes the focus from the game.
- **Diagnostic mode** — when a kill seems missing, MatchPulse saves a picture of every unclear moment (a skull without an X, an X without a skull) with the kill feed, so the cause can be found.
- **Updates** — With **Check for updates automatically** enabled, MatchPulse checks at startup and every 24 hours. By default, an installed copy shows the release notes from the installed version to the new version and offers **Install** or **Later**. Turn on **Install updates in the background** to install automatically after SHA-256 verification. Installation waits until the game closes. Windows asks for administrator approval when updating an installation for all users, including when background installation is enabled. A portable copy only reports the update. Both switches are in Settings → Updates and take effect without restarting MatchPulse.
- **Privacy** — MatchPulse sends data only to the targets you add. The default update sources are `github.com/Diddlik/matchpulse/releases` for release files and `api.github.com/repos/Diddlik/matchpulse/releases` for release notes. The `MATCHPULSE_UPDATE_URL` environment variable can override the release site. Settings and pictures stay in `%APPDATA%\MatchPulse`.

## Limits

- REDSEC: matches, kills, knockdowns, deaths, armour plates and health levels. Regular multiplayer: rounds (start, victory, defeat) and kills; knockdowns and deaths follow.
- 16:9 screens; ultrawide (21:9) is planned.
- Death detection needs the German game language until an English *Spectating* image is added. Without that image there is no death event, and armour plate and health detection does not pause while you spectate: an event may come from the Squad member you watch, or be sent for your first value after a redeploy.
- A hit marker that shows for a single frame can be missed at 10 checks per second.

## Build from source

.NET 10 SDK, Windows.

```powershell
dotnet test
dotnet run --project src/MatchPulse -- --show                 # tray app with the window open
dotnet run --project src/MatchPulse -- live                   # detection in the terminal
dotnet run --project src/MatchPulse -- replay <video.mkv>     # detection on a recording
```

The window is a plain HTML page in `src/MatchPulse/ui/`; open `index.html` in a browser to work on it with demo data. The fixture clips (`fixtures/clips/*.mkv`) are cut from private recordings and are not in this repository, only their `.expected.json` files; without them run `dotnet test --filter "FullyQualifiedName!~FixtureClipTests"`.

Releases are built by GitHub Actions when a tag `v<version>` is pushed: tests, self-contained publish, installer (Inno Setup, `installer/MatchPulse.iss`), portable zip and `latest.json` for the updater. [`scripts/release-notes.ps1`](scripts/release-notes.ps1) collects the release notes from the files added to `release-notes/` since the previous tag. The generated Full Changelog link follows the notes.

Design notes: [`GLOSSARY.md`](GLOSSARY.md), [`docs/adr/`](docs/adr), [`docs/ui-brief.md`](docs/ui-brief.md).

## Licence

MIT, see [`LICENSE`](LICENSE). Battlefield is a trademark of Electronic Arts. MatchPulse is not affiliated with or endorsed by EA.
