# Match Note

A small note that shows the Player, during a Match, that MatchPulse sees it: always on another monitor when two or more monitors are connected, otherwise over the game. Off by default.

## Decisions

- **Term:** Match Note: the visible note about the running Match on one of the Player's monitors. _Avoid_: overlay (that is the OBS page), toast, popup.
- **When:** every Match (REDSEC and multiplayer rounds). Kills outside a Match show nothing. It slides in from the nearest free screen edge whose start rectangle does not overlap another monitor (or starts directly at its target position if no edge is free) at `match_started`, stays for the whole Match and shows the result after `match_ended`; it then keeps the last state (result, Match Name, kills, frozen duration) at its position until the next `match_started` replaces it in place. When MatchPulse is paused (hotkey, `Active = false`) or the game closes it disappears at once and comes back only with the next `match_started`.
- **Content (fixed):** "Match läuft" / "Match running", Match Name (`data.mode` / `data.map`), Kills (live), duration; at the end victory or defeat. Language follows `UiLanguage`, colours follow the app theme.
- **Monitor:** a list: "Automatic" (another monitor; with only one monitor, the monitor of the `bf6` window, not the one under the mouse pointer), then each connected monitor (for example "Monitor 1 (2560×1440, primary)"). With two or more monitors and a known game monitor, the note never uses the game monitor even if it is saved; it falls back to the first other monitor while keeping the saved setting. If the saved monitor is missing, Automatic applies; the setting stays saved.
- **Behaviour:** always topmost, click-through, never takes the focus. With a single monitor, in exclusive fullscreen Windows does not show it over the game; the settings say so.
- **Position:** "Set position" in the settings opens a preview on the chosen monitor that can be dragged; "Done" saves it. Stored as a fraction of the monitor (survives resolution changes). Default: top right.
- **Appearance:** in the same live preview: width 200–600 px (default 280), font size 10–32 pt (default 14), opacity 30–100 % (default 90 %). Height follows the font size; a long Match Name ends in "…".
- **Implementation:** a WinForms form in the style of `Overlay.cs`, driven as an Event Sink; the counting (kills, start time) as in `OverlayServer`. Config `MatchNote` with `MatchNoteSettings(Enabled, Monitor, X, Y, Width, FontSize, Opacity)`. Own card in the UI next to the stream overlay.
