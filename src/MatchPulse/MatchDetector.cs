using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace MatchPulse;

/// <summary>
/// Takes timestamped frames and emits Game Events. No I/O; time comes from the frames only.
/// A Match starts when the in-match HUD is confirmed and ends on an end-of-match screen, or when the
/// in-match HUD has been absent for <c>hudLostAfter</c>. A REDSEC Match has the counter bar top right and ends on the
/// REDSEC end screen; a multiplayer Match (a round) has the score bar top centre and ends on the round's SIEG or
/// NIEDERLAGE banner. Inside a REDSEC Match it also reports the Player's knockdowns, death (spectating), the
/// confirmed changes of their armour plates (plates_zero, plates_one, plates_two) and the confirmed changes of
/// their health level (health_full, health_middle, health_critical).
/// Kills are reported everywhere; in multiplayer (inside a round or outside any Match, then without matchId) they
/// are found by the plain Kill Badge, which there also counts without a Kill Marker when it opens an empty Score
/// Popup, and again when it is redrawn after a Kill Marker (multi-kill).
/// </summary>
public sealed class MatchDetector
{
    readonly ILogger _log;
    readonly string _gameLanguage;
    readonly bool _useKillCounterFlash;
    Size _frameSize;
    Mat _killBadge = null!, _killBadgePlain = null!, _knockdownBadge = null!, _inMatchHud = null!, _endVictory = null!, _endDefeat = null!;
    Mat? _killCounter, _spectate;
    Mat[] _killMarker = [];
    readonly TimeSpan _hudLostAfter;

    // HSV bands of the colour mask Cues.
    readonly (Scalar, Scalar)[]? _killMarkerBands; // null: Kill Marker colour not distinct, a Kill Badge alone is a kill
    static readonly (Scalar, Scalar)[] VictoryGold = [(new(20, 91, 151), new(36, 255, 255))];
    static readonly (Scalar, Scalar)[] DefeatRed = [(new(0, 91, 151), new(18, 255, 255)), (new(170, 91, 151), new(180, 255, 255))];
    static readonly (Scalar, Scalar)[] TeamBlue = [(new(85, 80, 150), new(105, 255, 255))];
    static readonly (Scalar, Scalar)[] TeamRed = [(new(0, 80, 150), new(15, 255, 255)), (new(170, 80, 150), new(180, 255, 255))];
    // The armour plate blocks are purple and the health bar green; the bands are wide enough for the translucent
    // HUD over bright backgrounds (purple there loses saturation down to about 120) and far from grey and grass.
    static readonly (Scalar, Scalar)[] PlatesPurple = [(new(133, 80, 120), new(152, 255, 255))];
    // The translucent health bar takes on the scene behind it: hue 46-74 and saturation down to about 100 over sand, walls
    // and fire. It is white while the Player heals, and pulses between salmon and white at critical health. The darker red
    // of the health just lost, drawn right of the fill, stays below the salmon's brightness.
    static readonly (Scalar, Scalar)[] HealthGreen = [(new(40, 85, 140), new(78, 255, 255))];
    static readonly (Scalar, Scalar)[] HealthWhite = [(new(0, 0, 235), new(180, 60, 255))];
    static readonly (Scalar, Scalar)[] HealthSalmon = [(new(0, 60, 225), new(10, 175, 255)), (new(172, 60, 225), new(180, 175, 255))];
    // With other colour settings the critical bar is a saturated red (hue 0-5, saturation 225-255, value 226-255; the health
    // just lost beside it at most 122). Fire has that colour too, so it is looked for last and only as a critical bar's length:
    // the bar turns red at about a third.
    static readonly (Scalar, Scalar)[] HealthRed = [(new(0, 60, 225), new(10, 255, 255)), (new(172, 60, 225), new(180, 255, 255))];
    const int RedPercent = 35;
    // For about 0.1 s, as the bar turns critical, its fill is a bright grey between green and white (saturation 39-61, value
    // 177-191), while the alarm frame around it is salmon at the bar's left edge and reads as 1-6 %. Beside a real last
    // sliver the bar is dark (value up to 145). Looked for only beside such an edge.
    static readonly (Scalar, Scalar)[] HealthTurning = [(new(0, 0, 165), new(180, 100, 255))];
    const int SliverPercent = 6;
    // The health bar of the native 1920x1080 HUD layout (the en_* uploads) is a pale green, its saturation far below
    // the vivid green of the own recordings; the purple blocks match the same band in both layouts.
    static readonly (Scalar, Scalar)[] HealthGreenPale = [(new(40, 25, 150), new(100, 90, 255))];
    // It washes out to a near-white over a bright scene and is white at critical health. The bands do not overlap, so
    // ColourShare counts each pixel once.
    static readonly (Scalar, Scalar)[] HealthNative =
        [.. HealthGreenPale, (new(0, 0, 225), new(39, 40, 255)), (new(40, 0, 225), new(100, 24, 255)), (new(101, 0, 225), new(180, 40, 255))];
    // At critical health it pulses between that white and a salmon stronger than the usual layout's (en_defeat_redsec-en2:
    // hue 172-6, saturation 28-187, value 214 and up; the empty part of the bar stays darker). Also without overlap.
    static readonly (Scalar, Scalar)[] HealthNativeCritical =
        [(new(0, 0, 212), new(10, 190, 255)), (new(170, 0, 212), new(180, 190, 255)), (new(11, 0, 225), new(169, 40, 255))];
    Mat[] _mpEndEmblems = [];
    Mat? _mpScoreBar;

    // Match state: no Match while _matchId is null.
    string? _matchId;
    bool _multiplayerMatch;
    bool Redsec => _matchId is not null && !_multiplayerMatch;
    int _sequence;
    DateTimeOffset _hudSeenAt;
    readonly Hysteresis _hud = new(Cue.InMatchHud.K);
    readonly Hysteresis _mpHud = new(Cue.MpScoreBlue.K);
    readonly Hysteresis _victory = new(Cue.EndVictory.K);
    readonly Hysteresis _defeat = new(Cue.EndDefeat.K);
    // The in-match HUD shows through the REDSEC end screen: no Match starts while it shows or shortly after
    // (2026-12-06 23:23:55: three Matches of 0.5 s after a victory).
    static readonly TimeSpan EndScreenQuiet = TimeSpan.FromSeconds(10);
    DateTimeOffset? _endScreenSeenAt;

    // Kill Badges currently confirmed in the Score Popup, and the runs of checks showing more or fewer than that.
    // Fewer must persist longer, so a badge missed on a bright background for a check or two is not counted again.
    const int KillBadgeReleaseChecks = 5;
    readonly BadgeTally _killBadges = new(Cue.KillBadge.K), _knockdownBadges = new(Cue.KnockdownBadge.K);
    int _kills; // the Player's kills in this Match (outside a Match: since the last one), sent as data.kills

