using OpenCvSharp;

namespace MatchPulse;

/// <summary>
/// A Cue definition. <see cref="SearchRegion"/> is relative to the frame (x, y, w, h as fractions).
/// <see cref="Template"/> is a file in the <c>cues</c> folder (copied from <c>fixtures/cues</c>), cut at 2560x1440.
/// A text Cue puts its per-language templates in <c>cues/&lt;language&gt;/</c>; a language-neutral Cue has one template in <c>cues/</c>.
/// The Cue counts as seen after <see cref="K"/> consecutive matching checks.
/// </summary>
public sealed record Cue(string Name, string Template, Rect2d SearchRegion, double Threshold, int K)
{
    /// <summary>Kill Badge in the Score Popup. The Knockdown Badge scores at most ~0.75 against it.</summary>
    public static readonly Cue KillBadge = new("kill_badge", "kill_badge.png", new Rect2d(0.30, 0.62, 0.20, 0.06), 0.8, 2);

    /// <summary>Kill Badge outside REDSEC (multiplayer): a skull without the tick, scoring 0.96-0.99 on own kills.
    /// It also matches the REDSEC Knockdown Badge, so it is used only while no Match runs.</summary>
    public static readonly Cue KillBadgePlain = new("kill_badge_plain", "kill_badge_plain.png", new Rect2d(0.30, 0.62, 0.20, 0.06), 0.8, 2);

    /// <summary>Knockdown Badge (skull with a down arrow) in the Score Popup, REDSEC. The Kill Badge scores at most ~0.75 against it;
    /// in multiplayer the plain kill skull scores ~0.87, so it is used only inside a Match.</summary>
    public static readonly Cue KnockdownBadge = new("knockdown_badge", "knockdown_badge.png", new Rect2d(0.30, 0.62, 0.20, 0.06), 0.8, 2);

    /// <summary>"BEOBACHTE" label while the Player spectates after being eliminated (REDSEC). A text Cue: one template per game language.</summary>
    public static readonly Cue Spectating = new("spectating", "spectate_label.png", new Rect2d(0.414, 0.722, 0.172, 0.083), 0.7, 3);

    /// <summary>X around the crosshair (red by default, colour set in the game), matched as a colour mask at 4 scales.
    /// Shown on knockdowns too, so it only gates the Kill Badge. Kill Markers score 0.43-0.71 on the fixtures, other frames at most 0.30.</summary>
    public static readonly Cue KillMarker = new("kill_marker", "kill_marker_mask.png", new Rect2d(0.4531, 0.4167, 0.0938, 0.1667), 0.37, 1);

    /// <summary>REDSEC kill counter skull in the counter bar, located by shape; it counts only while it flashes green.</summary>
    public static readonly Cue KillCounterFlash = new("kill_counter_flash", "kill_counter_flash.png", new Rect2d(0.742, 0.042, 0.258, 0.059), 0.7, 2);

    /// <summary>Squads icon at the left of the counter bar. The bar is right-aligned and grows, so the icon is searched in a band.</summary>
    public static readonly Cue InMatchHud = new("in_match_hud", "in_match_hud.png", new Rect2d(0.742, 0.042, 0.258, 0.059), 0.7, 5);

    /// <summary>Gold laurel emblem of the victory screen, matched as a gold mask.</summary>
    public static readonly Cue EndVictory = new("end_victory", "end_victory_mask.png", new Rect2d(0.4219, 0.1979, 0.1563, 0.2222), 0.8, 3);

    /// <summary>Red shield emblem of the defeat screen, matched as a red mask. It shows for only about 2 s.</summary>
    public static readonly Cue EndDefeat = new("end_defeat", "end_defeat_mask.png", new Rect2d(0.4375, 0.1528, 0.1250, 0.2778), 0.8, 3);

    /// <summary>Multiplayer: the Player's team score box at the left of the score bar (top centre). Its score changes, so it is
    /// matched as the share of team-blue pixels (<see cref="Threshold"/>), not by a template; with <see cref="MpScoreRed"/> it is the multiplayer in-match HUD.
    /// A one-digit score (Escalation) fills only 3-7 % of the box; REDSEC reaches 3 % in both boxes for at most 2 checks at 5/s, hence K = 10.</summary>
    public static readonly Cue MpScoreBlue = new("mp_score_blue", "", new Rect2d(0.3566, 0.0507, 0.0430, 0.0278), 0.03, 10);

    /// <summary>Multiplayer: the enemy team score box at the right of the score bar, matched as the share of team-red pixels.</summary>
    public static readonly Cue MpScoreRed = new("mp_score_red", "", new Rect2d(0.6000, 0.0507, 0.0438, 0.0278), 0.03, 10);

