# POC 01: Sample Recordings, Cues and fixtures

Ticket: `.scratch/event-detection-mvp/issues/01-poc-samples-cues-fixtures.md`

## Method

All Sample Recordings in `samples/` were decoded with ffmpeg and checked at 5 checks per second with OpenCV template matching (the same method the Match Detector will use). For every check the script recorded the score of each candidate Cue. I then looked at the interesting moments frame by frame at 10 frames per second at full resolution. Short clips around the moments were cut into `fixtures/clips/`, and every clip was checked again at 10 checks per second to get the offsets in its `.expected.json`.

All recordings are 2560×1440 at 60 fps, H.264, game language German, Player name `BulletWaltz`.

## Coverage per sample

Kills are the Player's confirmed-kills counter read from the counter bar near the end of the Match. It includes kills credited to the Player after a Squad member finishes the Player's knockdown (see Surprises). "Deaths" counts spectating periods ("BEOBACHTE"), so a death that ended in a redeploy without spectating may be missing. "HUD gaps" are periods of 20 s or more without the in-match HUD inside a Match: a Jammer, a redeploy screen or a menu. A Jammer is marked confirmed only where I saw it. Times are mm:ss in the recording.

| Sample | Length | Matches | Kills (counter) | Deaths / spectating | Result | Jammer / HUD gaps | Notes |
|---|---|---|---|---|---|---|---|
| 2026-11-05 21-39-33 | 4:49 | 1 (joined in progress) | 4 | 2 | defeat (~4:28) | none | defeat emblem scores only 0.76 in grayscale, 0.92 with the colour mask |
| 2026-11-05 22-16-27 | 11:13 | 1 | 1 | 2 | defeat (11:10) | none | was still copying during the first pass |
| 2026-11-05 22-36-16 | 11:23 | 1 | 6 | 2 | not recorded | none | knock-then-finish and finish-downed clips |
| 2026-11-06 20-58-57 | 42:35 | 3 | 3, 0, 5 | 8 periods | 1st: defeat (~10:05, "5. PLATZ"); 2nd and 3rd: not recorded | several | long session with menus, lobby and Match intro |
| 2026-11-06 22-53-38 | 19:35 | 1 | 2 | 1 (18:27 to end) | not recorded | none | Match start clip, death-spectate clip |
| 2026-11-08 21-57-29 | 12:45 | 1 | 8 | 0 | victory (11:50) | none | victory, kill and Squad clips |
| 2026-11-08 22-56-32 | 12:25 | 1 | 6 | 1 | victory (11:55) | none | |
| 2026-11-08 23-11-06 | 11:54 | 1 | 3 | 2 | defeat (11:45) | none | defeat clip |
| 2026-11-12 21-16-56 | 26:04 | 1 | n/a | n/a | n/a | n/a | **not REDSEC**: a ticket-based mode with a different HUD. No REDSEC Cue matches at all. |
| 2026-11-14 12-11-37 | 11:56 | 1 | 2 | 0 | victory (11:27) | Jammer 10:52 to 11:23 (confirmed) | Jammer clip |
| 2026-11-15 21-46-18 | 8:28 | 1 | 5 | 0 | defeat (~8:04) | gap 5:32 to 6:04 | |
| 2026-11-15 22-31-05 | 10:37 | 1 | 4 | 0 | not recorded | gap 2:49 to 3:51 (minimap noise, likely Jammer) | |
| 2026-11-15 22-45-34 | 11:20 | 1 | 4 | 3 | defeat (11:20) | none | |
| 2026-11-17 22-26-17 | 10:48 | 1 | 4 | 1 (9:16 to end) | not recorded | none | |
| 2026-11-18 21-43-21 | 8:41 | 1 | 4 | 3 | defeat (8:32) | gap 5:27 to 5:48 | |
| 2026-11-18 23-31-48 | 9:48 | 1 | 3 | 1 | defeat (~9:43) | gap 8:17 to 8:58 | defeat emblem 0.50 in grayscale, 0.92 with colour mask |
| 2026-11-19 20-47-23 | 19:39 | 1 | 4 | 1 (at end) | not recorded | gap 1:23 to 1:55 | |
| 2026-11-19 21-10-29 | 11:02 | 1 | 1 | 1 (at end) | not recorded | none | |
| 2026-11-19 21-25-08 | 5:43 | 1 | 2 | 1 | not recorded | none | |
| 2026-11-19 22-29-57 | 8:55 | 1 | 2 | 2 | defeat (8:54) | gap 7:06 to 7:54 | Kill Marker at 7:37 inside the gap; not confirmed as a Jammer kill |
| 2026-11-19 22-42-06 | 8:52 | 1 | 3 | 1 | defeat (8:31) | none | |
| 2026-11-19 22-53-02 | 11:07 | 1 | 2 | 1 (at end) | not recorded | gap 2:10 to 2:54 | |
| 2026-11-19 23-07-00 | 11:13 | 1 | 7 | 4 | not recorded | gap 7:04 to 7:37 | |
| 2026-11-19 23-21-32 | 9:48 | 1 | 4 | 1 | defeat (~9:41) | gap 8:06 to 9:08 | |