    // A Knockdown Badge after a Kill Marker is held until that marker's window closes: when a Kill Badge takes the
    // same marker, the Score Popup only queued it behind the Kill Badge's credit (seen under a Jammer), so no knockdown.
    (DateTimeOffset At, DateTimeOffset KillMarker)? _pendingKnockdown;
    DateTimeOffset? _killBadgeAt; // the last Kill Badge, counted or not
    bool _knockdownBadgesSeenEmpty;

    // REDSEC: the Player's knockdown is the Player's kill, sent at that moment with the knockdown. The later Kill Badge
    // of that opponent (the Player finishing it, the Squad finishing it, or it bleeding out) then sends nothing.
    // An opponent revived meanwhile leaves its knockdown open, so it is forgotten after a while.
    // A kill by the Player while a knockdown is open is held for the Kill Marker window: killing an opponent outright
    // wipes its Squad, so when a Kill Badge credit without a Kill Marker follows (the knocked opponent dying in the
    // wipe), the held kill was another opponent and is sent, unless two knockdowns are open: then the Player finished
    // one and the other died in the wipe (2026-11-25 22-28-19 at 701 s). Otherwise it finished the knockdown.
    static readonly TimeSpan OpenKnockdownFor = TimeSpan.FromSeconds(60); // a knocked opponent was finished 34 s later
    readonly List<DateTimeOffset> _openKnockdowns = [];
    DateTimeOffset? _pendingFinish;

    // Death: the spectate label, once per elimination; it may flicker while the camera changes Squad members.
    static readonly TimeSpan DeathRearm = TimeSpan.FromSeconds(5);
    readonly Hysteresis _spectating = new(Cue.Spectating.K);
    bool _dead;
    DateTimeOffset _spectateSeenAt;

    // REDSEC: the Player's armour plates (0-2 blocks above the health bar) and the level of their health bar, read
    // column-wise over its width. Both stop at the spectate label's first check (while the Player spectates or is
    // dead) and are learned again afterwards; the first value is only learned and a change needs K consecutive checks
    // (Cue.PlatesLeft.K, Cue.HealthLevel.K). The plates are read only while the health bar is on screen. Only confirmed
    // changes are sent: plates_zero, plates_one or plates_two, and health_full, health_middle or health_critical
    // (>= 80 %, 25-79 %, < 25 %) with the measured health as a whole percent.
    readonly LevelTally<int> _plates = new(Cue.PlatesLeft.K);
    readonly LevelTally<string> _health = new(Cue.HealthLevel.K);
    // When the panel comes back after a redeploy, the health bar is full at once, but the plate row is missing or empty
    // and fills 0.3-0.6 s later (2026-12-25 21-53-16 at 50.6 s). So no plates beside a full bar only count once the panel
    // has been back for a while. At the start of a Match both appear together.
    static readonly TimeSpan PanelGone = TimeSpan.FromSeconds(1), PlatesFill = TimeSpan.FromSeconds(1);
    const int FreshFillPercent = 95;
    DateTimeOffset? _panelSeenAt;
    DateTimeOffset? _panelBackAt;
    // The usual layout and the shifted one, the same panel further left. Where the usual bar begins, the shifted one ends, so
    // until the layout is settled a bar only counts at the place where it begins.
    sealed record Panel(Cue PlatesLeft, Cue PlatesRight, Cue Level, Cue Gap, Cue Before);
    static readonly Panel Usual = new(Cue.PlatesLeft, Cue.PlatesRight, Cue.HealthLevel, Cue.HealthGap, Cue.HealthBefore);
    static readonly Panel Shifted = new(Cue.PlatesLeftShifted, Cue.PlatesRightShifted, Cue.HealthLevelShifted, Cue.HealthGapShifted, Cue.HealthBeforeShifted);
    // The shifted layout must show itself first, like the native one below: the minimap of the usual layout lies there.
    readonly Hysteresis _shiftedBar = new(Cue.HealthLevelShifted.K);
    bool _shiftedLayout;
    // The native 1920x1080 layout has its bars where the usual one has the minimap, whose colours can pass for a bar.
    // So once the usual layout's bar was read for K consecutive checks, the native one is ignored for the rest of the Match.
    readonly Hysteresis _usualBar = new(Cue.HealthLevel.K);
    bool _usualLayout, _otherRead; // _otherRead: something was read in the native or the shifted layout
    // Until then these layouts must show themselves first, for K consecutive checks: by a filled plate block or by a bar
    // of some length. A speck of the minimap at the bar's left edge (2 %, 2026-11-06 22-53-38) is neither.
    const double PlateShown = 0.4;
    const int FillShown = 25;
    readonly Hysteresis _nativeBar = new(Cue.HealthLevelNative.K);
    bool _nativeLayout;

    // A Kill Badge is a Kill only shortly after a Kill Marker, and each Kill Marker confirms at most one kill:
    // the Squad finishing the Player's knockdown, or a squad wipe killing it, adds a Kill Badge without one.
    // Measured: 0.4-0.6 s normally, 1.2 s when the Score Popup queues the Kill Badge behind a Knockdown Badge.
    static readonly TimeSpan KillMarkerWindow = TimeSpan.FromSeconds(1.5);
    // The Kill Marker shrinks to about a third while aiming down sights.
    static readonly double[] KillMarkerScales = [1.0, 0.7, 0.5, 0.35];
    bool _killMarkerVisible;

    // Multiplayer: an explosive kill shows no Kill Marker. A Kill Badge that opens an empty Score Popup is a kill on its
    // own there, if the popup was seen empty that long; a badge redrawn shortly after (a ribbon such as "VERGELTUNG"
    // covering it) is not, nor one already showing when watching starts.
    static readonly TimeSpan FreshPopupGap = TimeSpan.FromSeconds(1.5);
    DateTimeOffset? _noKillBadgeSince;
    DateTimeOffset _popupOpenedAt;
    readonly List<DateTimeOffset> _killMarkers = []; // not yet used for a kill; the newest one in the window is used first

    // REDSEC fallback for a missed Kill Badge: a kill counter flash after a Kill Marker is held
    // until the Kill Marker window closes and becomes a kill only if no Kill Badge was seen.
    readonly Hysteresis _flash = new(Cue.KillCounterFlash.K);
    (DateTimeOffset At, DateTimeOffset KillMarker)? _pendingFlash;
    DateTimeOffset? _badgeKillAt; // a kill counter flash this close to a Kill Badge kill belongs to it

    /// <summary>Diagnostic mode: a case where a Kill may have been missed, with the time of its Cue.
    /// <c>kill_badge_without_kill_marker</c> when a Kill Badge is not confirmed, <c>kill_marker_without_kill_badge</c> when a Kill Marker's window closes unused.</summary>
    public event Action<string, DateTimeOffset>? Unconfirmed;