    /// <summary>Multiplayer: the outline of the score bar (box sides and the segment bars), for modes whose score boxes are grey
    /// and translucent (Annihilation / "Vernichtung"). Scored as the mean edge strength on the template's pixels over the mean of the
    /// whole region: bars score 2.5-5.7, REDSEC and menus at most 2.2.</summary>
    public static readonly Cue MpScoreBar = new("mp_score_bar", "mp_score_bar_edges.png", new Rect2d(0.34375, 0.030556, 0.3125, 0.061111), 2.5, 10);

    /// <summary>REDSEC: the left armour plate block of the Player's plate bar, bottom left above the health bar.
    /// A colour Cue with no template: scored as the share of plate-purple pixels (MatchDetector). Measured on the clips:
    /// a filled block 1.0, an empty grey block at most 0.005. A damaged plate drains to the left and still protects, so a block
    /// counts until it is empty: the last slivers measure 0.02-0.05 (samples of 2026-12-22 and 2026-12-23).</summary>
    public static readonly Cue PlatesLeft = new("plates_left", "", new Rect2d(0.2640, 0.9140, 0.0400, 0.0055), 0.015, 3);

    /// <inheritdoc cref="PlatesLeft"/>
    public static readonly Cue PlatesRight = new("plates_right", "", new Rect2d(0.3130, 0.9140, 0.0400, 0.0055), 0.015, 3);

    // The native 1920x1080 HUD layout (measured on the third-party uploads fixtures/clips/en_*, docs/poc/01-report.md):
    // the squad panel sits further left and its health bar is a paler green. MatchDetector
    // reads this layout only until the usual one is confirmed: in the usual one the minimap lies in these regions.

    /// <summary>REDSEC: the left armour plate block in the native 1920x1080 HUD layout, see <see cref="PlatesLeft"/>.
    /// A filled block scores 0.56-0.83 here (a partly drained one over a bright scene 0.56), an empty grey block 0.000.</summary>
    public static readonly Cue PlatesLeftNative = new("plates_left_native", "", new Rect2d(304 / 1920.0, 984 / 1080.0, 88 / 1920.0, 12 / 1080.0), 0.015, 3);

    /// <inheritdoc cref="PlatesLeftNative"/>
    public static readonly Cue PlatesRightNative = new("plates_right_native", "", new Rect2d(398 / 1920.0, 984 / 1080.0, 88 / 1920.0, 12 / 1080.0), 0.015, 3);

    /// <summary>REDSEC: the check that the plate bar is on screen in the native 1920x1080 layout. The bar is pale green
    /// there (its own band in MatchDetector): at most 0.005 while hidden, 0.33-0.80 while shown.</summary>
    public static readonly Cue HealthBarNative = new("health_bar_native", "", new Rect2d(304 / 1920.0, 998 / 1080.0, 182 / 1920.0, 10 / 1080.0), 0.03, 1);

    // The fill of the health bar is read column-wise over the bar's whole width (MatchDetector.FillLevel):
    // the filled columns from the bar's left edge rightwards, a small gap tolerated, more fill beyond it unreadable.

    /// <summary>REDSEC: the Player's whole health bar for reading its fill, x 672-911, y 1332-1341 at 2560x1440
    /// (the plate blocks' width). It is green, white while healing, and salmon or white at critical health. Scored by MatchDetector.FillLevel, not by its
    /// share; <see cref="Threshold"/> unused. A confirmed change needs K = 3 consecutive checks like the plate value.</summary>
    public static readonly Cue HealthLevel = new("health_level", "", new Rect2d(672 / 2560.0, 1332 / 1440.0, 240 / 2560.0, 10 / 1440.0), 0, 3);

    /// <summary>REDSEC: the strip between the plate blocks and the health bar, where the scene shows through. When it has the
    /// bar's colour along the fill, there is no bar but a scene of that colour.</summary>
    public static readonly Cue HealthGap = new("health_gap", "", new Rect2d(672 / 2560.0, 1326.5 / 1440.0, 240 / 2560.0, 4.5 / 1440.0), 0.5, 1);

    /// <summary>REDSEC: the strip just left of the health bar. A bar begins at its own left edge: when this has the bar's
    /// colour too, the region shows the end of a bar that begins further left (<see cref="HealthLevelShifted"/>).</summary>
    public static readonly Cue HealthBefore = new("health_before", "", new Rect2d(652 / 2560.0, 1332 / 1440.0, 16 / 2560.0, 10 / 1440.0), 0.5, 1);

    // The shifted layout: the same panel in the same size, height and colours, 213 px (of 2560) further left, beside a smaller
    // minimap. Health bar x 459-698, plate blocks x 459-576 and 580-699, measured on three uploads (docs/poc/01-report.md).
    const double Shift = 213 / 2560.0;
    static Cue Shifted(Cue cue) => cue with { Name = cue.Name + "_shifted", SearchRegion = cue.SearchRegion with { X = cue.SearchRegion.X - Shift } };