Totals: 24 recordings (one not REDSEC), 25 REDSEC Matches, 3 victories, 12 defeats. The rest end before the result, because the recording stops while spectating or before the end screen. All are German. There is no English footage. There is one confirmed Jammer and several likely ones, but no confirmed Kill during a Jammer.

## Chosen Cues

Regions are fractions of the frame (x, y, w, h). "Template" is where the template was cut. "Search region" is where it must be searched, because some Cues move. Templates are in `fixtures/cues/`, cut from 2560×1440 frames.

| Cue | Template file | Template (x, y, w, h) | Search region (x, y, w, h) | Language | Notes |
|---|---|---|---|---|---|
| In-match HUD (Match start, Match running) | `in_match_hud.png` (squads icon with left bracket of the counter bar) | 0.8555, 0.0556, 0.0211, 0.0306 | 0.742, 0.042, 0.258, 0.059 | neutral | The counter bar is right-aligned and grows from 2 to 4 counters, so the icon moves left by up to about 0.14 of the width. Grayscale TM_CCOEFF_NORMED: 0.95–1.0 normally, 0.75–0.8 on bright fire backgrounds and while spectating, below 0.5 elsewhere. Use a threshold of about 0.7. |
| End of Match, victory | `end_victory.png` (gold emblem with laurels above "SIEG") | 0.4336, 0.2188, 0.1328, 0.1806 | 0.4219, 0.1979, 0.1563, 0.2222 | neutral | Animates in for about 1.5 s, then stays still for 30 s or more. Score 0.97–1.0 when settled. Matching at half resolution works. |
| End of Match, defeat | `end_defeat.png` (red shield emblem above "SQUAD ELIMINIERT") | 0.4523, 0.1819, 0.0953, 0.2208 | 0.4375, 0.1528, 0.1250, 0.2778 | neutral | Visible only about 2 s (score 0.83–0.99, single dropped checks happen). K must stay small: 3 at 5 checks/s. |
| Kill Marker | `kill_marker.png` and `kill_marker_mask.png` (red X around the crosshair) | 0.4609, 0.4306, 0.0781, 0.1389 | 0.4531, 0.4167, 0.0938, 0.1667 | neutral | Match the mask against a red HSV mask of the frame (H ≤ 8 or ≥ 172, S > 120, V > 170), not grayscale. Visible only 0.2–0.4 s and grows outward while visible. Score 0.6–0.77 on a hit, weaker marks 0.4. Also shown on a knockdown, see below. |
| Player's Kill Feed entry | `kill_feed_player_marker.png` (green triangle `▸` in front of the Player's name) | 0.7332, 0.1694, 0.0070, 0.0125 | 0.6836, 0.0903, 0.3164, 0.2431 | neutral | The Player's name is not pink. It is green (HSV about H 67, S 133, V 207) with a `▸` in front. Squad names are a paler lime green (H 49, S 87, V 250), enemies are salmon red. The marker is tiny, so it must be combined with the colour test and the row position. The entry type is in the icon between the names: weapon = kill, double chevron = knockdown, skull = finished a downed opponent, X = died (bleed-out or squad wipe). |
| End emblems, colour masks | `end_victory_mask.png`, `end_defeat_mask.png` | as the emblems | as the emblems | neutral | Binary masks of the gold (H 20-36) and red (H <= 18 or >= 170) emblem pixels. Match them against the same colour mask of the frame. Recommended over grayscale, see Surprises. |
| Kill counter flash (recommended addition) | `kill_counter_flash.png` (skull with tick, green while flashing) | 0.9430, 0.0569, 0.0164, 0.0278 | same band as the in-match HUD | neutral | The personal "confirmed kills" counter in the counter bar turns green with a green `▲` for about 0.6 s whenever a kill is credited to the Player. Locate the skull by grayscale shape (score > 0.7), then require most of its bright pixels to be green (H 35–85, S > 50). Clean on 5 of 6 test clips. It fails on bright orange backgrounds where the translucent HUD washes out. |
| Spectating (coverage only) | `spectate_label_de.png` ("BEOBACHTE") | 0.4297, 0.7403, 0.1406, 0.0431 | 0.414, 0.722, 0.172, 0.083 | German only | Not a Game Event. Used to measure deaths. |

## Answers to the open questions

**Does the Kill Marker appear only when the Player finishes an opponent, or also on a knockdown?** Also on a knockdown. The red X looks the same and animates the same way on a knockdown, on finishing a downed opponent and on an outright kill (`kill_knock-then-finish_1105-2236` shows both within 0.8 s; `knock_squad-finishes_1108-2157` shows a knockdown that the Player never finishes). A Kill Marker alone therefore over-counts Kills.