    /// <summary>The Player's own REDSEC status (<see cref="PlayerState"/>), once per change and never as a Game Event:
    /// the first confirmed plate count or health level, a confirmed change of either, and the death. Both values go back to
    /// unknown when they turn out to be read from the minimap (see <c>_usualLayout</c>). Nothing is reported
    /// before the first value is known; while the spectate label shows the last state stands. Internal: it is not part of
    /// the public JSON contract.</summary>
    internal event Action<PlayerState>? StateChanged;

    /// <summary>What the last frame alone showed, before any confirmation: the plate count and the health percent, each null
    /// while it was not read (no Match, no bar, dead, spectating or unreadable). For evaluating recordings.</summary>
    internal (int? Plates, int? Percent) LastReading { get; private set; }
    PlayerState? _state; // the last reported state of the running Match, null outside a Match

    /// <param name="killCounterFlash">Use the REDSEC kill counter flash as a fallback; off where there is no counter bar.</param>
    /// <param name="hudLostAfter">How long the in-match HUD may be absent before the Match ends (default 120 s, longer than a Jammer).</param>
    /// <param name="gameLanguage">Selects the templates of text Cues (<see cref="Config.GameLanguage"/>).</param>
    /// <param name="killMarkerColor">The Kill Marker colour set in the game (<see cref="Config.KillMarkerColor"/>).</param>
    public MatchDetector(ILogger? log = null, bool killCounterFlash = true, TimeSpan? hudLostAfter = null, string gameLanguage = "de", string killMarkerColor = "#FF0000")
    {
        _log = log ?? NullLogger.Instance;
        _killMarkerBands = KillMarkerBands(killMarkerColor);
        if (_killMarkerBands is null)
            _log.LogWarning("Kill Marker colour {Color} cannot be told from the white hit marker: every Kill Badge counts as a kill, Squad-finished knockdowns included", killMarkerColor);
        _hudLostAfter = hudLostAfter ?? TimeSpan.FromSeconds(120);
        _useKillCounterFlash = killCounterFlash;
        _gameLanguage = gameLanguage;
    }

    public IReadOnlyList<GameEvent> Process(Frame frame)
    {
        if (frame.Image.Size() != _frameSize) LoadTemplates(frame.Image.Size());
        LastReading = default;
        var events = new List<GameEvent>();
        var hud = GrayScore(frame.Image, Cue.InMatchHud, _inMatchHud) >= Cue.InMatchHud.Threshold;
        var mpHud = (ColourShare(frame.Image, Cue.MpScoreBlue, TeamBlue) >= Cue.MpScoreBlue.Threshold
            && ColourShare(frame.Image, Cue.MpScoreRed, TeamRed) >= Cue.MpScoreRed.Threshold)
            || EdgeScore(frame.Image, Cue.MpScoreBar, _mpScoreBar!) >= Cue.MpScoreBar.Threshold;

        if (_matchId is null)
        {
            if (hud && RedsecEndScreen(frame.Image)) _endScreenSeenAt = frame.Timestamp;
            var redsecStart = _hud.Update(hud && !(frame.Timestamp - _endScreenSeenAt < EndScreenQuiet), frame.Timestamp);
            var mpStart = _mpHud.Update(mpHud, frame.Timestamp);
            if ((redsecStart ?? mpStart) is { } startedAt)
            {
                var multiplayer = redsecStart is null;
                _log.LogInformation("Cue {Cue} seen at {At:O}", multiplayer ? "mp_score_bar" : Cue.InMatchHud.Name, startedAt);
                StartMatch(multiplayer);
                _hudSeenAt = frame.Timestamp;
                events.Add(Emit("match_started", startedAt, new() { ["game"] = multiplayer ? "multiplayer" : "redsec" }));
                return events;
            }
        }
        else if (EndOfMatch(frame, _multiplayerMatch ? mpHud : hud) is { } ended)
            return ended;

        Kills(frame, events);
        if (Redsec)
        {
            Knockdowns(frame, events);
            Death(frame, events);
            PlatesAndHealth(frame, events);
        }
        return events;
    }

    // REDSEC: the Player's armour plates and the level of their health bar, read in the HUD layout that shows them: the usual
    // one, the same panel further left (shifted), or that of the native 1920x1080 uploads, further left with a paler green bar.
    void PlatesAndHealth(Frame frame, List<GameEvent> events)
    {
        // Dead until a value is read again: both values are unknown then, and Dead outlasts DeathRearm, which ends
        // before the tallies have learned anything. This is checked first, so the dead state arrives the moment Death
        // confirms it (before PlatesAndHealth runs in the same frame), even while the spectate label still shows.
        if (_dead)
        {
            _plates.Reset();
            _health.Reset();
            ReportState(null, null, dead: true);
            return;
        }
        // The spectate label pauses both counts from its first check, before the death is confirmed, and the values are
        // learned again after spectating. Without a label for the game language (none for English so far, like for the
        // death) neither happens: see docs/poc/01-report.md, "Armour Plates", gaps and limits.
        var spectating = _spectate is not null && GrayScore(frame.Image, Cue.Spectating, _spectate) >= Cue.Spectating.Threshold;
        if (spectating)
        {
            // The death is not confirmed yet (that is Death's business): neither is read, and the last reported state
            // stands, so a Squad member's plates and health never reach it.
            _plates.Reset();
            _health.Reset();
            return;
        }
        // No health bar in any layout means no plate bar on screen (knocked down, menus, redeploy): the running
        // confirmations are dropped and the last confirmed values stay, so checks across the gap never add up to a change.
        var usual = HealthFill(frame.Image, Usual, atItsStart: !_usualLayout);
        if (_usualBar.Update(usual is not null, frame.Timestamp) is not null && !_usualLayout)
        {
            _usualLayout = true;
            _shiftedLayout = false;
            if (_otherRead) // what was learned came from the minimap, and so did the state reported from it
            {
                _plates.Reset();
                _health.Reset();
                if (_state is { Dead: false }) ReportState(null, null, dead: false);
            }
        }
        if (ShiftedPanel(frame, usual) is { } shifted)
        {
            _otherRead = true;
            Read(frame, PlateCount(frame.Image, Shifted), shifted, events);
            return;
        }
        if (_shiftedLayout)
        {
            Read(frame, null, null, events);
            return;
        }
        var native = usual is null && !_usualLayout;
        var (nativePlates, nativePercent) = native ? NativePanel(frame) : (null, null);
        if (!native) _nativeBar.Reset();
        _otherRead |= nativePlates is not null || nativePercent is not null;
        if (native) Read(frame, nativePlates, nativePercent, events);
        else Read(frame, usual is null ? null : PlateCount(frame.Image, Usual), usual, events);
    }

