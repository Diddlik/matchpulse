# MatchPulse

MatchPulse watches the screen while Battlefield 6 runs, recognises what happens in the game, and announces it as game events for other tools to act on.

## Language

**Game Event**:
A fact about the game that MatchPulse announces, such as a match starting or a kill.
_Avoid_: signal, trigger, notification

**Highlight Video**:
One video built at the end of a Match from the Replays saved in it: the last few seconds of each Replay, joined in order (needs ffmpeg). Its Outcome says where it goes and whether it is built at all.
_Avoid_: reel, highlight reel, montage

**Match**:
One game the player takes part in, from the moment the match start is recognised on screen until its end is recognised. In REDSEC that is the whole battle royale; in regular multiplayer it is one round, from the score bar appearing to the SIEG or NIEDERLAGE banner.
_Avoid_: round, session, game

**Match Name**:
The mode and map of a Match, as the lobby shows them top left before it starts (for example "RAPID ROYALE – TRIOS" and "MIRAK-TAL: FLUSSUFER"). Read with OCR; the Player corrects misread names in a list.
_Avoid_: title, lobby name

**Match Note**:
The visible note about the running Match on one of the Player's monitors: Match Name, Kills, duration and, at the end, victory or defeat. It stays at its position with the last state until the next `match_started` replaces it, and hides when MatchPulse is paused or the game closes. Always on another monitor when two or more monitors are connected; over the game only with a single monitor.
_Avoid_: overlay (that is the OBS page), toast, popup

**Match Recording**:
The OBS recording of one Match, started at its start and stopped at its end. In regular multiplayer there is one per round. If the next Match starts before an end arrives, OBS media for the previous Match are finished using the No end Outcome.
_Avoid_: clip (that is a replay), video (ambiguous with the highlight video)

**Outcome**:
What happens to the Match Recording, replays and highlight video at the end of a Match. The Match uses the mode and settings from its start. The first accepted end fixes its Outcome. An aborted Match uses No end when the game closes, MatchPulse stops, the HUD disappears with an unknown result, or the next Match starts before an end arrives. For a regular end REDSEC checks Victory, then at least N Kills, then Otherwise. Multiplayer checks at least N Kills, then Otherwise. Each mode has its own media actions and thresholds. A shortcut can hand off the recording to OBS, while replays and the highlight still use their actions. MatchPulse stops or hands off the recording, waits for delayed replay saves, exports the highlight, applies the replay action, and finishes the recording's file action. The mode's export cleanup takes precedence over its replay action after a successful export. A failed export keeps the replays. Older rules supply defaults for the mode editor. A deletion previously masked by a legacy rule requires an explicit choice in the mode editor.
_Avoid_: result (that is victory or defeat), rule

**Player**:
The person running MatchPulse. Game Events are only about what the Player does or experiences.
_Avoid_: user, me, self

**Replay**:
A short OBS clip taken from the replay buffer by a Replay Trigger, for example one per Kill. A Match collects several Replays, which the Highlight Video is built from and whose handling its Outcome decides.
_Avoid_: clip (ambiguous with the Match Recording), video, snippet

**Replay Trigger**:
The rule that saves a Replay when a Game Event happens: the event, an optional delay in seconds and an optional file name.
_Avoid_: save rule, OBS action rule (those are the "when event, do action" rules)

**Squad**:
The Player's teammates in a Match. Their actions are not reported as the Player's Game Events.
_Avoid_: team, party

**Kill**:
The Player taking an opponent out, in any game mode. In REDSEC that is the moment the Player knocks the opponent down; who finishes him later (the Player, the Squad, bleeding out) adds no further Kill. An opponent killed outright, without a downed state, is a Kill at that moment. A Kill outside a Match (regular multiplayer) belongs to no Match.
_Avoid_: elimination, frag

**Knockdown**:
The Player putting an opponent into the downed state (REDSEC). It is also the Player's Kill of that opponent, reported at the same moment.
_Avoid_: down, knock