**Is each Cue language-neutral, or does it need a template per language?** All chosen Cues are icons, shapes or colours and should be language-neutral: the counter bar icons, both end emblems, the Kill Marker, the kill counter skull and the `▸` marker. The texts next to them ("SIEG", "SQUAD ELIMINIERT", "BEOBACHTE", "KILL BESTÄTIGT") would need a template per language, so they were not chosen. This is not verified on English footage yet, because there is none.

## Missing recordings for the Player

1. English game language: at least one full Match with a victory or a defeat, several Kills and a death with spectating. Needed for ticket 07 and to confirm that the emblems and the counter bar are the same in English.
2. A Kill while a Jammer is active (the Player kills an opponent while "Störsender in der Nähe" is shown). The samples contain three Jammer periods, but no Kill during them.
3. A second 16:9 resolution, for example 1920×1080, with a few Kills and a Match end. Needed for ticket 07.
4. A game exit in the middle of a Match (close the game while in a Match). Needed for ticket 05.
5. Nice to have: a defeat where the Player is still alive until the squad is wiped, and a Match that is left early through the menu, to see which screens appear.

Victory is covered (3 victories in the samples), so no extra victory recording is needed.

## Surprises that affect tickets 02–08

1. **The Kill Marker also shows on a knockdown** (see the answer above). Ticket 02 must not emit a `kill` from the Kill Marker alone. Recommended rule for 02 and 03: emit `kill` when the kill counter flash Cue fires, because it only fires when the counter goes up. As an alternative, emit it when a Kill Marker is followed within about 1 s by a Player Kill Feed entry whose icon is a weapon or a skull, not a chevron. A Jammer hides both the Kill Feed and the counter bar, so the spec rule "with a Jammer the Kill Marker alone counts" would also count knockdowns. The Player needs to decide this.
2. **The game credits the Player with kills he did not finish.** When the Player knocks an opponent and a Squad member finishes him, or the opponent dies in a squad wipe, the Player gets "KILL BESTÄTIGT" and his kill counter goes up (`knock_squad-finishes`, `squad-kill-wipes-players-knock`). By the glossary these are not Kills, so the fixtures expect no `kill` there. The Player should confirm this. If he wants them counted, the kill counter flash becomes the only Kill Cue, which is simpler.
3. **The Player's name in the Kill Feed is green with a `▸`, not pink.** Pink appears only on the Player's badge in the squad list. Squad names are a paler green, so the colour test must be tight.
4. **A Jammer hides the whole counter bar**, and that bar is also the in-match HUD Cue. Jammers last 30–60 s. Ticket 04's `hud_lost` timeout must be longer than that (I suggest 120 s), or the Jammer panel must count as "in match". The minimap also shows noise ("KEIN SIGNAL"), which could serve as a Jammer Cue.
5. **The in-match HUD Cue moves.** The counter bar is right-aligned and holds 2 to 4 counters (helicopter, squads, players, kills, spectators). Cue regions in tickets 02 and 07 need a search band, not a fixed spot. The counter bar stays visible while spectating (without the kill counter), which fits the rule that death does not end the Match.
6. **The defeat screen is short and transparent.** The red emblem shows for about 2 s over the live scene, and grayscale matching scores only 0.5–0.76 on some samples. A colour mask of the emblem (`end_defeat_mask.png`, `end_victory_mask.png`) scored 0.89–1.0 on every end screen I checked and 0.0 on gameplay. Use colour masks for both end Cues.
7. **Not every recording ends with a result.** 10 of 25 Matches end before the end screen, because the Player leaves while spectating. The live app will see the same when the Player quits to the menu, so `hud_lost` with `result: unknown` will be common, not rare.
8. **Other game modes:** `2026-11-12 21-16-56` is not REDSEC. None of the Cues fire there, which is correct for the MVP. Ticket 04 should not expect Matches from other modes.
9. **The Kill Marker is short:** 0.2–0.4 s. At 5 checks per second it is seen on one or two checks. Ticket 02 should use 10 checks per second and K = 1 for the Kill Marker, with the confirmation step from item 1 guarding against flicker.
10. The fixture clips are re-encoded at 30 fps, so the replay Frame Source must sample by timestamp, not by frame count.

## Fixtures

Clips are in `fixtures/clips/`, each with a sibling `.expected.json` (source recording and start time, game language, expected Game Events with offsets in seconds from clip start, notes).

The clips are re-encoded, not cut with `-c copy`. The source is 40 Mbit/s at 60 fps (about 5 MB per second), so a lossless cut of the needed seconds would have been far over the size budget, and keyframes are 2.5–4 s apart. The clips are libx264 CRF 26, 30 fps, 2560×1440, without audio. All Cues were re-checked on the re-encoded clips and still match.