    // The health percent in the shifted layout, null while it is not read. Before the layout is settled only while the usual
    // bar is not on screen; from then on alone, until the usual bar shows for K checks after all.
    int? ShiftedPanel(Frame frame, int? usual)
    {
        if (_usualLayout || (!_shiftedLayout && (usual is not null || _nativeLayout)))
        {
            _shiftedBar.Reset();
            return null;
        }
        var percent = HealthFill(frame.Image, Shifted, atItsStart: !_shiftedLayout);
        if (_shiftedLayout) return percent;
        // The native layout's paler bar lies across the start of this one.
        if (ColourShare(frame.Image, Shifted.Before, HealthNative) > Shifted.Before.Threshold) percent = null;
        var shown = percent is not null && (percent >= FillShown
            || new[] { Shifted.PlatesLeft, Shifted.PlatesRight }.Any(c => ColourShare(frame.Image, c, PlatesPurple) >= PlateShown));
        _shiftedLayout = _shiftedBar.Update(shown, frame.Timestamp) is not null;
        return shown ? percent : null;
    }

    // One check's plates and health, each null while it was not read: confirms and reports their changes.
    void Read(Frame frame, int? platesRead, int? percent, List<GameEvent> events)
    {
        LastReading = (platesRead, percent);
        if (percent is not null)
        {
            if (frame.Timestamp - _panelSeenAt >= PanelGone) _panelBackAt = frame.Timestamp;
            _panelSeenAt = frame.Timestamp;
            if (LastReading.Plates == 0 && percent >= FreshFillPercent && frame.Timestamp - _panelBackAt < PlatesFill)
                LastReading = (null, percent); // the plate row may not have filled yet
        }
        if (LastReading.Plates is { } plates)
        {
            if (_plates.Update(plates, frame.Timestamp) is { } change)
            {
                _log.LogInformation("Cue {Cue} seen: {Plates} plates at {At:O}", Cue.PlatesLeft.Name, change.Value, change.At);
                events.Add(Emit(PlateEvent(change.Value), change.At, new() { ["plates"] = Count(change.Value) }));
            }
        }
        else _plates.Drop();
        // A covered or contradictory health bar reads nothing and keeps the last confirmed level.
        if (percent is { } health)
        {
            if (_health.Update(HealthStep(health), frame.Timestamp) is { } level)
            {
                _log.LogInformation("Cue {Cue} seen: {Level} health ({Percent} %) at {At:O}", Cue.HealthLevel.Name, level.Value, health, level.At);
                events.Add(Emit("health_" + level.Value, level.At, new() { ["health"] = Count(health) }));
            }
        }
        else _health.Drop();
        // The state carries what both tallies know; an unreadable one keeps the value reported last. At most one report
        // per frame, and only when the record really changed.
        var knownPlates = _plates.TryGet(out var plateCount) ? plateCount : _state?.Plates;
        var knownHealth = _health.TryGet(out var healthLevel) ? healthLevel : _state?.Health;
        if (knownPlates is not null || knownHealth is not null) ReportState(knownPlates, knownHealth, dead: false);
    }

    static int PlateCount(Mat image, Panel panel) => new[] { panel.PlatesLeft, panel.PlatesRight }.Count(c => ColourShare(image, c, PlatesPurple) >= c.Threshold);

    // The plate count and the health percent in the native 1920x1080 layout, each null while it is not read. A plate
    // block counts by its filled columns there: the frame around a critical bar tints a few rows of the empty blocks purple.
    (int? Plates, int? Percent) NativePanel(Frame frame)
    {
        var image = frame.Image;
        // The strip below the bar has the bar's colour too: the scene, no bar. Over a near-white scene the fill cannot be told
        // from it, but the pale green still shows that the panel is there, so its plates are read.
        bool Scene((Scalar, Scalar)[] bands, double width) => ColourShare(image, Cue.HealthGapNative, bands, width) > Cue.HealthGapNative.Threshold;
        int? Fill((Scalar, Scalar)[] bands) =>
            FillLevel(image, Cue.HealthLevelNative, bands) is { } fill && !Scene(bands, fill / 100.0) ? fill : null;
        var percent = Fill(HealthNative);
        // The bar is red at critical health only, and red scenes are common: a longer red run is none, and no red one shows the layout.
        if (percent is null && _nativeLayout && Fill(HealthNativeCritical) is { } low && HealthStep(low) == "critical") percent = low;
        var visible = percent is not null
            || (ColourShare(image, Cue.HealthBarNative, HealthGreenPale) >= Cue.HealthBarNative.Threshold && !Scene(HealthGreenPale, 1));
        double[] blocks = visible ? [FilledShare(image, Cue.PlatesLeftNative, PlatesPurple), FilledShare(image, Cue.PlatesRightNative, PlatesPurple)] : [0, 0];
        if (!_nativeLayout)
        {
            var shown = percent >= FillShown || blocks.Max() >= PlateShown;
            _nativeLayout = _nativeBar.Update(shown, frame.Timestamp) is not null;
            if (!shown) return (null, null);
        }
        return (visible ? blocks.Count(b => b >= Cue.PlatesLeftNative.Threshold) : null, percent);
    }

    // The Player's state of the running Match, reported once per change and never before the first value is known.
    void ReportState(int? plates, string? health, bool dead)
    {
        var state = new PlayerState(_matchId!, plates, health, dead);
        if (_state == state) return;
        _state = state;
        _log.LogInformation("Player State: {Plates} plates, {Health} health, dead {Dead}", plates?.ToString() ?? "unknown", health ?? "unknown", dead);
        StateChanged?.Invoke(state);
    }

    static string PlateEvent(int plates) => plates switch { 0 => "plates_zero", 1 => "plates_one", _ => "plates_two" };

    /// <summary>The health level of a whole percent of health: full at 80 % and above, middle from 25 %, critical below.</summary>
    public static string HealthStep(int percent) => percent >= 80 ? "full" : percent >= 25 ? "middle" : "critical";

    // The Player's health as a whole percent in the usual or the shifted layout, whatever colour the bar has at the moment.
    // Null while it does not read cleanly, or while the strip above it has the same colour: then it is the scene, not a bar.
    // With atItsStart also null when the bar goes on to the left: then it is the end of the other layout's bar.
    static int? HealthFill(Mat image, Panel panel, bool atItsStart)
    {
        foreach (var bands in new[] { HealthGreen, HealthWhite, HealthSalmon, HealthRed })
            if (FillLevel(image, panel.Level, bands) is { } percent)
            {
                if (ColourShare(image, panel.Gap, bands, percent / 100.0) > panel.Gap.Threshold) return null;
                if (atItsStart && ColourShare(image, panel.Before, bands) > panel.Before.Threshold) return null;
                if (bands == HealthRed && percent > RedPercent) return null;
                return percent <= SliverPercent && bands != HealthGreen && FillLevel(image, panel.Level, HealthTurning) is { } turning
                    ? Math.Max(percent, turning) : percent;
            }
        return null;
    }

