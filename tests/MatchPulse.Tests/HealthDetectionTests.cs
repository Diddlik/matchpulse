using OpenCvSharp;

namespace MatchPulse.Tests;

// The Player's health level: a synthetic 2560x1440 frame showing the in-match HUD with a green health bar of a known
// fill drawn over the bar's own region (Cue.HealthLevel), each sequence inside a Match that started a second before
// it, at 10 checks per second. The native 1920x1080 layout draws its paler bar at Cue.HealthLevelNative's spot.
public class HealthDetectionTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 22, 20, 0, 0, TimeSpan.FromHours(1));
    static readonly string Cues = Path.Combine(AppContext.BaseDirectory, "cues");
    static readonly string PlatesDir = FindPlatesDir();

    static string FindPlatesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(dir.FullName, "fixtures"))) dir = dir.Parent!;
        return Path.Combine(dir.FullName, "fixtures", "plates");
    }

    [Theory]
    [InlineData(100, "full")]
    [InlineData(80, "full")]
    [InlineData(79, "middle")]
    [InlineData(25, "middle")]
    [InlineData(24, "critical")]
    [InlineData(0, "critical")]
    public void The_step_boundaries_are_80_and_25_percent(int percent, string step) =>
        Assert.Equal(step, MatchDetector.HealthStep(percent));

    [Fact]
    public void The_first_health_value_is_learned_without_an_event()
    {
        Assert.Empty(Run(Health(100, 10)));
    }

    [Fact]
    public void Damage_through_the_levels_yields_one_event_per_change()
    {
        var events = Run(Health(100, 10), Health(50, 10), Health(10, 10));

        Assert.Equal(["health_middle", "health_critical"], events.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(1), Start.AddSeconds(2)], events.Select(e => e.OccurredAt));
        Assert.Equal(["50", "10"], events.Select(e => e.Data["health"]));
        Assert.Equal([2, 3], events.Select(e => e.Sequence));
        Assert.Single(events.Select(e => e.MatchId).Distinct());
    }

    [Fact]
    public void Healing_back_yields_one_event_per_change()
    {
        var events = Run(Health(100, 10), Health(50, 10), Health(100, 10));

        Assert.Equal(["health_middle", "health_full"], events.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(1), Start.AddSeconds(2)], events.Select(e => e.OccurredAt));
        Assert.Equal(["50", "100"], events.Select(e => e.Data["health"]));
    }

    [Theory]
    [InlineData(80, 1, "health_full")] // from critical: 80 % confirms full; from full (100) it would stay full
    [InlineData(79, 100, "health_middle")]
    [InlineData(25, 100, "health_middle")]
    [InlineData(24, 100, "health_critical")]
    public void A_drawn_bar_at_a_boundary_yields_its_step_and_its_percent(int percent, int before, string type)
    {
        // The drawn bar of exactly this percent, read back through the detector from a bar at another level:
        // its event type and its health value.
        var events = Run(Health(before, 10), Health(percent, 10));

        var health = Assert.Single(events);
        Assert.Equal(type, health.Type);
        Assert.Equal(percent.ToString(), health.Data["health"]);
    }

    [Fact]
    public void A_near_empty_bar_still_confirms_its_change()
    {
        // 2 % fills about 5 of the 240 columns; the change is a single health_critical.
        var events = Run(Health(100, 10), Health(2, 10));

        var health = Assert.Single(events);
        Assert.Equal("health_critical", health.Type);
        Assert.Equal("2", health.Data["health"]);
    }

    [Fact]
    public void A_clean_low_bar_still_confirms_when_the_other_layout_has_stronger_unreadable_green()
    {
        // Standard 2560x1440 layout: clean 2 % vivid bar alongside a stronger detached pale green patch in the native region.
        var standardFrame = Health(2, 1)[0];
        DrawDetachedPatch(standardFrame, Cue.HealthLevelNative, PaleGreen(55, 60, 240));
        var standardEvents = Run(Health(100, 10), Enumerable.Repeat(standardFrame, 3).ToArray());

        var standard = Assert.Single(standardEvents);
        Assert.Equal("health_critical", standard.Type);
        Assert.Equal("2", standard.Data["health"]);
        Assert.Equal(Start.AddSeconds(1), standard.OccurredAt);

        // Native 1920x1080 layout: clean 2 % pale bar alongside a stronger detached vivid green patch in the standard region.
        var nativeFrame = NativeHealth(2, 1)[0];
        DrawDetachedPatch(nativeFrame, Cue.HealthLevel, new Scalar(0, 200, 0));
        var nativeEvents = Run(NativeHealth(100, 10), Enumerable.Repeat(nativeFrame, 3).ToArray());

        var native = Assert.Single(nativeEvents);
        Assert.Equal("health_critical", native.Type);
        Assert.Equal("2", native.Data["health"]);
        Assert.Equal(Start.AddSeconds(1), native.OccurredAt);

        // Both layouts unreadable: detached patches in both regions must keep the previous level with no event.
        var bothUnreadable = BlankFrame();
        DrawDetachedPatch(bothUnreadable, Cue.HealthLevel, new Scalar(0, 200, 0));
        DrawDetachedPatch(bothUnreadable, Cue.HealthLevelNative, PaleGreen(55, 60, 240));
        Assert.Empty(Run(Health(100, 10), Enumerable.Repeat(bothUnreadable, 3).ToArray(), Health(100, 10)));
    }

    [Fact]
    public void A_direct_jump_from_full_to_critical_yields_a_single_health_critical()
    {
        var events = Run(Health(100, 10), Health(10, 10));

        var health = Assert.Single(events);
        Assert.Equal("health_critical", health.Type);
        Assert.Equal("10", health.Data["health"]);
    }

    [Fact]
    public void A_change_within_a_level_yields_nothing()
    {
        // 100 -> 85 -> 81 stays full; the level, not the percent, is what confirms.
        Assert.Empty(Run(Health(100, 10), Health(85, 10), Health(81, 10)));
    }

    [Fact]
    public void Flickering_for_fewer_than_K_checks_yields_nothing()
    {
        Assert.Empty(Run(Health(100, 10), Health(50, 2), Health(100, 10)));
    }

    [Fact]
    public void The_bar_gone_and_back_at_the_same_level_yields_nothing()
    {
        // Knocked down or a menu: the health bar is gone, so nothing is read and the level stays.
        Assert.Empty(Run(Health(100, 10), Blank(10), Health(100, 10)));
    }

    [Fact]
    public void A_confirmation_interrupted_by_a_gone_bar_starts_over_afterwards()
    {
        // Two checks of the new level confirm nothing; the bar going away drops the running count, and the two
        // checks after it are still not enough for the third: no event until K consecutive checks again.
        Assert.Empty(Run(Health(100, 10), Health(50, 2), Blank(1), Health(50, 2)));
        var events = Run(Health(100, 10), Health(50, 2), Blank(1), Health(50, 3));

        var health = Assert.Single(events);
        Assert.Equal("health_middle", health.Type);
        Assert.Equal("50", health.Data["health"]);
    }

    [Fact]
    public void A_bar_not_connected_to_its_left_edge_is_not_read()
    {
        // A green patch over the bar's spot (a scene object or a covered bar): no level, the last one stays.
        Assert.Empty(Run(Health(100, 10), Patch(10), Health(100, 10)));
    }

    [Fact]
    public void A_bar_with_green_beyond_its_fill_is_not_read()
    {
        // The fill ends at 90 % and more green shows at the bar's right edge: contradictory, nothing is read.
        Assert.Empty(Run(Health(100, 10), Contradiction(10), Health(100, 10)));
        // After it, a clean lower bar still confirms its change.
        var events = Run(Health(100, 10), Contradiction(10), Health(50, 10));

        var health = Assert.Single(events);
        Assert.Equal("health_middle", health.Type);
    }

    [Fact]
    public void Spectating_pauses_the_count_and_learns_the_level_again()
    {
        // The spectate label shows from its first check on; while it shows the Squad members' health must not be
        // read. The death it confirms is the Death event's business, not this test's.
        var events = Run(Health(100, 10), Spectating(10, 10), Spectating(100, 10), Health(100, 10));

        Assert.DoesNotContain(events, e => e.Type.StartsWith("health_") || e.Type.StartsWith("plates_"));
    }

    [Fact]
    public void Multiplayer_has_no_health_events()
    {
        var detector = new MatchDetector();
        var events = new List<GameEvent>();
        var i = 0;
        foreach (var image in Multiplayer(20).Concat(Health(100, 10)).Concat(Health(10, 10)))
            events.AddRange(detector.Process(new Frame(Start.AddMilliseconds(i++ * 100), image)));

        Assert.Equal(["match_started"], events.Select(e => e.Type)); // the round started, its health never does
    }

    [Fact]
    public void The_health_level_is_not_taken_into_the_next_Match()
    {
        var detector = new MatchDetector();
        RunWith(detector, Health(100, 10));
        detector.GameExited(Start.AddSeconds(1.1));
        // The warm-up of RunWith starts the next Match (its match_started is not returned), then a low bar follows.
        var events = RunWith(detector, Blank(10), Health(10, 10));

        Assert.Empty(events); // the level is learned again, full to critical across the Match end is no change
    }

    [Fact]
    public void Health_at_1920x1080_yield_the_same_events_as_at_2560x1440()
    {
        static Mat[] At1080p(Mat[] frames) => frames.Select(f => f.Resize(new Size(1920, 1080), 0, 0, InterpolationFlags.Area)).ToArray();

        var events = Run(At1080p(Health(100, 10)), At1080p(Health(50, 10)), At1080p(Health(10, 10)));

        Assert.Equal(["health_middle", "health_critical"], events.Select(e => e.Type));
        Assert.Equal(["50", "10"], events.Select(e => e.Data["health"]));
    }

    [Fact]
    public void Health_in_the_native_1920x1080_layout_yields_events_with_its_paler_green()
    {
        // The en_* uploads place the squad panel further left and draw a paler green (Cue.HealthLevelNative).
        var events = Run(NativeHealth(100, 10), NativeHealth(50, 10), NativeHealth(10, 10));

        Assert.Equal(["health_middle", "health_critical"], events.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(1), Start.AddSeconds(2)], events.Select(e => e.OccurredAt));
        Assert.Equal(["50", "10"], events.Select(e => e.Data["health"]));
    }

    [Fact]
    public void A_plate_change_at_unchanged_health_yields_no_health_event()
    {
        // plates-two and plates-one carry full health bars (100 % and about 90 %), both full.
        var events = Run(Plate("plates-two.png", 10), Plate("plates-one.png", 10));

        Assert.Equal(["plates_one"], events.Select(e => e.Type));
    }

    [Fact]
    public void A_health_change_at_unchanged_plates_yields_no_plate_event()
    {
        // No plate bar in these frames, so the plate count stays 0.
        var events = Run(Health(100, 10), Health(50, 10));

        Assert.Equal(["health_middle"], events.Select(e => e.Type));
    }

    // Snippets of the recordings from 2026-12-22 and 2026-12-23, where the bar is not the plain green.
    [Theory]
    [InlineData("full-over-bright.png")] // was read as 13 %, a false health_critical
    [InlineData("full-over-orange.png")]
    public void A_full_bar_over_a_bright_scene_stays_full(string file)
    {
        var (events, states) = EventsAndStates(Plate(file, 10), Plate("plates-two.png", 10), Plate(file, 10));

        Assert.Empty(events);
        Assert.Equal([(2, "full")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Fact]
    public void Critical_health_pulsing_between_salmon_and_white_yields_one_health_critical()
    {
        var pulse = Enumerable.Range(0, 5).SelectMany(_ => Plate("critical-salmon.png", 2).Concat(Plate("critical-white.png", 1))).ToArray();
        var events = Run(Plate("plates-one.png", 10), pulse);

        var health = Assert.Single(events);
        Assert.Equal("health_critical", health.Type);
        Assert.InRange(int.Parse(health.Data["health"]), 13, 16);
        Assert.Equal(Start.AddSeconds(1), health.OccurredAt);
    }

    [Fact]
    public void The_white_bar_while_healing_is_read_with_its_plates()
    {
        var states = States(Plate("plates-zero.png", 10), Plate("healing-white.png", 10), Plate("plates-two.png", 10));

        // plates-zero 48 %, healing at 76 % with two plates, then full.
        Assert.Equal([(0, "middle"), (2, "middle"), (2, "full")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Fact]
    public void A_scene_in_the_bars_colour_is_no_bar()
    {
        var scene = BlankFrame();
        Cv2.Rectangle(scene, new Rect(600, 1250, 400, 150), new Scalar(255, 255, 255), -1);

        Assert.Empty(States(Health(50, 10), Enumerable.Repeat(scene, 10).ToArray()).Skip(1));
    }

    [Fact]
    public void The_minimap_is_not_read_as_the_native_bar_once_the_usual_bar_was_seen()
    {
        // The usual bar is gone and a pale green patch of the minimap lies where the native layout has its bar.
        var minimap = BlankFrame();
        var region = Cue.HealthLevelNative.Region(minimap.Size());
        Cv2.Rectangle(minimap, new Rect(region.X, region.Y, 6, region.Height), PaleGreen(55, 60, 240), -1);

        Assert.Empty(Run(Health(100, 10), Enumerable.Repeat(minimap, 10).ToArray(), Health(100, 10)));
    }

    // The native 1920x1080 layout has its bars where the usual one has the minimap (MP-462240FCC5A5). Snippets of the
    // fixture clips, each at the size of its recording and at the other one.
    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void A_speck_of_the_minimap_is_no_critical_health(int width, int height)
    {
        // death-spectate_1106-2253 at 0.8 s: no bar on screen, 2 % were read.
        var (events, states) = EventsAndStates(At(width, height, MinimapSnippet("minimap-speck.png", new Point(396, 1316), 10)));

        Assert.Empty(events);
        Assert.Empty(states);
    }

    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void Sky_over_the_minimap_is_no_full_health_without_plates(int width, int height)
    {
        // match-start_1106-2253 at 4.2 s: the whole region has the pale bar's colour.
        var (events, states) = EventsAndStates(
            At(width, height, MinimapSnippet("sky-over-minimap.png", new Point(387, 1312), 10)), At(width, height, Plate("plates-one.png", 10)));

        Assert.Empty(events);
        Assert.Equal([(1, "full")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void The_native_bar_washed_out_over_the_sky_is_full(int width, int height)
    {
        // en_match-start_redsec-en2 at 8.4 s: near-white, no level was ever learned.
        var (events, states) = EventsAndStates(At(width, height, NativeSnippet("en-full-over-sky.png", 984, 10)));

        Assert.Empty(events);
        Assert.Equal([(1, "full")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void The_white_critical_bar_of_the_native_layout_yields_health_critical_and_no_plates(int width, int height)
    {
        // en_defeat_redsec-en2 at 0.2 s: 16 %, both blocks empty but tinted purple by the frame around the bar.
        var (events, states) = EventsAndStates(
            At(width, height, NativeSnippet("en-plates-two.png", 970, 10)), At(width, height, NativeSnippet("en-critical-white.png", 984, 10)));

        Assert.Equal(["plates_zero", "health_critical"], events.Select(e => e.Type));
        Assert.All(events, e => Assert.Equal(Start.AddSeconds(1), e.OccurredAt));
        Assert.InRange(int.Parse(events[1].Data["health"]), 15, 17);
        Assert.Equal([(2, "full"), (0, "critical")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Fact]
    public void A_state_read_from_the_minimap_is_withdrawn_once_the_usual_bar_is_seen()
    {
        // A long pale green shape on the minimap passes for the native bar; then the usual bar shows for just the K
        // checks that settle the layout and is gone again: nothing of the minimap may stay.
        var minimap = BlankFrame();
        var region = Cue.HealthLevelNative.Region(minimap.Size());
        Cv2.Rectangle(minimap, region, PaleGreen(55, 60, 240), -1);
        var frames = Enumerable.Repeat(minimap, 10).ToArray();

        var (events, states) = EventsAndStates(frames, Health(50, 3), Blank(10));
        Assert.Empty(events);
        Assert.Equal([(0, "full"), ((int?)null, (string?)null)], states.Select(s => (s.Plates, s.Health)).ToList());
        Assert.False(states[^1].Dead);

        // With the usual bar staying, its values follow, learned without an event.
        (events, states) = EventsAndStates(frames, Health(50, 10));
        Assert.Empty(events);
        Assert.Equal([(0, "full"), ((int?)null, (string?)null), (0, "middle")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    // After a redeploy the panel is back with a full health bar and an empty plate row, which fills 0.3-0.5 s later (2026-12-25 21-53-16 at 50.6 s, and at
    // every redeploy of the recordings of 2026-12-25 and 26).
    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void A_redeploy_that_fills_the_plate_row_late_yields_no_plates_zero(int width, int height)
    {
        var (events, states) = EventsAndStates(At(width, height, Plate("plates-one.png", 10)), At(width, height, Blank(50)),
            At(width, height, Plate("redeploy-plates-empty.png", 5)), At(width, height, Plate("plates-one.png", 10)));

        Assert.Empty(events);
        Assert.Equal([(1, "full")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void After_a_death_the_late_plate_row_is_not_learned_as_no_plates(int width, int height)
    {
        var (events, states) = EventsAndStates(At(width, height, Plate("plates-one.png", 10)), At(width, height, Spectating(100, 6)), At(width, height, Blank(60)),
            At(width, height, Plate("redeploy-plates-empty.png", 5)), At(width, height, Plate("plates-one.png", 10)));

        Assert.Equal(["death"], events.Select(e => e.Type));
        Assert.DoesNotContain(states, s => s.Plates == 0);
        Assert.Equal((1, "full", false), (states[^1].Plates, states[^1].Health, states[^1].Dead));
    }

    [Fact]
    public void Plates_really_gone_beside_a_full_bar_still_count_after_the_panel_comes_back()
    {
        // Held for a second after every return, not only the first; while the bar stays on screen nothing is held.
        var gone = Run(Plate("plates-one.png", 10), Blank(50), Plate("redeploy-plates-empty.png", 20), Plate("plates-one.png", 10), Blank(50), Plate("redeploy-plates-empty.png", 20));
        Assert.Equal(["plates_zero", "plates_one", "plates_zero"], gone.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(7), Start.AddSeconds(8), Start.AddSeconds(15)], gone.Select(e => e.OccurredAt));

        var direct = Run(Plate("plates-one.png", 10), Plate("redeploy-plates-empty.png", 10));
        Assert.Equal(Start.AddSeconds(1), Assert.Single(direct).OccurredAt);
    }

    [Fact]
    public void A_revive_at_half_health_reports_missing_plates_at_once()
    {
        var events = Run(Plate("plates-one.png", 10), Blank(50), Plate("plates-zero.png", 10)); // 48 %

        Assert.Equal(["plates_zero", "health_middle"], events.Select(e => e.Type));
        Assert.All(events, e => Assert.Equal(Start.AddSeconds(6), e.OccurredAt));
    }

    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void The_edge_of_the_alarm_frame_is_not_read_as_one_percent(int width, int height)
    {
        // 2026-12-25 22-15-51 at 294.5 s: the fill turns from green to white and only the frame's salmon edge matched.
        var events = Run(At(width, height, Health(100, 10)), At(width, height, Plate("critical-turning.png", 3)));

        var critical = Assert.Single(events, e => e.Type.StartsWith("health_"));
        Assert.Equal("health_critical", critical.Type);
        Assert.InRange(int.Parse(critical.Data["health"]), 17, 21);
    }

    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void A_real_last_sliver_of_health_is_read_as_such(int width, int height)
    {
        // 2026-12-25 22-15-51 at 330.9 s.
        var events = Run(At(width, height, Health(100, 10)), At(width, height, Plate("critical-sliver.png", 3)));

        Assert.InRange(int.Parse(Assert.Single(events, e => e.Type.StartsWith("health_")).Data["health"]), 1, 3);
    }

    // The shifted layout: the same panel 213 px (of 2560) further left (three uploads of 2026-11-29 to 2026-12-10). The usual
    // regions saw only the end of its bar: about 12 % and one plate for the whole Match.
    [Theory]
    [InlineData(2560, 1440)]
    [InlineData(1920, 1080)]
    public void The_panel_further_left_is_read_with_both_plates_and_its_whole_bar(int width, int height)
    {
        var (events, states) = EventsAndStates(At(width, height, ShiftedSnippet("shifted-plates-two.png", 10)),
            At(width, height, ShiftedSnippet("shifted-middle.png", 10)), At(width, height, ShiftedSnippet("shifted-critical-red.png", 10)));

        Assert.Equal(["plates_zero", "health_middle", "health_critical"], events.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(1), Start.AddSeconds(1), Start.AddSeconds(2)], events.Select(e => e.OccurredAt));
        Assert.InRange(int.Parse(events[1].Data["health"]), 53, 55);
        Assert.InRange(int.Parse(events[2].Data["health"]), 13, 15); // drawn in a saturated red with these colour settings
        Assert.Equal([(2, "full"), (0, "middle"), (0, "critical")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Fact]
    public void The_layout_is_found_again_in_the_next_Match()
    {
        var detector = new MatchDetector();
        var states = new List<PlayerState>();
        detector.StateChanged += states.Add;
        RunWith(detector, ShiftedSnippet("shifted-plates-two.png", 10));
        detector.GameExited(Start.AddSeconds(1.1));
        RunWith(detector, Plate("plates-one.png", 10));
        detector.GameExited(Start.AddSeconds(1.1));
        RunWith(detector, ShiftedSnippet("shifted-middle.png", 10));

        Assert.Equal([(2, "full"), (1, "full"), (0, "middle")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Fact]
    public void A_bar_like_shape_where_the_shifted_panel_lies_gives_way_to_the_usual_bar()
    {
        // The minimap of the usual layout lies there.
        var minimap = BlankFrame();
        Cv2.Rectangle(minimap, Cue.HealthLevelShifted.Region(minimap.Size()), new Scalar(0, 200, 0), -1);
        var (events, states) = EventsAndStates(Enumerable.Repeat(minimap, 10).ToArray(), Health(50, 10), Health(10, 10));

        Assert.Equal(["health_critical"], events.Select(e => e.Type));
        Assert.Equal([(0, "full"), ((int?)null, (string?)null), (0, "middle"), (0, "critical")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Theory]
    [InlineData(10, "critical")]
    [InlineData(100, "full")]
    public void A_usual_bar_is_read_from_the_first_check_of_a_Match(int percent, string level)
    {
        var (events, states) = EventsAndStates(Health(percent, 3));

        Assert.Empty(events);
        Assert.Equal(level, Assert.Single(states).Health);
    }

    [Fact]
    public void A_long_red_run_is_a_scene_and_no_health()
    {
        // The bar turns red at about a third; fire has the same colour.
        var fire = BlankFrame();
        var region = Cue.HealthLevel.Region(fire.Size());
        Cv2.Rectangle(fire, new Rect(region.X, region.Y, region.Width / 2, region.Height), new Scalar(0, 0, 255), -1);

        Assert.Empty(Run(Health(100, 10), Enumerable.Repeat(fire, 10).ToArray()));
    }

    static Mat[] ShiftedSnippet(string file, int checks) => Snippet(BlankFrame(), file, new Point(452, 1311), checks);

    [Fact]
    public void LastReading_holds_the_single_check_and_is_empty_without_a_bar()
    {
        var detector = new MatchDetector();
        RunWith(detector, Plate("plates-one.png", 1));
        Assert.Equal(1, detector.LastReading.Plates);
        Assert.Equal(100, detector.LastReading.Percent);

        detector.Process(new Frame(Start.AddSeconds(0.1), BlankFrame()));
        Assert.Equal((null, null), detector.LastReading);
    }

    static Mat[] At(int width, int height, Mat[] frames)
    {
        var frame = frames[0].Width == width ? frames[0] : frames[0].Resize(new Size(width, height), 0, 0, frames[0].Width > width ? InterpolationFlags.Area : InterpolationFlags.Linear);
        return Enumerable.Repeat(frame, frames.Length).ToArray();
    }

    // A snippet of the native layout's panel, cut at x 290 of a 1920x1080 frame.
    static Mat[] NativeSnippet(string file, int y, int checks) => Snippet(NativeHealth(0, 1)[0], file, new Point(290, y), checks);

    static Mat[] MinimapSnippet(string file, Point at, int checks) => Snippet(BlankFrame(), file, at, checks);

    static Mat[] Snippet(Mat frame, string file, Point at, int checks)
    {
        using var snippet = Cv2.ImRead(Path.Combine(PlatesDir, file));
        snippet.CopyTo(frame[new Rect(at, snippet.Size())]);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    [Fact]
    public void Plates_and_health_changing_together_yield_one_event_each()
    {
        // plates-zero carries health at about 48 %, middle.
        var events = Run(Plate("plates-two.png", 10), Plate("plates-zero.png", 10));

        Assert.Equal(["plates_zero", "health_middle"], events.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(1), Start.AddSeconds(1)], events.Select(e => e.OccurredAt));
        Assert.Equal("0", events[0].Data["plates"]);
        Assert.Equal("48", events[1].Data["health"]);
    }

    // The Player State: what the light sinks and the OBS plugin show next to the Game Events. It is reported once per
    // change and is no Game Event, so these tests run the same frames as the ones above and watch the states.
    [Fact]
    public void The_first_health_value_is_reported_once_as_a_state()
    {
        var (events, states) = EventsAndStates(Health(100, 10));

        Assert.Empty(events); // no Game Event: the JSON contract stays
        var state = Assert.Single(states);
        Assert.Equal(0, state.Plates);
        Assert.Equal("full", state.Health);
        Assert.False(state.Dead);
    }

    [Fact]
    public void A_state_is_reported_once_per_change_of_the_health_level()
    {
        // The same level again reports nothing, and a level that only flickers below K checks is not learned.
        var states = States(Health(100, 10), Health(100, 10), Health(50, 10), Health(50, 10), Health(10, 10));

        Assert.Equal(["full", "middle", "critical"], states.Select(s => s.Health));
    }

    [Fact]
    public void A_gone_health_bar_keeps_the_last_state()
    {
        var states = States(Health(100, 10), Blank(10), Health(50, 10));

        Assert.Equal(["full", "middle"], states.Select(s => s.Health));
    }

    [Fact]
    public void The_spectate_label_keeps_the_last_state_until_the_death_is_confirmed()
    {
        // The label pauses the counts from its first check on, while the death needs Spectating.K checks: the last
        // state stands and nothing new is reported for the Squad members' health.
        var states = States(Health(100, 10), Spectating(50, 2));

        Assert.Equal(["full"], states.Select(s => s.Health));
    }

    [Fact]
    public void Death_reports_a_dead_state_until_a_value_is_read_again()
    {
        // The death is confirmed while the label still shows (Spectating.K checks in, three more to follow): the dead
        // state arrives there, before a single frame without the label.
        var confirmed = States(Health(100, 10), Spectating(100, 6));
        Assert.Equal(2, confirmed.Count);
        var dead = confirmed[^1];
        Assert.True(dead.Dead);
        Assert.Null(dead.Plates);
        Assert.Null(dead.Health);

        // The bar back at 2 %, with no plates above it.
        var states = States(Health(100, 10), Spectating(100, 6), Blank(60), Health(2, 10));

        // The death: both values unknown, reported once.
        var deadAll = states[^2];
        Assert.True(deadAll.Dead);
        Assert.Null(deadAll.Plates);
        Assert.Null(deadAll.Health);
        // Dead stays through the blank frames, well past DeathRearm (5 s), and ends with the first level learned
        // again; the plates are read anew with it, they are not taken from before the death.
        var back = states[^1];
        Assert.False(back.Dead);
        Assert.Equal("critical", back.Health);
        Assert.Equal(0, back.Plates);
        Assert.Equal(3, states.Count);
    }

    [Fact]
    public void Multiplayer_reports_no_state()
    {
        var detector = new MatchDetector();
        var states = new List<PlayerState>();
        detector.StateChanged += states.Add;
        var i = 0;
        foreach (var image in Multiplayer(20).Concat(Health(100, 10)).Concat(Health(10, 10)))
            detector.Process(new Frame(Start.AddMilliseconds(i++ * 100), image));

        Assert.Empty(states); // the round started, its health never does
    }

    [Fact]
    public void The_state_is_not_taken_into_the_next_Match()
    {
        var detector = new MatchDetector();
        var states = new List<PlayerState>();
        detector.StateChanged += states.Add;
        RunWith(detector, Health(100, 10));
        detector.GameExited(Start.AddSeconds(1.1));
        // The warm-up of RunWith starts the next Match, then a low bar follows.
        RunWith(detector, Blank(10), Health(10, 10));

        Assert.Equal(["full", "critical"], states.Select(s => s.Health));
        Assert.NotEqual(states[0].MatchId, states[1].MatchId); // the new Match reports its own value, not the old one
    }

    // The states of a sequence, next to its events, on a fresh detector whose Match the warm-up of RunWith starts.
    static (List<GameEvent> Events, List<PlayerState> States) EventsAndStates(params Mat[][] segments) => EventsAndStates(new MatchDetector(), segments);

    static (List<GameEvent> Events, List<PlayerState> States) EventsAndStates(MatchDetector detector, params Mat[][] segments)
    {
        var states = new List<PlayerState>();
        detector.StateChanged += states.Add;
        return (RunWith(detector, segments), states);
    }

    static List<PlayerState> States(params Mat[][] segments) => EventsAndStates(segments).States;

    static List<GameEvent> Run(params Mat[][] segments) => RunWith(new MatchDetector(), segments);

    static List<GameEvent> RunWith(MatchDetector detector, params Mat[][] segments)
    {
        foreach (var (image, n) in Blank(10).Select((f, n) => (f, n)))
            detector.Process(new Frame(Start.AddMilliseconds((n - 10) * 100), image));
        var events = new List<GameEvent>();
        var i = 0;
        foreach (var image in segments.SelectMany(s => s))
            events.AddRange(detector.Process(new Frame(Start.AddMilliseconds(i++ * 100), image)));
        return events;
    }

    static Mat[] Blank(int checks) => Enumerable.Repeat(BlankFrame(), checks).ToArray();

    // The health bar of a known fill: green from the bar's left edge (x 672) rightwards, Cue.HealthLevel's rows.
    static Mat[] Health(int percent, int checks) => Fill(BlankFrame(), percent, checks);

    static Mat[] Fill(Mat frame, int percent, int checks)
    {
        var region = Cue.HealthLevel.Region(frame.Size());
        var width = (int)Math.Round(region.Width * percent / 100.0);
        Cv2.Rectangle(frame, new Rect(region.X, region.Y, width, region.Height), new Scalar(0, 200, 0), -1);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    // Green over the bar's rows but not connected to its left edge.
    static Mat[] Patch(int checks)
    {
        var frame = BlankFrame();
        var region = Cue.HealthLevel.Region(frame.Size());
        Cv2.Rectangle(frame, new Rect(region.X + region.Width * 2 / 3, region.Y, region.Width / 6, region.Height), new Scalar(0, 200, 0), -1);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    static void DrawDetachedPatch(Mat frame, Cue cue, Scalar colour)
    {
        var region = cue.Region(frame.Size());
        Cv2.Rectangle(frame, new Rect(region.X + region.Width / 2, region.Y, region.Width / 3, region.Height), colour, -1);
    }

    // A 90 % fill with more green at the bar's right edge: green beyond the run, contradictory.
    static Mat[] Contradiction(int checks)
    {
        var frame = BlankFrame();
        var region = Cue.HealthLevel.Region(frame.Size());
        Cv2.Rectangle(frame, new Rect(region.X, region.Y, region.Width * 9 / 10, region.Height), new Scalar(0, 200, 0), -1);
        Cv2.Rectangle(frame, new Rect(region.X + region.Width - region.Width / 12, region.Y, region.Width / 12, region.Height), new Scalar(0, 200, 0), -1);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    static Mat[] Spectating(int percent, int checks)
    {
        var frames = Health(percent, checks);
        using var label = Cv2.ImRead(Path.Combine(Cues, "de", "spectate_label.png"));
        label.CopyTo(frames[0][new Rect(Cue.Spectating.Region(frames[0].Size()).Location, label.Size())]);
        return frames;
    }

    static Mat[] Plate(string file, int checks)
    {
        // The snippet was cut at 0.260, 0.9105 of a 2560x1440 frame (PlateDetectionTests) and goes back there.
        var frame = BlankFrame();
        using var snippet = Cv2.ImRead(Path.Combine(PlatesDir, file));
        snippet.CopyTo(frame[new Rect((int)(0.260 * 2560), (int)(0.9105 * 1440), snippet.Width, snippet.Height)]);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    // A multiplayer round: the team score boxes at the top centre in team blue and red, the health bar below.
    static Mat[] Multiplayer(int checks) => Fill(MultiplayerFrame(), 100, checks);

    static Mat MultiplayerFrame()
    {
        var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(40, 40, 40));
        Cv2.Rectangle(frame, Cue.MpScoreBlue.Region(frame.Size()), new Scalar(255, 170, 0), -1); // team blue in HSV
        Cv2.Rectangle(frame, Cue.MpScoreRed.Region(frame.Size()), new Scalar(0, 0, 255), -1); // team red
        return frame;
    }

    // The native 1920x1080 layout on a 1920x1080 frame: the pale bar at Cue.HealthLevelNative's spot.
    static Mat[] NativeHealth(int percent, int checks)
    {
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(40, 40, 40));
        using var hud = Cv2.ImRead(Path.Combine(Cues, "in_match_hud.png"));
        var scaled = hud.Resize(new Size((int)(hud.Width * 0.75), (int)(hud.Height * 0.75)), 0, 0, InterpolationFlags.Area);
        scaled.CopyTo(frame[new Rect(Cue.InMatchHud.Region(frame.Size()).Location, scaled.Size())]);
        var region = Cue.HealthLevelNative.Region(frame.Size());
        var width = (int)Math.Round(region.Width * percent / 100.0);
        Cv2.Rectangle(frame, new Rect(region.X, region.Y, width, region.Height), PaleGreen(55, 60, 240), -1);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    // The BGR colour of an HSV colour, so the drawn bar sits inside the detector's pale band whatever the units.
    static Scalar PaleGreen(int h, int s, int v)
    {
        using var hsv = new Mat(1, 1, MatType.CV_8UC3, new Scalar(h, s, v));
        using var bgr = hsv.CvtColor(ColorConversionCodes.HSV2BGR);
        var px = bgr.At<Vec3b>(0, 0);
        return new Scalar(px[0], px[1], px[2]);
    }

    // In the middle of a Match: the in-match HUD shows at the left of the counter bar.
    static Mat BlankFrame()
    {
        var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(40, 40, 40));
        using var hud = Cv2.ImRead(Path.Combine(Cues, "in_match_hud.png"));
        hud.CopyTo(frame[new Rect(2190, 80, hud.Width, hud.Height)]);
        return frame;
    }
}