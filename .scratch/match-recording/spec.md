# Match Recording

MatchPulse records every Match with OBS and, at its end, decides what happens with the recording: by REDSEC victory, by Kills, otherwise. The OBS card is restructured into tabs to make room.

## Decisions

- **Term:** Match Recording: the OBS recording of one Match, started at `match_started` and stopped at its end. Outcome: what happens with a Match Recording at the end of the Match. _Avoid_: clip (that is a replay), video (ambiguous with the highlight video).
- **Record every Match:** one checkbox in the OBS plugin. `match_started` → `StartRecord`, end of the Match → `StopRecord` (its `outputPath` is the file). Works alongside the user's own OBS rules (`alreadyDone` as now).
- **Applies to:** REDSEC, Multiplayer or both (default both), from `data.game` of the Match. Covers recording and Outcomes: in a game not selected nothing is recorded and no Outcome runs. In Multiplayer a Match is one round, so one file per round.
- **Outcomes:** exactly three, checked in this fixed order, first match wins:
  1. **Victory:** REDSEC only (`result = victory`, `game = redsec`), even with 0 Kills.
  2. **At least N Kills** (≥ N, default 5), from `data.kills` of `match_ended`.
  3. **Otherwise.**
  A won Multiplayer round is not Victory: it goes through 2, then 3.
- **Handler per Outcome:** either **MatchPulse** or **OBS**.
  - MatchPulse: stop the recording, then keep, move or delete the file. No shortcut.
  - OBS: only press the Outcome's shortcut while OBS still records; OBS does the rest (stop, file). MatchPulse does not stop the recording.
- **Move:** to a folder: relative to the recording's folder or absolute; `{date}`, `{kills}`, `{result}`, `{match}` filled in (`ObsTemplate`). Empty folder: MatchPulse picks `Victory`, `{N}+ Kills` or `Other` under the recording's folder (fixed English names, not translated). Name clash: suffix ` (2)` etc. as `RenameReplay`.
- **Delete:** each outcome selects its own targets with checkboxes for the full match recording, replays, and highlight video. Existing delete outcomes select the full match recording. If a highlight is marked for deletion, skip its creation. Delete selected replays after a successful export when keeping a highlight, or directly when skipping it or when highlights are disabled. Files go to the Recycle Bin when possible. A network share, a disabled Recycle Bin, or a file too large for it triggers permanent deletion with a warning in the log.
- **After a Victory:** the recording goes on for `VictorySeconds` (default 15, 0 to 120) before the Outcome runs, so the first stats are in it. The next `match_started` or closing MatchPulse ends it at once; a `stop_recording` rule for the end of the Match turns the wait off.
- **Shortcut:** one per OBS Outcome, entered like the pause hotkey (`Ctrl+Alt+F9`, parsed by `Hotkey.Parse`), sent as a normal global key press (SendInput), meant for an OBS hotkey.
- **Without "Record every Match":** Outcomes with handler OBS still press their shortcut at `match_ended`; MatchPulse handlers are greyed out and do nothing.
- **Match without end** (no `match_ended`: crash, left early): the recording is stopped at the next `match_started` or when the game closes, and logged. No Outcome runs.
- **OBS did not stop:** a recording still running at the next `match_started` (handler OBS) is stopped and logged, then the new one starts.
- **OBS card:** four tabs: Connection, Match Recording, Highlight video, Rules. A tab shows a warning dot when something there is missing (no connection, no `save_replay` rule, ffmpeg missing, ...). Texts de and en.