    /// <summary>
    /// The fill of a health bar as a whole percent: the run of filled columns from the bar's left edge rightwards, a
    /// small gap tolerated. A column is filled when most of its core rows fall in the bands; the bar's blurred edge rows
    /// and the frame drawn around a critical bar stay out. Null while the bar does not read cleanly: nothing filled at its
    /// left edge, or more than a few filled columns beyond the run (the bar covered, or the scene matching the bands).
    /// </summary>
    internal static int? FillLevel(Mat image, Cue cue, (Scalar Low, Scalar High)[] bands)
    {
        const int FillMaxGap = 3;
        var filled = FilledColumns(image, cue, bands);
        var width = filled.Length;
        var few = Math.Max(2, width / 60);
        var end = Array.IndexOf(filled, true);
        if (end < 0 || end >= few) return null;
        for (var (x, gap) = (end, 0); x < width && gap <= FillMaxGap; x++)
        {
            if (filled[x]) (end, gap) = (x, 0);
            else gap++;
        }
        if (end < 1 || filled.Skip(end + 1).Count(f => f) >= few) return null;
        return (int)Math.Round(100.0 * (end + 1) / width);
    }

    // The share of a Cue region's columns that are filled.
    static double FilledShare(Mat image, Cue cue, (Scalar Low, Scalar High)[] bands)
    {
        var filled = FilledColumns(image, cue, bands);
        return filled.Length == 0 ? 0 : (double)filled.Count(f => f) / filled.Length;
    }

    // The columns of a Cue region most of whose core rows (the middle 60 %) fall in the bands.
    static bool[] FilledColumns(Mat image, Cue cue, (Scalar Low, Scalar High)[] bands)
    {
        using var region = cue.Crop(image);
        if (region.Empty()) return [];
        using var hsv = region.CvtColor(ColorConversionCodes.BGR2HSV);
        using var mask = new Mat(hsv.Size(), MatType.CV_8UC1, Scalar.All(0));
        foreach (var (low, high) in bands)
        {
            using var band = hsv.InRange(low, high);
            Cv2.BitwiseOr(mask, band, mask);
        }
        var (width, height) = (mask.Cols, mask.Rows);
        var (top, bottom) = ((int)Math.Round(height * 0.2), (int)Math.Round(height * 0.8));
        var filled = new bool[width];
        for (var x = 0; x < width; x++)
        {
            var rows = 0;
            for (var y = top; y < bottom; y++) if (mask.At<byte>(y, x) != 0) rows++;
            filled[x] = rows * 2 > bottom - top;
        }
        return filled;
    }

    void Knockdowns(Frame frame, List<GameEvent> events)
    {
        var badges = CountBadges(frame.Image, Cue.KnockdownBadge, _knockdownBadge);
        if (badges == 0) _knockdownBadgesSeenEmpty = true;
        if (_knockdownBadges.Update(badges, frame.Timestamp) is { } knock)
        {
            _log.LogInformation("Cue {Cue} seen: {Count} in Score Popup at {At:O}", Cue.KnockdownBadge.Name, knock.Count, knock.At);
            var marker = _killMarkers.FindLastIndex(m => knock.At - m <= KillMarkerWindow && m != _pendingKnockdown?.KillMarker && m != _pendingFlash?.KillMarker);
            // Without a Kill Marker it is still the Player's knockdown: its marker is often red for only 2-3 video frames,
            // between two checks. The window then runs from the badge itself. Not when it joins a Kill Badge just shown,
            // nor when it was already showing as the Match started (watching began mid-Match).
            if (marker >= 0 || (_knockdownBadgesSeenEmpty && !(knock.At - _killBadgeAt <= KillMarkerWindow)))
            {
                var markerAt = marker >= 0 ? _killMarkers[marker] : knock.At; // EmitKnockdown removes markers from the list
                if (_pendingKnockdown is { } older) EmitKnockdown(older, events);
                _pendingKnockdown = (knock.At, markerAt);
            }
        }
        if (_pendingKnockdown is { } pending && frame.Timestamp > pending.KillMarker + KillMarkerWindow)
            EmitKnockdown(pending, events);
    }

    void Death(Frame frame, List<GameEvent> events)
    {
        if (_spectate is null) return; // no spectate label for this game language
        var seen = GrayScore(frame.Image, Cue.Spectating, _spectate) >= Cue.Spectating.Threshold;
        if (seen) _spectateSeenAt = frame.Timestamp;
        if (_spectating.Update(seen, frame.Timestamp) is { } diedAt && !_dead)
        {
            _log.LogInformation("Cue {Cue} seen at {At:O}", Cue.Spectating.Name, diedAt);
            _dead = true;
            events.Add(Emit("death", diedAt));
        }
        if (_dead && !seen && frame.Timestamp - _spectateSeenAt > DeathRearm) _dead = false;
    }

    List<GameEvent>? EndOfMatch(Frame frame, bool hud)
    {
        if (hud) _hudSeenAt = frame.Timestamp;
        var victory = _victory.Update(_multiplayerMatch
            ? MaskScore(frame.Image, Cue.MpEndShield, TeamBlue, _mpEndEmblems) >= Cue.MpEndShield.Threshold
            : MaskScore(frame.Image, Cue.EndVictory, VictoryGold, _endVictory) >= Cue.EndVictory.Threshold, frame.Timestamp);
        var defeat = _defeat.Update(_multiplayerMatch
            ? MaskScore(frame.Image, Cue.MpEndShield, TeamRed, _mpEndEmblems) >= Cue.MpEndShield.Threshold
            : MaskScore(frame.Image, Cue.EndDefeat, DefeatRed, _endDefeat) >= Cue.EndDefeat.Threshold, frame.Timestamp);
        if ((victory ?? defeat) is { } endedAt)
        {
            _log.LogInformation("Cue {Cue} seen at {At:O}", _multiplayerMatch ? (victory is null ? "mp_end_red_emblem" : "mp_end_blue_emblem") : (victory is null ? Cue.EndDefeat : Cue.EndVictory).Name, endedAt);
            if (!_multiplayerMatch) _endScreenSeenAt = frame.Timestamp;
            return EndMatch(endedAt, victory is null ? "defeat" : "victory", "end_screen");
        }
        if (frame.Timestamp - _hudSeenAt > _hudLostAfter)
        {
            _log.LogInformation("Cue {Cue} absent since {At:O}", _multiplayerMatch ? "mp_score_bar" : Cue.InMatchHud.Name, _hudSeenAt);
            return EndMatch(frame.Timestamp, "unknown", "hud_lost");
        }
        return null;
    }