**Death**:
The Player being eliminated from the Match (spectating the Squad afterwards). Being knocked down alone is not a Death.
_Avoid_: elimination

**Plates** (armour plates):
The Player's armour in REDSEC, shown as up to two blocks above the health bar. A damaged plate counts until its block is empty. A confirmed change of the block count is reported as `plates_zero`, `plates_one` or `plates_two`; the first value of a Match is only learned, not sent. Rules of the OBS, WLED, Hue and Sound plugins and Home Assistant device triggers can react to these events.
_Avoid_: shield, vest, armour points

**Health** (health level):
The Player's health in REDSEC, shown as the bar under the plate blocks (green, white while healing, pulsing salmon and white when critical), read from the bar's fill. A confirmed change of its level is reported as `health_full` (80 % and above), `health_middle` (25-79 %) or `health_critical` (below 25 %), with the percent in `data.health`; the first level of a Match is only learned, not sent. Rules of the OBS, WLED, Hue and Sound plugins and Home Assistant device triggers can react to these events.
_Avoid_: HP, hitpoints

**Player State**:
The Player's own status in a REDSEC Match as MatchPulse last confirmed it: the armour plates, the health level and whether the Player is dead. Sinks that show it are told it whenever it changes, and a sink taking over during a Match is told the current one first. It is no Game Event and not part of the event JSON.
_Avoid_: HUD state, status event

**Steady light**:
The light of a WLED controller or a Hue Bridge that shows the Player State for the whole of a REDSEC Match, set per device: as one colour for health and plates (`spectrum`), for the health alone (`health`) or on separate sectors (`sectors`). Flashes run on top of it, other light actions are skipped meanwhile, and after the Match the lights go back to what they were.
_Avoid_: status light, ambient light, permanent flash

**Sector**:
One part of a WLED controller's LEDs or a Hue Bridge's lamps that the steady light shows in its `sectors` mode: the health, plate one or plate two, each with its own colour, dark while its part of the Player State is unknown. A WLED flash can target a sector and run on its LEDs alone; on a Hue Bridge a targeted flash runs on its lamps.
_Avoid_: zone, group (a Hue room or zone is something else), segment (that is the WLED piece a sector is shown on)

**Cue**:
A visual element on screen whose presence tells MatchPulse that something happened or that the game is in a certain state.
_Avoid_: marker, template, indicator

**Kill Feed**:
The in-game list of recent kills and knockdowns shown on the HUD. Its colours depend on the Player's game settings.

**Kill Marker**:
An X around the crosshair that appears when the Player knocks down or kills an opponent. It is red by default; the Player sets its colour in the game settings, and MatchPulse has to be told the same colour. It looks the same for both, so on its own it does not prove a Kill. A Kill Marker followed shortly by a Kill Badge does. It is still shown when a Jammer hides the Kill Feed.
_Avoid_: hit marker, kill icon, skull

**Score Popup**:
The row of icons with a point total that appears just below the crosshair while the Player earns points. Each new action adds one icon to the row.
_Avoid_: score display, notification

**Kill Badge**:
The skull icon in the Score Popup that appears when a kill is credited to the Player: with a tick in REDSEC, without one in regular multiplayer. It also appears when the Squad finishes an opponent the Player knocked down, so it proves a Kill only when a Kill Marker came shortly before it. Exception in regular multiplayer: an explosive kill shows no Kill Marker, so there a Kill Badge that opens a Score Popup seen empty for at least 1.5 s is a Kill on its own.
_Avoid_: skull, kill icon

**Knockdown Badge**:
The skull-with-down-arrow icon in the Score Popup that appears when the Player knocks an opponent down.
_Avoid_: down icon

**Jammer**:
An in-game effect that hides parts of the HUD, including the Kill Feed and the counter bar, for roughly 30 to 60 seconds.
_Avoid_: Störsender (in code and docs)
