# Highlight cleanup and ffmpeg install

Two additions to the OBS plugin's highlight video (`HighlightReel`, `ObsSink.Reel`).

## Decisions

- **Delete replays (option):** `ObsSettings.DeleteReplays`, default false. A checkbox in the highlight block of the OBS card, disabled while `HighlightReel` is off.
- **What is deleted:** every replay of the Match whose content is in the video: all replays that exist on this PC (`existing` in `HighlightReel.BuildAsync`), including ones covered by a later overlapping replay and ones renamed by a `save_replay` rule. Replays missing on this PC are skipped.
- **When:** only after ffmpeg succeeded and the output file exists and is not empty. On any reel failure nothing is deleted.
- **How:** move replays to the Recycle Bin when possible. A network share, a disabled Recycle Bin, or a file too large for it triggers permanent deletion with a warning in the log.
- **Delete failure** (file locked etc.): reported as a plugin error (via `later`); the video still counts as built (`reelSaved` still fires).
- **ffmpeg check:** when the highlight checkbox is turned on, and when the plugins page loads while highlight is on. Highlight stays on when ffmpeg is missing; a warn notice (style of `obs_reel_norule`) with a button "Install ffmpeg".
- **Install:** the button runs `winget install Gyan.FFmpeg` in a visible console window. Without winget, the notice shows the download link (https://ffmpeg.org/download.html) instead of the button. MatchPulse waits for winget to exit, then checks again: the notice goes away, or shows an error text.
- **No restart:** before starting ffmpeg (and for the check), MatchPulse reads PATH fresh from the registry (machine + user), so a fresh install works at once.
- Texts de and en in `i18n.js`.