    bool RedsecEndScreen(Mat image) =>
        MaskScore(image, Cue.EndVictory, VictoryGold, _endVictory) >= Cue.EndVictory.Threshold
        || MaskScore(image, Cue.EndDefeat, DefeatRed, _endDefeat) >= Cue.EndDefeat.Threshold;

    void Kills(Frame frame, List<GameEvent> events)
    {
        var killMarker = _killMarkerBands is not null && MaskScore(frame.Image, Cue.KillMarker, _killMarkerBands, _killMarker) >= Cue.KillMarker.Threshold;
        if (killMarker && !_killMarkerVisible)
        {
            _log.LogInformation("Cue {Cue} seen at {At:O}", Cue.KillMarker.Name, frame.Timestamp);
            _killMarkers.Add(frame.Timestamp);
        }
        _killMarkerVisible = killMarker;

        var multiplayer = !Redsec;
        var badge = multiplayer ? Cue.KillBadgePlain : Cue.KillBadge;
        var badges = CountBadges(frame.Image, badge, multiplayer ? _killBadgePlain : _killBadge);
        if (badges == 0) _noKillBadgeSince ??= frame.Timestamp;
        else
        {
            if (frame.Timestamp - _noKillBadgeSince >= FreshPopupGap) _popupOpenedAt = frame.Timestamp;
            _noKillBadgeSince = null;
        }
        if (_killBadges.Update(badges, frame.Timestamp, rearmAfterDip: multiplayer) is { } rise)
        {
            var at = rise.At;
            _killBadgeAt = at;
            _log.LogInformation("Cue {Cue} seen: {Count} in Score Popup at {At:O}", badge.Name, rise.Count, at);
            var marker = _killMarkers.FindLastIndex(m => at - m <= KillMarkerWindow);
            if (marker >= 0 || _killMarkerBands is null || (multiplayer && at == _popupOpenedAt))
            {
                DateTimeOffset? markerAt = marker >= 0 ? _killMarkers[marker] : null;
                if (_pendingKnockdown is { } knock)
                {
                    if (knock.KillMarker == markerAt) _pendingKnockdown = null; // queued credit, not a knockdown of its own
                    else EmitKnockdown(knock, events); // an earlier knockdown of the opponent now finished
                }
                ConfirmedKill(at, events);
                if (markerAt is { } used) _killMarkers.Remove(used);
                _pendingFlash = null;
                _badgeKillAt = at;
            }
            else
            {
                if (_pendingFinish is { } held)
                {
                    if (_openKnockdowns.Count >= 2) FinishKnockdown(held);
                    else events.Add(EmitKill(held));
                    _pendingFinish = null;
                }
                if (_openKnockdowns.Count > 0) _openKnockdowns.RemoveAt(0);
                Unconfirmed?.Invoke("kill_badge_without_kill_marker", at);
            }
        }

        if (_flash.Update(KillCounterFlashes(frame.Image), frame.Timestamp) is { } flashAt)
        {
            _log.LogInformation("Cue {Cue} seen at {At:O}", Cue.KillCounterFlash.Name, flashAt);
            var marker = _killMarkers.FindLastIndex(m => flashAt - m <= KillMarkerWindow);
            if (_badgeKillAt is { } badgeKill && (flashAt - badgeKill).Duration() <= KillMarkerWindow) _badgeKillAt = null;
            else if (marker >= 0) _pendingFlash = (flashAt, _killMarkers[marker]);
        }

        if (_pendingFlash is { } flash && frame.Timestamp > flash.KillMarker + KillMarkerWindow)
            EmitPendingFlash(flash, events);
        if (_pendingFinish is { } finish && frame.Timestamp > finish + KillMarkerWindow) FinishKnockdown(finish);
        _openKnockdowns.RemoveAll(k => frame.Timestamp - k > OpenKnockdownFor);

        foreach (var expired in _killMarkers.Where(m => frame.Timestamp - m > KillMarkerWindow && _pendingFlash?.KillMarker != m && _pendingKnockdown?.KillMarker != m).ToList())
        {
            _killMarkers.Remove(expired);
            Unconfirmed?.Invoke("kill_marker_without_kill_badge", expired);
        }
    }

    /// <summary>The game closed at <paramref name="at"/>: ends a running Match with <c>result: unknown</c>, <c>reason: game_exited</c>.</summary>
    public IReadOnlyList<GameEvent> GameExited(DateTimeOffset at) =>
        _matchId is null ? [] : EndMatch(at, "unknown", "game_exited");

    /// <summary>MatchPulse stopped at <paramref name="at"/>: ends a running Match with <c>result: unknown</c>, <c>reason: stopped</c>.</summary>
    public IReadOnlyList<GameEvent> Stopped(DateTimeOffset at) =>
        _matchId is null ? [] : EndMatch(at, "unknown", "stopped");

    void StartMatch(bool multiplayer)
    {
        _matchId = Guid.NewGuid().ToString("N");
        _multiplayerMatch = multiplayer;
        _victory.Reset();
        _defeat.Reset();
        _state = null; // the last Match's state is not carried into the new one
        // A multiplayer round keeps the Kill Badge rules used before it, so what the Score Popup and the Kill Marker
        // showed while its start was being confirmed still counts; only the counts start again.
        if (multiplayer) (_sequence, _kills) = (0, 0);
        else ResetKills();
    }

    // Per Match, and back to multiplayer kills (other Kill Badge template) after it.
    void ResetKills()
    {
        _sequence = 0;
        _kills = 0;
        _killBadges.Reset();
        _knockdownBadges.Reset();
        _pendingKnockdown = null;
        _spectating.Reset();
        _dead = false;
        _killMarkerVisible = false;
        _noKillBadgeSince = null;
        _killMarkers.Clear();
        _flash.Reset();
        _pendingFlash = null;
        _badgeKillAt = null;
        _killBadgeAt = null;
        _knockdownBadgesSeenEmpty = false;
        _openKnockdowns.Clear();
        _pendingFinish = null;
        _plates.Reset();
        _health.Reset();
        _panelSeenAt = _panelBackAt = null;
        _usualBar.Reset();
        _nativeBar.Reset();
        _shiftedBar.Reset();
        _usualLayout = _otherRead = _nativeLayout = _shiftedLayout = false;
        _state = null; // the state ends with the Match; no empty report is sent
    }

    // A held knockdown or kill counter flash belongs to the Match that ends, so it is sent before match_ended.
    List<GameEvent> EndMatch(DateTimeOffset at, string result, string reason)
    {
        List<GameEvent> events = [];
        if (_pendingKnockdown is { } knock) EmitKnockdown(knock, events);
        if (_pendingFlash is { } flash) EmitPendingFlash(flash, events);
        if (_pendingFinish is { } finish) FinishKnockdown(finish);
        events.Add(Emit("match_ended", at, new() { ["result"] = result, ["reason"] = reason, ["kills"] = Count(_kills), ["game"] = _multiplayerMatch ? "multiplayer" : "redsec" }));
        _matchId = null;
        _hud.Reset();
        _mpHud.Reset();
        ResetKills();
        return events;
    }

