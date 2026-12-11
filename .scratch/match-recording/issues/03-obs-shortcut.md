# 03: Outcome handled by OBS through a shortcut

**What to build:** handler OBS from `../spec.md`: press the Outcome's shortcut, do not stop the recording.

**Status:** resolved
**Blocked by:** 02

- [x] Send a key combination parsed by `Hotkey.Parse` as a global key press (SendInput: modifiers down, key down/up, modifiers up)
- [x] At `match_ended`, an Outcome with handler OBS presses its shortcut while recording runs; MatchPulse does not stop it
- [x] Also without `RecordMatches`: OBS Outcomes still press their shortcut
- [x] A recording still running at the next `match_started` is stopped and logged before the new one starts
- [x] Tests: key sequence built from a shortcut (injected sender), OBS handler leaves the recording running, stop at the next `match_started`

## Comments