| Clip | Source (start s) | Expected Game Events (offset s) | Covers |
|---|---|---|---|
| `kill_direct_1108-2157` | 2026-11-08 21-57-29 (511) | match_started 0.0, kill 1.7 | Player Kill, outright |
| `kill_finish-downed_1105-2236` | 2026-11-05 22-36-16 (132.5) | match_started 0.0, kill 1.9 | Player finishes a downed opponent |
| `kill_knock-then-finish_1105-2236` | 2026-11-05 22-36-16 (232) | match_started 0.0, kill 2.0 | knockdown Kill Marker, then the finishing Kill Marker; one kill |
| `knock_squad-finishes_1108-2157` | 2026-11-08 21-57-29 (88) | match_started 0.0 | Player knocks, Squad finishes; no kill |
| `squad-kill-wipes-players-knock_1108-2157` | 2026-11-08 21-57-29 (103.5) | match_started 0.0 | Squad kill; no kill |
| `match-start_1106-2253` | 2026-11-06 22-53-38 (15) | match_started 6.2 | Match start after the helicopter intro |
| `victory_1108-2157` | 2026-11-08 21-57-29 (707) | match_started 0.0, match_ended 3.3 victory | victory |
| `defeat_1108-2311` | 2026-11-08 23-11-06 (702.5) | match_started 0.0, match_ended 2.5 defeat | defeat |
| `death-spectate_1106-2253` | 2026-11-06 22-53-38 (1098) | match_started 0.0 | death followed by spectating; the Match does not end |
| `jammer-start_1114-1211` | 2026-11-14 12-11-37 (649) | match_started 0.0 | a Jammer starts, HUD and Kill Feed vanish; the Match does not end |

The clips total about 96 MB.

`match_started` at offset 0.0 means the in-match HUD is already visible on the first frame, so a fresh Match Detector starts the Match there. `match_ended` uses `reason: end_screen` for an end recognised from the end-of-match screen. The spec only names the fallback reasons, so ticket 04 should confirm this value.

## Addendum: Score Popup, Kill Badge and Knockdown Badge

Found after the first pass, decided with the Player:

- Just below the crosshair, a **Score Popup** shows one icon per scoring action plus a running point total (around x 0.32–0.50, y 0.60–0.67 of a 2560×1440 frame; the row grows to the left as icons are added, so search a band, not a fixed spot).
- **Knockdown Badge:** white skull with a down arrow. **Kill Badge:** white skull with a tick. Each icon first appears as a short glitchy square (~0.1–0.2 s) and then settles.
- Correction (found in ticket 02): the Kill Badge also appears when a Squad member finishes the Player's knockdown, labelled "KILL BESTÄTIGT" with 50 points and without a Kill Marker before it. A Kill is therefore a Kill Badge within about 1 s after a Kill Marker.
- The Score Popup stays visible under a Jammer (`2026-11-19 20-47-23` at about 1:50: Knockdown Badge, then Kill Badge, while the counter bar is gone). Fixture: `fixtures/clips/kill_jammer_1119-2047`.
- Decision: the Kill Badge is the primary Kill Cue. The Kill Marker is only a helper signal, the Kill Feed is not used (its colours depend on game settings), and in REDSEC the kill counter flash is a fallback for a missed Kill Badge. No template for the badges exists yet; ticket 02 cuts it.
- English 1920×1080 REDSEC recordings (MP4, third-party gameplay) were added to `samples/` for ticket 07.

## Addendum: Armour Plates (ticket MP-C290CA170DB7)

The Player's armour in REDSEC is a bar of up to two purple blocks above the green health bar, in the Player's row at the bottom left (the last row of the squad list, always directly above the item counters). The blocks and the bar are matched by colour share, no templates. All regions are fractions of a 2560×1440 frame of the own recordings (German); measured at 10 checks per second with the fixture clips.

| Cue | Region (x, y, w, h) | Colour band (HSV, OpenCV units) | Threshold |
|---|---|---|---|
| Left plate block | 0.2640, 0.9140, 0.0400, 0.0055 | H 133–152, S 80–255, V 120–255 | share ≥ 0.4 |
| Right plate block | 0.3130, 0.9140, 0.0400, 0.0055 | as the left block | share ≥ 0.4 |
| Health bar (plate bar on screen?) | 0.2640, 0.9255, 0.0890, 0.0055 | H 55–72, S 140–255, V 140–255 | share ≥ 0.03 |

Bar geometry in pixels at 2560×1440: purple bar y ≈ 1316–1325, blocks x ≈ 672–788 and 797–911 with a ≈ 7 px gap; green bar y ≈ 1332–1341. K = 3 for the plate value (the first value is only learned; a change needs 3 consecutive checks), no K for the health check itself.

Measured shares per state (source clip and time):