    void EmitPendingFlash((DateTimeOffset At, DateTimeOffset KillMarker) flash, List<GameEvent> events)
    {
        _pendingFlash = null;
        _killMarkers.Remove(flash.KillMarker);
        ConfirmedKill(flash.At, events);
    }

    void ConfirmedKill(DateTimeOffset at, List<GameEvent> events)
    {
        if (_pendingFinish is { } older) FinishKnockdown(older);
        if (_openKnockdowns.Count > 0) _pendingFinish = at;
        else events.Add(EmitKill(at));
    }

    // The kill of an opponent the Player knocked down was already sent with the knockdown.
    void FinishKnockdown(DateTimeOffset at)
    {
        _pendingFinish = null;
        if (_openKnockdowns.Count == 0) return;
        _log.LogInformation("Kill at {At:O} finishes the knockdown at {Knockdown:O}, already sent as a kill", at, _openKnockdowns[0]);
        _openKnockdowns.RemoveAt(0);
    }

    GameEvent EmitKill(DateTimeOffset at) => Emit("kill", at, new() { ["kills"] = Count(++_kills) });

    void EmitKnockdown((DateTimeOffset At, DateTimeOffset KillMarker) knock, List<GameEvent> events)
    {
        _pendingKnockdown = null;
        _killMarkers.Remove(knock.KillMarker);
        _openKnockdowns.Add(knock.At);
        _log.LogInformation("Knockdown at {At:O}", knock.At);
        events.Add(Emit("knockdown", knock.At));
        events.Add(EmitKill(knock.At));
    }

