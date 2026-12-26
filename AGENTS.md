# MatchPulse

Windows tray app (.NET 10, WinForms, WebView2) that recognises Battlefield 6 events on the screen and hands them to Event Sinks. Use the terms in `GLOSSARY.md`.

## Code map

Everything is in `src/MatchPulse/`, one main type per file.

| Area | Files |
|---|---|
| Start, sink setup | `Program.cs` (no arguments: tray app; `replay`, `live`; builds the Event Sinks), `TrayApp.cs` |
| Capture | `GameWatcher.cs` (finds `bf6.exe`, runs a source), `LiveFrameSource.cs` (screen), `CameraFrameSource.cs` (OBS Virtual Camera), `ReplayFrameSource.cs` (video) |
| Detection | `MatchDetector.cs` (frames in, Game Events out; no I/O, time only from frames), `Cue.cs`, `MatchNames.cs` (OCR); templates in `fixtures/cues` |
| Events | `GameEvent.cs` (public JSON contract), `EventDispatcher.cs` (`IEventSink`; one queue per sink) |
| Sinks | `ObsSink.cs`, `WledSink.cs`, `HueSink.cs`, `MqttSink.cs`, `SoundSink.cs`, `ScriptSink.cs`, `WebhookSink.cs`, `OverlayServer.cs` |
| Video | `HighlightReel.cs`, `FfmpegDownload.cs` |
| Settings | `Config.cs` (records, defaults, `Validate`) |
| Main window | `UiHub.cs` (state and messages) and `ui/` (plain HTML/JS; read `ui/README.md` for the message contract) |
| On-screen notes | `Overlay.cs`, `MatchNote.cs`, `MatchNoteForm.cs` |
| Updates | `UpdateService.cs`, `Updater.cs`, `UpdateDialog.cs` |

Tests are in `tests/MatchPulse.Tests/`, named after the area. Fakes to reuse: `FakeObs` (`ObsSinkTests`), `FakeBridge` (`HueTests`), `Controller` (`WledSoundTests`), `FakeCapture` (`CameraFrameSourceTests`).

## Build and test

```
dotnet build MatchPulse.slnx
dotnet test MatchPulse.slnx --no-build --filter "FullyQualifiedName~HueTests"
dotnet test MatchPulse.slnx --no-build
```

Run the tests of the area while you work and the full suite at the end. `FixtureClipTests` need private clips in `fixtures/clips`; without them add `--filter "FullyQualifiedName!~FixtureClipTests"`, as CI does.

Full match recordings are in `F:/Coding/MatchPulse/samples` (about 70 GB, ignored by Git, so they are missing in worktrees). Read them there with the absolute path. Never copy, change, move or delete them.

## What reviews keep finding

Check these before you hand off. The ticket in brackets is an example.

- **State changes in the middle of an action.** When a flash, preview or timer ends, use the settings, sector mapping and player status that apply then, not those from its start (MP-3A0C97E121B6, MP-B19C5B720538). A timer may only end the action that started it.
- **Restoring lights.** Save the state from before the match, restore it at most once, and never over a newer command. After a partial failure keep the backup only for the lights that failed. Match end, switching off and removing a device in the middle of a flash all need the restore (MP-DD9B7E9418D6, MP-194EE2404B43).
- **Network devices.** Every wait needs a limit, including a connection that opens and then stays silent. Later calls must not extend a running deadline. Send commands to one device one after another, and do not store an answer that is older than the last command (MP-60A9DCCA2D95).
- **Failures.** Handle timeout, refused connection and error status alike, and log them once instead of on every retry (MP-60A9DCCA2D95).
- **Unreadable screen.** Keep the last confirmed value, drop a confirmation in progress and send no event. Check 2560×1440 and 1920×1080 (MP-C290CA170DB7, MP-48487FA6F3FF).
- **Foreground and pause.** Time limits for hints count only while the game is in the foreground and restart after a pause. A frozen picture is not a usable picture (MP-2D81EBC601C9).
- **Settings.** `Config.Validate` rejects empty IDs and empty targets. Invalid entries in device data count as missing and do not shift the others (MP-3A0C97E121B6, MP-8C5BEF3CF135).
- **Tests.** Cover each acceptance criterion with a test that fails without the change. For races, hold the request open in the fake and prove that the overlap happened (MP-60A9DCCA2D95, MP-194EE2404B43).
- **README and release note.** Describe the behaviour as it is, with the exact values from the ticket (MP-8BEB30E4F80B, MP-194EE2404B43).

## Agent skills

### Issue tracker

Issues are local markdown files under `.scratch/<feature>/`. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five canonical labels (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`), recorded as a `Status:` line. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: `GLOSSARY.md` + `docs/adr/` at the repo root. See `docs/agents/domain.md`.

### Releases

Every change users can notice adds a release note in the same change: `release-notes/<issue id>.md` (for work without a ticket, a short descriptive name), one bullet per line, in English. Say what the user notices, not how it was built, and never copy the ticket text. A change users do not notice (tests, refactoring, CI) gets no file. Leave released files in place: `scripts/release-notes.ps1` publishes only the files added since the previous `v*` tag, as the GitHub release body that the update dialog shows.