- **Two plates (both blocks filled):** `kill_direct_1108-2157` at 2.0 s, `jammer-start_1114-1211` throughout, `victory_1108-2157` at 0–1.5 s: both blocks 1.000.
- **One plate (left filled, right grey):** `kill_then-wipe-credit_1105-2139` at 3.0 s, `knock_squad-finishes_1108-2157` at 0–4.8 s: left 1.000, right 0.000.
- **Zero plates (both grey, health bar visible):** `kill_jammer_1119-2047` at 2.0 s (both 0.000, health 0.491), `defeat_1108-2311` after 0.4 s.
- **Empty block share:** at most 0.003 in every clip; filled blocks 1.000, so the threshold 0.4 sits in a wide gap. A partly drained block over a bright orange background reads ≈ 0.46 (`kill_knock-then-finish_1105-2236` at 0.9–1.1 s), so 0.4 counts it as present; below ≈ 0.4 a plate reads as empty.
- **Colour variation:** over bright backgrounds the purple loses saturation down to ≈ 120 (`kill_finish-downed_1105-2236` at 1.3 s, hue 140–147), which is why the band starts at S 80. The health green measures H 60–70 (not the 60–63 of one clip alone).
- **No HUD:** `death-spectate_1106-2253` throughout (the knocked-down state hides the whole panel: all shares 0.000), `defeat_1108-2311` after 0.9 s (death screen), and a dead Player's row shows grey bars (share 0.000). The health bar is the check: ≤ 0.015 while hidden, ≥ 0.05 while shown (it drops to 0.05 on a heavy hit in `kill_direct_1108-2157`); the threshold 0.03 sits in that measured gap, so a bar on its last health sliver still reads as visible and a hidden HUD never does.
- **Jammer:** the squad panel stays visible under a Jammer (`jammer-start_1114-1211`, `kill_jammer_1119-2047`); only the counter bar and Kill Feed vanish. `kill_jammer_1119-2047` at 0.7–1.0 s shows the health bar re-rendering (0.004–0.015) while the plates are already gone.

Transitions found in the clips (the `.expected.json` were updated after looking at the frames): `kill_jammer_1119-2047` plates_zero at ≈ 1.1 s (2 → 0 under fire), `kill_knock-then-finish_1105-2236` plates_one at ≈ 0.9 s, `knock_scope-no-marker_1125-2228` plates_one at ≈ 1.8 s, `knock_squad-finishes_1108-2157` plates_zero at ≈ 5.2 s (health stays ≈ 92 %). `defeat_1108-2311` shows 1 → 0 at 0.2–0.4 s, before the first value could be learned, so it sends nothing.