    /// <summary><see cref="PlatesLeft"/> in the shifted layout.</summary>
    public static readonly Cue PlatesLeftShifted = Shifted(PlatesLeft);

    /// <summary><see cref="PlatesRight"/> in the shifted layout.</summary>
    public static readonly Cue PlatesRightShifted = Shifted(PlatesRight);

    /// <summary><see cref="HealthLevel"/> in the shifted layout.</summary>
    public static readonly Cue HealthLevelShifted = Shifted(HealthLevel);

    /// <summary><see cref="HealthGap"/> in the shifted layout.</summary>
    public static readonly Cue HealthGapShifted = Shifted(HealthGap);

    /// <summary><see cref="HealthBefore"/> in the shifted layout.</summary>
    public static readonly Cue HealthBeforeShifted = Shifted(HealthBefore);

    /// <inheritdoc cref="HealthLevel"/> In the native 1920x1080 layout, x 304-486, y 998-1008, the paler green band and near-white.</summary>
    public static readonly Cue HealthLevelNative = new("health_level_native", "", new Rect2d(304 / 1920.0, 998 / 1080.0, 182 / 1920.0, 10 / 1080.0), 0, 3);

    /// <summary>REDSEC: the strip below the health bar of the native 1920x1080 layout, where the scene shows through, used like
    /// <see cref="HealthGap"/>. The one above the bar is only 2 px high there and blurs
    /// into it. Over sky it has the bar's pale green (0.95-1.0), over a white screen its near-white (1.0).</summary>
    public static readonly Cue HealthGapNative = new("health_gap_native", "", new Rect2d(304 / 1920.0, 1011.5 / 1080.0, 182 / 1920.0, 5.5 / 1080.0), 0.5, 1);

    /// <summary>Multiplayer: emblem of the banner at the end of a round, 2-3 s long. Its shape depends on the mode (Conquest: shield,
    /// Team Deathmatch: hexagon with a skull, Escalation: shield with a flag, Annihilation: shield with a burst), its colour on the result (blue "SIEG", red "NIEDERLAGE"), so both shapes are
    /// matched as a blue and as a red mask. Banners score 0.95-0.97; other frames at most 0.62 (all samples, REDSEC and rounds).</summary>
    public static readonly Cue MpEndShield = new("mp_end_shield", "mp_end_shield_mask.png", new Rect2d(0.4219, 0.1389, 0.1563, 0.2778), 0.8, 3);

    /// <inheritdoc cref="MpEndShield"/>
    public static readonly Cue MpEndHexagon = new("mp_end_hexagon", "mp_end_hexagon_mask.png", new Rect2d(0.4219, 0.1389, 0.1563, 0.2778), 0.8, 3);

    /// <inheritdoc cref="MpEndShield"/>
    public static readonly Cue MpEndFlag = new("mp_end_flag", "mp_end_flag_mask.png", new Rect2d(0.4219, 0.1389, 0.1563, 0.2778), 0.8, 3);

    /// <inheritdoc cref="MpEndShield"/>
    public static readonly Cue MpEndBurst = new("mp_end_burst", "mp_end_burst_mask.png", new Rect2d(0.4219, 0.1389, 0.1563, 0.2778), 0.8, 3);

    public const int ReferenceHeight = 1440;

    /// <summary>The template for <paramref name="language"/>, scaled from 2560x1440 to a 16:9 frame of the given size.</summary>
    public Mat LoadTemplate(Size frame, string language)
    {
        var cues = Path.Combine(AppContext.BaseDirectory, "cues");
        var path = Path.Combine(cues, language, Template);
        using var template = Cv2.ImRead(File.Exists(path) ? path : Path.Combine(cues, Template), ImreadModes.Grayscale);
        var scale = (double)frame.Height / ReferenceHeight;
        return template.Resize(new Size(Math.Round(template.Width * scale), Math.Round(template.Height * scale)), 0, 0, InterpolationFlags.Area);
    }

    /// <summary>True when a template exists for <paramref name="language"/> (or a language-neutral one).</summary>
    public bool HasTemplate(string language)
    {
        var cues = Path.Combine(AppContext.BaseDirectory, "cues");
        return File.Exists(Path.Combine(cues, language, Template)) || File.Exists(Path.Combine(cues, Template));
    }

    public Mat Crop(Mat frame) => new(frame, Region(frame.Size()));

    /// <summary>The search region in pixels of a frame of the given size.</summary>
    public Rect Region(Size frame) => Pixels(SearchRegion, frame);

    public static Rect Pixels(Rect2d region, Size frame) => new(
        (int)(region.X * frame.Width), (int)(region.Y * frame.Height),
        (int)(region.Width * frame.Width), (int)(region.Height * frame.Height));
}
