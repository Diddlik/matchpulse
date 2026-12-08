# 01: Match Note on the second monitor or over the game

**What to build:** the Match Note from `../spec.md`: a click-through note that shows the running Match (Match Name, Kills, duration, result), on a chosen monitor at a chosen position, size, font size and opacity.

**Status:** ready-for-agent

- [ ] `MatchNoteSettings(Enabled = false, Monitor = "auto", X, Y, Width = 280, FontSize = 14, Opacity = 0.9)` in `Config` as `MatchNote`; values clamped to width 200–600, font 10–32, opacity 0.3–1.0; position as fractions of the monitor, default top right
- [ ] Event Sink: shows the note at `match_started` (slides in from the nearest edge), updates kills on `kill` and the duration every second, shows the result about 10 s after `match_ended`, then fades out; hides at once when MatchPulse is paused
- [ ] Window: topmost, click-through, no focus, no taskbar entry (as `Overlay.cs`); long Match Name ends in "…"; texts in `UiLanguage`, colours from the theme
- [ ] Monitor: "auto" = second monitor, else the monitor of the `bf6` window; a saved monitor that is missing falls back to auto without overwriting the setting
- [ ] UI: own card next to the stream overlay: switch, monitor list, sliders for width, font size, opacity, "Set position" (draggable live preview, "Done" saves), note that exclusive fullscreen hides it on the game monitor; de and en
- [ ] `GLOSSARY.md`: entry **Match Note**
- [ ] Covered by `ConfigTests` (defaults, clamping), `UiHubTests` (message contract), tests of the sink state (start, kills, end, pause) and of the monitor choice (auto with one and two monitors, missing monitor)

## Comments