Native 1920×1080 measurement (third-party English recordings, `fixtures/clips/en_*.mkv`, source: the 1920×1080 59.94 fps MP4 uploads named in their `.expected.json`; measured per second, blocks at the bar's own position x 304–392 and 398–486, y 984–996, health bar x 304–486, y 998–1008):

| State | Source and time | Left block | Right block | Health bar (pale band) |
|---|---|---|---|---|
| Two plates | `en_knock-then-kill_redsec-en2` at 2.0–3.0 s | 0.82–0.83 | 0.81–0.82 | 0.71–0.80 |
| Two plates | `en_squad-credit_redsec-en2` at 4.0 s | 0.81 | 0.77 | 0.48 |
| One plate (left partly drained, right empty) | `en_match-start_redsec-en2` at 6–8 s | 0.56–0.66 | 0.00 | 0.33–0.69 |
| Zero plates / dead | `en_victory_redsec-en1` at ≥ 2 s (spectating, grey bars) | 0.00 | 0.00 | 0.00 |
| HUD gone | `en_defeat_redsec-en2` at ≥ 3 s (death screen) | 0.00 | 0.00 | 0.00 |
| HUD gone | `en_match-start_redsec-en2` at 0–5 s (intro, smoke) | 0.00 | 0.00 | ≤ 0.005 |

Block shares there use the same purple band as the own recordings (the blocks match it at their own position, H 140–150). The health bar is a pale green: core pixels H 48–59, edge pixels down to ≈ 100, S 25–90, V 235–253 (an earlier measurement of V 190–226 was wrong; the band H 40–100, S 25–90, V 150–255 was taken from these pixels). Its saturation is far below the vivid green of the German recordings (S 163–238), so each layout gets its own band and the detector reads both: visible when either health bar shows, a block counts when its purple share in either layout clears 0.4.

The squad panel sits at relative x 0.158–0.253 in these clips, not at the 0.2625–0.356 of the own 2560×1440 recordings (the frames are full-size 16:9, no pillarbox), so each pair of cue regions reads 0.000 in the other layout's frames: the native regions in every German clip and the own regions in every `en_*` clip (measured at every documented state above), and the vivid green band reads 0.00 on the `en_*` clips. The hidden/shown gap holds for both checks: ≤ 0.015 vivid and ≤ 0.005 pale while hidden, ≥ 0.05 vivid and ≥ 0.33 pale while shown, so the threshold 0.03 applies to both. The `en_*` clips therefore only learn their first value and send no plate event (their `.expected.json` contain none). Whether a user's own 1920×1080 game places the panel like the own recordings (proportional, as `Clip_at_1920x1080_yields_the_same_Game_Events` assumes) or like these uploads could not be told from third-party footage; the dual read covers both.

Test material: `fixtures/plates/plates-two.png`, `plates-one.png`, `plates-zero.png` — the plate and health bars only, no Player name, cut from `kill_direct_1108-2157` at 2 s, `kill_then-wipe-credit_1105-2139` at 3 s and `kill_jammer_1119-2047` at 2 s. For the native layout: `fixtures/plates/en-plates-two.png` and `en-plates-one.png`, cut at the panel position from `en_knock-then-kill_redsec-en2` at 2.5 s and `en_match-start_redsec-en2` at 7 s. No `en_*` frame shows zero plates with the health bar visible (the scan over every second of all five clips found none), so the test composites its zero state from the measured grey right block of `en-plates-one.png` onto the left one.

Gaps and limits:

- No clip (German or English) shows a confirmed 0 → 1 or 1 → 2 change inside a running Match; those directions are only covered synthetically (`PlateDetectionTests`).
- Grey blocks mean "empty" (seen on a living Player in `kill_jammer_1119-2047`); whether the downed state also greys them could not be told, because the knocked-down Player has no panel at all.
- While spectating, the Player's own row keeps grey bars and the count pauses at the first spectate-label check. Outside the German game language there is no label template (`fixtures/cues/en/spectate_label.png` does not exist, like for the death event), so neither the pause nor the re-learning of the values after spectating happens: plates of the spectated Squad member may be read, and after a redeploy a new value may be sent as a change, because the health bar check only drops the tally and lets the last confirmed value stay. Evidence: `en_victory_redsec-en1` from 2 s on shows grey bars with shares of 0.00 while the Player spectates, so nothing is read there; one 2 s clip, though, does not prove a reliable feature in its place. That clip shows the text "SPECTATING" and is a possible source for such a template later.
- No Jammer state is documented for the `en_*` clips; the Jammer behaviour above is measured on the German clips only.

## Addendum: Health level (ticket MP-48487FA6F3FF)

The green health bar under the plate blocks is also the fill readout, not just the plate bar's visibility check. Its fill is measured column-wise over the bar's whole width: a column counts as green once at least 3 of its rows fall in the layout's green band, and the fill is the run of green columns from the bar's left edge rightwards, a gap of up to 3 columns tolerated within it. The result is a whole percent. The reading is null (unreadable, the last level stays) when nothing green sits at the bar's left edge or when green shows beyond the run — a covered bar or the scene matching the band. The layout with the higher health bar share (`HealthBar` vs `HealthBarNative`) is tried first, falling back to the other layout when it does not read cleanly; the regions are wider than the visibility checks:

| Cue | Region at (x, y, w, h) | Band |
|---|---|---|
| `HealthLevel` | 672, 1332, 240, 10 (2560×1440, the plate blocks' width) | the vivid `HealthGreen` band |
| `HealthLevelNative` | 304, 998, 182, 10 (native 1920×1080 layout) | the pale `HealthGreenPale` band |

The level confirms with K = 3 consecutive checks like the plate value (the first level of a Match is only learned; both counters reset at the spectate label's first check, at death and at the Match start — the two spectate and death resets need the German game language, because there is no English spectate-label template, see the plate limits above): full at 80 % and above, middle from 25 %, critical below; a confirmed change sends `health_full`, `health_middle` or `health_critical` with `data.health` as a whole percent.

Measured on the fixture clips at 10 checks per second:

- **Full:** most clips read 95-100 % (`kill_direct_1108-2157`, `knock_squad-finishes_1108-2157` at 89 %, `kill_then-wipe-credit_1105-2139`), so a confirmed level there is always full and no health event is sent (their `.expected.json` contain none).
- **Around half:** `kill_jammer_1119-2047` reads a steady 48 % (middle) from 1.4 s on after the bar re-renders (0.7-1.3 s, share 0.004-0.19); its one full check at 0 s is too short to confirm, so 48 % is the learned first value and no event is sent either.
- **Dips that must not confirm:** `defeat_1108-2311` falls 95 → 73 → 52 % in the 0.3 s before the death screen (one check each), `kill_then-wipe-credit_1105-2139` reads 60 % once at 0.1 s, `kill_direct_1108-2157` reads 5 % and 7 % once at 3.0 and 3.2 s while the bar re-renders: K = 3 drops all of them.
- **Unreadable while re-rendering:** the bar over a bright scene or mid-animation reads no clean run (`knock_squad-finishes_1108-2157` at 2.5-4.3 s with share 0.25-0.49, `kill_finish-downed_1105-2236` at 0.9-2.2 s), so it never fakes a change.
- **Fixtures:** `plates-two.png` reads 100 %, `plates-one.png` about 90 %, `plates-zero.png` 48 %.

The pale native bar reads 97-100 % whenever it reads cleanly on the `en_*` clips; over busy scenes the pale band also matches background pixels, which the beyond-the-run rule rejects as unreadable. The `en_*` clips therefore send no health event, like their plate events. Limits: a bar in another colour than green (low health may recolour it) reads as unreadable, and `health_critical` would stay out; there is no hysteresis at the 80 % and 25 % borders, so health oscillating around a border sends one event per crossing.

## Addendum: Plates and health on the recordings of 2026-12-22 and 2026-12-23

Eight REDSEC recordings (2560×1440, German, about 41,500 checks at 10 per second) replace parts of the two addenda above. With the old bands about 20 % of the checks with a visible bar had no clean health reading, and some full bars read as critical.

- **The bar is translucent.** Over sand, walls and fire the green shifts to hue 46-74 (0.1st to 100th percentile) with saturation down to about 100; the band is now H 40-78, S ≥ 85, V ≥ 140. Before, only the part over a dark scene matched, so a full bar could read 13-22 %.
- **The bar is not always green.** It is white while healing (S ≤ 60, V ≥ 235) and pulses between salmon (H 172-10, S 60-175, V ≥ 225) and white at critical health. The health just lost shows for a moment as a darker red segment right of the fill and is not part of it.
- **Fill reading.** A column is filled when most of its core rows (the middle 60 % of the bar's height) match; the frame drawn around a critical bar stays out. When the strip between plates and health bar (`HealthGap`, y 1326-1330) has the bar's colour along the fill, it is the scene and nothing is read.
- **Plates.** They are read whenever the health bar reads, in any colour. A damaged plate drains to the left and stays partly filled, and a new plate adds to the rest (28 % left, then 1 plate and 25 %), so a block counts from a share of 0.015: empty blocks measure at most 0.005, the last slivers 0.02-0.05. The former threshold 0.4 reported a damaged plate as gone.
- **Native layout.** Its regions lie on the minimap of the usual layout, which gave readings such as 2 % while the usual bar was white. Once the usual bar was read for 3 consecutive checks, the native regions are ignored until the Match ends.
- **Result.** About 0.5 % of the checks with a visible bar are unreadable, almost all of them single checks in the middle of an animation.

## Addendum: Plates and health re-evaluated, native layout (ticket MP-462240FCC5A5, 2026-12-26)

This addendum has two parts: the recordings in `samples/` (not under version control) and, below, the 17 clips in `fixtures/clips`.

### The recordings in `samples/`

The following measurements were recorded by the preceding implementation. They could not be independently verified in the 2026-12-26 rework: `samples/` was absent from the isolated worktree and `MATCHPULSE_SAMPLES` was unset. In particular, the full-recording evaluation and its claimed results remain unverified for this handoff; the existing clips and snippets do not establish that every new recording is free of missed or false transitions.

All 28 recordings were run through the Match Detector at 10 checks per second (see "Evaluating recordings" below): 11 new ones of 2026-12-25 and 26, the 8 of 2026-12-22 and 23, the 6 of 2026-11-26 and the 3 uploads in `samples/peter`. All are 16:9 with the German HUD at 60 fps, 2560×1440 except one upload at 1920×1080. For the December recordings and the uploads every plate and health change was compared with the picture 0.3 s before to 0.2 s after it, as were the unread and jumping checks.

| Recordings | Wrong before | Cause | Now |
|---|---|---|---|
| all of 2026-12-25 and 26 with a redeploy (`2026-12-25 21-53-16` at 50.6 s, `22-15-51` at 355 s, `2026-12-26 00-15-48` at 91 s) | `plates_zero` followed by `plates_one` 0.5 s later, or 0 plates learned after a death and then `plates_one` | when the panel comes back, the health bar is full at once, but the plate row is missing or empty and fills 0.3-0.6 s later | no plates beside a bar of at least 95 % count only once the panel has been back for 1 s after an absence of 1 s or more; plates that are there, and none at half health after a revive, count at once. No event sent for these redeploys |
| 7 checks in the December recordings (`2026-12-25 22-15-51` at 294.5 s) | 1-6 % for a bar of 15-32 % | for about 0.1 s the fill turns from green to white as a bright grey (S 39-61, V 177-191), and only the salmon alarm frame at the bar's left edge matched | the grey fill is read when it follows such an edge. A real last sliver has a dark bar beside it (V up to 145) and still reads 1-2 % |
| the 3 uploads in `samples/peter` | health "critical" at 10-14 % and at most one plate for the whole Match | the shifted layout: the same panel 213 px (of 2560) further left, bar x 459-698. The usual regions saw only its right end | read in regions of its own, see below |
| the same | about half of each pulse at critical health unread | with these colour settings the bar is a saturated red (H 0-5, S 225-255, V 226-255) instead of salmon | read as a last resort, up to 35 % (the bar turns red at about a third). On the other 19 December recordings it matches 4 single checks |

**Finding the layout.** A bar counts only where it begins: until the layout is settled, nothing is read when the strip left of the region (`HealthBefore`, 16 px) has the bar's colour. The shifted layout is used after 3 consecutive checks with a bar of at least 25 % or a plate block of at least 40 %, and only while the usual bar is not on screen. If the usual bar shows for 3 checks after all, the shifted one was the minimap, and what was read there is withdrawn as for the native layout.

**Rework verification pending.** Provide the recordings inside the isolated worktree and repeat the 10 checks/s evaluation and visual comparison described below. The test's CSV alone cannot establish that every real transition was detected.

**What unread stretches are.** The panel is really hidden in the inventory, on the scoreboard, while knocked down, dead or spectating and during a redeploy. On the 19 December recordings of 2560×1440 the longest unread run with the bar on screen is a single check in a colour change.

Remaining limits:

- A value shown for fewer than 3 checks is not confirmed. When the Player is knocked down within 0.3 s, the last level before the panel disappears may be missing (`2026-12-25 21-53-16` at 42.3 s: 52 % for one check), and the Player State keeps the value before it until the panel is back.
- As the white of healing fades to green, a bar can read too low for one check (100 % as 7 %, `2026-12-25 22-15-51` at 194.3 s).
- Other panel positions, as a different HUD or minimap size may give, are not known and not read. In the shifted layout no English recording was available.

### The clips in `fixtures/clips`

These are 12 German clips at 2560×1440 and 5 English ones at 1920×1080 (113.6 s, 1,136 checks at 10 per second; the German ones again scaled to 1920×1080, 776 checks). For every check the evaluation logged the fill, the plate shares of both layouts, the Game Events and the Player State.

**Usual layout:** no wrong, missed or stuck value on the German clips, and the same readings at both sizes (fill within 2 points). All failures were in the reading of the native 1920×1080 layout, which also runs on German recordings until the usual bar has been read for 3 checks.

| Clip (time) | Before | Cause | Now |
|---|---|---|---|
| `death-spectate_1106-2253` (0.7-0.9 s) | Player State "critical" with no bar on screen | a speck of the minimap read as a 2 % native bar | nothing until the death |
| `match-start_1106-2253` (4.1-4.4 s) | 100 % and no plates read, a false state if the Match already runs | sky in the pale green of the native bar | rejected as scene |
| `en_match-start_redsec-en2` (from 6.8 s) | plates known, health never | over a bright scene the bar is near-white, saturation below the band's 25 | full, 26 of 26 checks from 7.4 s |
| `en_defeat_redsec-en2` (0-2.6 s) | critical bar (16 %) never read | it pulses between white and salmon, neither was looked for | `health_critical` when it follows a full bar |
| the same | (hidden by the bar not being read) | the frame around the critical bar tints the empty blocks purple, shares 0.24 and 0.12 | 0 plates |

A state read from the minimap also stayed after the usual layout was settled, until new values were learned. It is now withdrawn (plates and health unknown) at that moment.

Rules of the native layout now:

- **Layout shown first.** It is used after 3 consecutive checks with a plate block filled to at least 40 % or a bar of at least 25 %. A Match watched from critical health without plates therefore reads nothing in this layout until one of them shows.
- **Colours.** Pale green or near-white (S ≤ 40, V ≥ 225). Once the layout is shown also salmon (H 170-10, S ≤ 190, V ≥ 212), for a fill below 25 % only; measured H 172-6, S 28-187, V ≥ 214.
- **Scene check.** `HealthGapNative` (x 304-486, y 1011-1016) below the bar: when it has the bar's colour along the fill, the fill is not read. Sky scores 0.95-1.0, a white screen 1.0. A real bar over a bright sky reaches 1.0 as well (`en_match-start_redsec-en2` at 6.4-7.2 s): its health is then unread, its plates still are.
- **Plates.** A block counts by its filled columns (most core rows purple) instead of its share of purple pixels: 0.70-1.0 for filled blocks, at most 0.034, for single checks, under the critical frame.

Remaining limits: healing and a damaged plate are not on any clip of the native layout; the English clips have no spectate label (see above); in `en_squad-credit_redsec-en2` about half of the checks have no clean fill, because camera movement and compression smear the bar.

### Evaluating recordings

`SampleRecordingTests` runs whole recordings through the Match Detector at 10 checks per second. It does nothing unless `MATCHPULSE_SAMPLES` names their folder, and it contacts no Event Sink. In PowerShell, after a build:

```
$env:MATCHPULSE_SAMPLES = "<folder with the .mkv, .mp4 and .webm files>"
$env:MATCHPULSE_SAMPLES_FILES = "2026-12-*"    # optional, default: all; subfolders are not searched
$env:MATCHPULSE_SAMPLES_LANGUAGE = "de"        # optional, default: de
dotnet test MatchPulse.slnx --no-build --filter "FullyQualifiedName~SampleRecordingTests" --logger "console;verbosity=detailed"
```

It prints per recording the size, the Game Events, the Player States and every stretch of 1 s or more without a health reading. A CSV per recording in `TestResults/samples` under the test's output folder holds every check: plates and health as read from that frame alone, the Game Events and the Player State. The test does not judge the values: a jump in the CSV, an event without a change on screen or a long unread stretch has to be looked up in the video at that second. Unread also covers no Match, a hidden panel, death and spectating.

Checked on the 5 English clips: it shows the limits above, for example 20 of 45 checks with a health reading in `en_squad-credit_redsec-en2`, and nothing read in `en_defeat_redsec-en2` on its own, because it starts at critical health without plates.