    static string Count(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Templates are scaled to the frame size, so they are (re)loaded when it changes.
    void LoadTemplates(Size frame)
    {
        _frameSize = frame;
        _killBadge = Cue.KillBadge.LoadTemplate(frame, _gameLanguage);
        _killBadgePlain = Cue.KillBadgePlain.LoadTemplate(frame, _gameLanguage);
        _knockdownBadge = Cue.KnockdownBadge.LoadTemplate(frame, _gameLanguage);
        _spectate = Cue.Spectating.HasTemplate(_gameLanguage) ? Cue.Spectating.LoadTemplate(frame, _gameLanguage) : null;
        using var killMarker = Cue.KillMarker.LoadTemplate(frame, _gameLanguage);
        foreach (var scaled in _killMarker) scaled.Dispose();
        _killMarker = KillMarkerScales.Select(s => killMarker.Resize(new Size(Math.Round(killMarker.Width * s), Math.Round(killMarker.Height * s)), 0, 0, InterpolationFlags.Area)).ToArray();
        if (_useKillCounterFlash) _killCounter = Cue.KillCounterFlash.LoadTemplate(frame, _gameLanguage);
        _inMatchHud = Cue.InMatchHud.LoadTemplate(frame, _gameLanguage);
        _endVictory = Cue.EndVictory.LoadTemplate(frame, _gameLanguage);
        _endDefeat = Cue.EndDefeat.LoadTemplate(frame, _gameLanguage);
        foreach (var emblem in _mpEndEmblems) emblem.Dispose();
        _mpEndEmblems = [.. new[] { Cue.MpEndShield, Cue.MpEndHexagon, Cue.MpEndFlag, Cue.MpEndBurst }.Select(c => c.LoadTemplate(frame, _gameLanguage))];
        _mpScoreBar?.Dispose();
        using var bar = Cue.MpScoreBar.LoadTemplate(new Size(1280, 720), _gameLanguage); // scored at a fixed size, whatever the frame size
        _mpScoreBar = bar.Threshold(0, 255, ThresholdTypes.Binary);
    }

    GameEvent Emit(string type, DateTimeOffset at, Dictionary<string, string>? data = null) =>
        new(type, _matchId, ++_sequence, at, data ?? []);

    static double GrayScore(Mat image, Cue cue, Mat template)
    {
        using var region = cue.Crop(image);
        using var gray = region.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var scores = gray.MatchTemplate(template, TemplateMatchModes.CCoeffNormed);
        scores.MinMaxLoc(out _, out double max);
        return max;
    }

    /// <summary>
    /// HSV bands of the Kill Marker: hue within 8 of <paramref name="color"/> (#RRGGBB), saturation and value above 120.
    /// Null when the colour itself is not that saturated and bright (white, grey, dark): then it looks like the white hit marker.
    /// </summary>
    public static (Scalar, Scalar)[]? KillMarkerBands(string color)
    {
        var rgb = Convert.FromHexString(color[1..]);
        using var pixel = new Mat(1, 1, MatType.CV_8UC3, new Scalar(rgb[2], rgb[1], rgb[0]));
        using var hsv = pixel.CvtColor(ColorConversionCodes.BGR2HSV);
        var (hue, saturation, value) = (hsv.At<Vec3b>(0, 0)[0], hsv.At<Vec3b>(0, 0)[1], hsv.At<Vec3b>(0, 0)[2]);
        if (saturation <= 120 || value <= 120) return null;
        int low = hue - 8, high = hue + 8;
        static Scalar From(int h) => new(h, 121, 121);
        static Scalar To(int h) => new(h, 255, 255);
        if (low < 0) return [(From(0), To(high)), (From(180 + low), To(180))];
        if (high > 179) return [(From(low), To(180)), (From(0), To(high - 180))];
        return [(From(low), To(high))];
    }

    // Matches binary mask templates against the frame pixels that fall in one of the HSV bands; the best template counts.
    static double MaskScore(Mat image, Cue cue, (Scalar Low, Scalar High)[] bands, params Mat[] templates)
    {
        using var region = cue.Crop(image);
        using var hsv = region.CvtColor(ColorConversionCodes.BGR2HSV);
        using var mask = new Mat(hsv.Size(), MatType.CV_8UC1, Scalar.All(0));
        foreach (var (low, high) in bands)
        {
            using var band = hsv.InRange(low, high);
            Cv2.BitwiseOr(mask, band, mask);
        }
        return templates.Max(template =>
        {
            using var scores = mask.MatchTemplate(template, TemplateMatchModes.CCorrNormed);
            scores.MinMaxLoc(out _, out double max);
            return max;
        });
    }

    // Mean edge strength on the template's pixels over the mean of the whole region, the region scaled to the template.
    // High when a translucent outline is drawn over any background.
    static double EdgeScore(Mat image, Cue cue, Mat template)
    {
        using var region = cue.Crop(image);
        using var gray = region.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var small = gray.Resize(template.Size(), 0, 0, InterpolationFlags.Area);
        using var blurred = new Mat();
        small.ConvertTo(blurred, MatType.CV_32F);
        Cv2.GaussianBlur(blurred, blurred, new Size(3, 3), 0);
        using var dx = blurred.Sobel(MatType.CV_32F, 1, 0);
        using var dy = blurred.Sobel(MatType.CV_32F, 0, 1);
        using var magnitude = new Mat();
        Cv2.Magnitude(dx, dy, magnitude);
        return Cv2.Mean(magnitude, template).Val0 / (Cv2.Mean(magnitude).Val0 + 1e-3);
    }

    // The share of a Cue region's pixels that fall in one of the HSV bands.
    // With width, only that part of the region from its left edge counts.
    static double ColourShare(Mat image, Cue cue, (Scalar Low, Scalar High)[] bands, double width = 1)
    {
        using var whole = cue.Crop(image);
        using var region = new Mat(whole, new Rect(0, 0, Math.Clamp((int)(whole.Cols * width), 1, whole.Cols), whole.Rows));
        using var hsv = region.CvtColor(ColorConversionCodes.BGR2HSV);
        var inside = 0;
        foreach (var (low, high) in bands)
        {
            using var band = hsv.InRange(low, high);
            inside += band.CountNonZero();
        }
        return (double)inside / (hsv.Rows * hsv.Cols);
    }

    bool KillCounterFlashes(Mat image)
    {
        if (_killCounter is null) return false;
        using var region = Cue.KillCounterFlash.Crop(image);
        using var gray = region.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var scores = gray.MatchTemplate(_killCounter, TemplateMatchModes.CCoeffNormed);
        scores.MinMaxLoc(out _, out double max, out _, out Point at);
        if (max < Cue.KillCounterFlash.Threshold) return false;

        // Most bright pixels of the located skull must be green.
        using var skull = new Mat(region, new Rect(at, _killCounter.Size())); // undisposed it would keep the whole frame
        using var hsv = skull.CvtColor(ColorConversionCodes.BGR2HSV);
        using var bright = hsv.InRange(new Scalar(0, 0, 151), new Scalar(180, 255, 255));
        using var green = hsv.InRange(new Scalar(35, 51, 151), new Scalar(85, 255, 255));
        return green.CountNonZero() > 0.5 * bright.CountNonZero();
    }

    static int CountBadges(Mat image, Cue cue, Mat badge)
    {
        using var region = cue.Crop(image);
        using var gray = region.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var scores = gray.MatchTemplate(badge, TemplateMatchModes.CCoeffNormed);

        // Count every match above the threshold, blanking each one's neighbourhood so it is counted once.
        var count = 0;
        while (true)
        {
            scores.MinMaxLoc(out _, out double max, out _, out Point at);
            if (max < cue.Threshold) return count;
            count++;
            scores.Rectangle(new Rect(at.X - badge.Width, at.Y - badge.Height, 2 * badge.Width, 2 * badge.Height), Scalar.All(-1), -1);
        }
    }

    /// <summary>Badges of one kind confirmed in the Score Popup. More must show for K checks; fewer must persist
    /// <see cref="KillBadgeReleaseChecks"/> checks, so a badge missed on a bright background is not counted again.</summary>
    sealed class BadgeTally(int k)
    {
        int _count;
        readonly List<(DateTimeOffset At, int Count)> _rise = [];
        readonly List<int> _fall = [];

        /// <summary>The time of the first check of a confirmed rise and the new count, once.</summary>
        /// <param name="rearmAfterDip">The same count returning after a short dip is a rise too: in multiplayer the Score
        /// Popup redraws its one skull in place for a further kill (multi-kill), hiding it for a few checks.</param>
        public (DateTimeOffset At, int Count)? Update(int count, DateTimeOffset at, bool rearmAfterDip = false)
        {
            if (count > _count || (rearmAfterDip && _dipped && count == _count && count > 0))
            {
                _fall.Clear();
                _rise.Add((at, count));
                if (_rise.Count < k) return null;
                var confirmed = (_rise[0].At, _rise.Min(r => r.Count));
                _count = confirmed.Item2;
                _rise.Clear();
                _dipped = false;
                return confirmed;
            }
            _rise.Clear();
            if (count == _count)
            {
                _fall.Clear();
                _dipped = false;
            }
            else
            {
                _dipped = true;
                _fall.Add(count);
                if (_fall.Count >= KillBadgeReleaseChecks)
                {
                    _count = _fall.Max();
                    _fall.Clear();
                    _dipped = false;
                }
            }
            return null;
        }

        bool _dipped;

        public void Reset()
        {
            _count = 0;
            _rise.Clear();
            _fall.Clear();
            _dipped = false;
        }
    }

    /// <summary>A level that is readable or null while it is not (the Player's plate count 0-2, a health level).
    /// Null drops the running count and keeps the last value; the first readable value is only learned; a different
    /// value confirms after K consecutive checks and is reported once with the time of its first check, so a direct
    /// jump over several levels gives one change.</summary>
    sealed class LevelTally<T>(int k) where T : IEquatable<T>
    {
        T _value = default!, _pending = default!;
        bool _known, _hasPending; // no T? for a value type: default is a value, not "no value yet"
        int _checks;
        DateTimeOffset _from;

        /// <summary>A readable value. Unreadable checks call <see cref="Drop"/> instead.</summary>
        public (DateTimeOffset At, T Value)? Update(T value, DateTimeOffset at)
        {
            if (!_hasPending || !_pending.Equals(value))
            {
                _pending = value;
                _hasPending = true;
                _checks = 1;
                _from = at;
            }
            else _checks++;
            if (_checks < k) return null;
            _checks = 0;
            if (!_known)
            {
                _known = true;
                _value = value; // learned silently: the first value of a Match is no change
                return null;
            }
            if (value.Equals(_value)) return null;
            _value = value;
            return (_from, value);
        }

        /// <summary>The last learned value, once one is learned; false until then. <see cref="Drop"/> keeps it,
        /// <see cref="Reset"/> clears it.</summary>
        public bool TryGet(out T value)
        {
            if (!_known) { value = default!; return false; }
            value = _value;
            return true;
        }

        /// <summary>The value is not readable: the running confirmation is dropped and the last value stays, so
        /// checks across the gap never add up to a change.</summary>
        public void Drop()
        {
            _hasPending = false;
            _checks = 0;
        }

        public void Reset()
        {
            _known = false;
            Drop();
        }
    }

    /// <summary>A Cue counts as seen after K consecutive matching checks; returns the time of the first of them, once.</summary>
    sealed class Hysteresis(int k)
    {
        int _checks;
        DateTimeOffset _from;

        public DateTimeOffset? Update(bool seen, DateTimeOffset at)
        {
            _checks = seen ? _checks + 1 : 0;
            if (_checks == 1) _from = at;
            return _checks == k ? _from : null;
        }

        public void Reset() => _checks = 0;
    }
}
