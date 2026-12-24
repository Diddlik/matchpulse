using OpenCvSharp;

namespace MatchPulse.Tests;

// Synthetic frame sequences: a plain 2560x1440 frame showing the in-match HUD with the plate bar snippets from
// fixtures/plates (cut from the fixture clips, plate and health bar only) pasted over the Player's plate bar.
// Each sequence runs inside a Match that started a second before it, at 10 checks per second.
public class PlateDetectionTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 22, 20, 0, 0, TimeSpan.FromHours(1));
    static readonly string Cues = Path.Combine(AppContext.BaseDirectory, "cues");

    // The snippets were cut at 0.260, 0.9105 of a 2560x1440 frame; they go back to exactly that spot.
    static readonly Point PlateSpot = new((int)(0.260 * 2560), (int)(0.9105 * 1440));

    [Fact]
    public void The_first_plate_value_is_learned_without_an_event()
    {
        Assert.Empty(Run(Plates("plates-two.png", 10)));
    }

    // The snippets carry health bars of their own (plates-two and plates-one full, plates-zero at about 48 %), so a
    // change of the plates to or from plates-zero.png also changes the health level; these tests follow the plate
    // events only, the health levels are covered in HealthDetectionTests.
    static IEnumerable<GameEvent> Plates_(IEnumerable<GameEvent> events) => events.Where(e => e.Type.StartsWith("plates_"));

    [Fact]
    public void Two_to_one_to_zero_yields_one_event_per_change()
    {
        var events = Run(Plates("plates-two.png", 10), Plates("plates-one.png", 10), Plates("plates-zero.png", 10));

        var plates = Plates_(events).ToList();
        Assert.Equal(["plates_one", "plates_zero"], plates.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(1), Start.AddSeconds(2)], plates.Select(e => e.OccurredAt));
        Assert.Equal(["1", "0"], plates.Select(e => e.Data["plates"]));
        Assert.Single(events.Select(e => e.MatchId).Distinct());
    }

    [Fact]
    public void Zero_to_one_to_two_yields_one_event_per_change()
    {
        var events = Run(Plates("plates-zero.png", 10), Plates("plates-one.png", 10), Plates("plates-two.png", 10));

        Assert.Equal(["plates_one", "plates_two"], Plates_(events).Select(e => e.Type));
        Assert.Equal(["1", "2"], Plates_(events).Select(e => e.Data["plates"]));
    }

    [Fact]
    public void A_direct_jump_from_two_to_zero_yields_a_single_plates_zero()
    {
        var events = Run(Plates("plates-two.png", 10), Plates("plates-zero.png", 10));

        var plates = Assert.Single(Plates_(events));
        Assert.Equal("plates_zero", plates.Type);
        Assert.Equal("0", plates.Data["plates"]);
    }

    [Fact]
    public void A_damaged_plate_counts_until_it_is_empty()
    {
        // plate-sliver: the left plate full, 5 % left of the right one; plate-damaged: 28 % left of the last one.
        var events = Plates_(Run(Plates("plates-two.png", 10), Plates("plate-sliver.png", 10), Plates("plate-damaged.png", 10), Plates("plates-zero.png", 10))).ToList();

        Assert.Equal(["plates_one", "plates_zero"], events.Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(2), Start.AddSeconds(3)], events.Select(e => e.OccurredAt));
    }

    [Fact]
    public void Flickering_for_fewer_than_K_checks_yields_nothing()
    {
        Assert.Empty(Run(Plates("plates-two.png", 10), Plates("plates-one.png", 2), Plates("plates-two.png", 10)));
    }

    [Fact]
    public void The_plate_bar_gone_keeps_the_last_value()
    {
        // Knocked down or a menu: the health bar is gone, so nothing is read.
        Assert.Empty(Run(Plates("plates-two.png", 10), Blank(10), Plates("plates-two.png", 10)));
    }

    [Fact]
    public void A_confirmation_interrupted_by_a_gone_bar_starts_over_afterwards()
    {
        // Two checks of the new value confirm nothing; the bar going away drops the running count, and the two
        // checks after it are still not enough for the third: no event until K consecutive checks again.
        Assert.Empty(Run(Plates("plates-two.png", 10), Plates("plates-one.png", 2), Blank(1), Plates("plates-one.png", 2)));
        // The third consecutive check after the interruption confirms the change.
        var events = Run(Plates("plates-two.png", 10), Plates("plates-one.png", 2), Blank(1), Plates("plates-one.png", 3));

        var plates = Assert.Single(events);
        Assert.Equal("plates_one", plates.Type);
        Assert.Equal("1", plates.Data["plates"]);
    }

    [Fact]
    public void A_different_value_after_the_plate_bar_was_gone_is_a_change()
    {
        var events = Run(Plates("plates-two.png", 10), Blank(10), Plates("plates-zero.png", 10));

        var plates = Assert.Single(Plates_(events));
        Assert.Equal("plates_zero", plates.Type);
        Assert.Equal(Start.AddSeconds(2), plates.OccurredAt);
    }

    [Fact]
    public void Spectating_pauses_the_count_and_learns_the_value_again()
    {
        // The spectate label shows from its first check on; while it shows the Squad members' plates must not be read.
        var events = Run(Plates("plates-two.png", 10), Spectating("plates-zero.png", 10), Spectating("plates-two.png", 10), Plates("plates-two.png", 10));

        Assert.DoesNotContain(events, e => e.Type.StartsWith("plates_") || e.Type.StartsWith("health_"));
    }

    [Fact]
    public void Multiplayer_has_no_plate_events()
    {
        // No REDSEC warm-up here: the round itself starts the Match, and the plate bar shows while it runs.
        var detector = new MatchDetector();
        var events = new List<GameEvent>();
        var i = 0;
        foreach (var image in Multiplayer(20).Concat(Plates("plates-two.png", 10)).Concat(Plates("plates-zero.png", 10)))
            events.AddRange(detector.Process(new Frame(Start.AddMilliseconds(i++ * 100), image)));

        Assert.Equal(["match_started"], events.Select(e => e.Type)); // the round started, its plates never do
    }

    [Fact]
    public void The_plate_value_is_not_taken_into_the_next_Match()
    {
        var detector = new MatchDetector();
        RunWith(detector, Plates("plates-two.png", 10));
        detector.GameExited(Start.AddSeconds(1.1));
        // The warm-up of RunWith starts the next Match (its match_started is not returned), then plates-zero follows.
        var events = RunWith(detector, Blank(10), Plates("plates-zero.png", 10));

        Assert.Empty(events); // the value is learned again, two to zero across the Match end is no change
    }

    // The Player State: the plates and the health level of the same frame in one record, reported once per change
    // and no Game Event. The snippets carry health bars of their own (plates-two and plates-one full, plates-zero at
    // about 48 %), so these frames also change the health level; the health is covered in HealthDetectionTests.
    [Fact]
    public void The_first_plate_value_is_reported_once_as_a_state()
    {
        var (events, states) = EventsAndStates(Plates("plates-two.png", 10));

        Assert.Empty(events);
        var state = Assert.Single(states);
        Assert.Equal(2, state.Plates);
        Assert.False(state.Dead);
    }

    [Fact]
    public void A_state_is_reported_once_per_change_of_the_plates()
    {
        var states = States(Plates("plates-two.png", 10), Plates("plates-one.png", 10), Plates("plates-zero.png", 10), Plates("plates-zero.png", 10));

        Assert.Equal([2, 1, 0], states.Select(s => s.Plates));
    }

    [Fact]
    public void A_gone_plate_bar_keeps_the_last_state()
    {
        var states = States(Plates("plates-two.png", 10), Blank(10), Plates("plates-two.png", 10));

        Assert.Single(states);
        Assert.Equal(2, states[0].Plates);
    }

    [Fact]
    public void Plates_and_health_changing_together_are_one_state()
    {
        // plates-zero carries health at about 48 %: both readings of the same frame confirm together, one report.
        var states = States(Plates("plates-two.png", 10), Plates("plates-zero.png", 10));

        Assert.Equal([(2, "full"), (0, "middle")], states.Select(s => (s.Plates, s.Health)).ToList());
    }

    [Fact]
    public void Death_keeps_the_state_dead_until_a_plate_is_read_again()
    {
        var states = States(Plates("plates-two.png", 10), Spectating("plates-two.png", 6), Blank(60), Plates("plates-zero.png", 10));

        var dead = states[^2];
        Assert.True(dead.Dead);
        Assert.Null(dead.Plates);
        var back = states[^1];
        Assert.False(back.Dead);
        Assert.Equal(0, back.Plates);
        Assert.Equal(3, states.Count);
    }

    [Fact]
    public void Multiplayer_reports_no_plate_state()
    {
        // No REDSEC warm-up here: the round itself starts the Match, and the plate bar shows while it runs.
        var detector = new MatchDetector();
        var states = new List<PlayerState>();
        detector.StateChanged += states.Add;
        var i = 0;
        foreach (var image in Multiplayer(20).Concat(Plates("plates-two.png", 10)).Concat(Plates("plates-zero.png", 10)))
            detector.Process(new Frame(Start.AddMilliseconds(i++ * 100), image));

        Assert.Empty(states);
    }

    [Fact]
    public void The_plate_state_is_not_taken_into_the_next_Match()
    {
        var detector = new MatchDetector();
        var states = new List<PlayerState>();
        detector.StateChanged += states.Add;
        RunWith(detector, Plates("plates-two.png", 10));
        detector.GameExited(Start.AddSeconds(1.1));
        // The warm-up of RunWith starts the next Match, then plates-zero follows.
        RunWith(detector, Blank(10), Plates("plates-zero.png", 10));

        Assert.Equal([2, 0], states.Select(s => s.Plates));
        Assert.NotEqual(states[0].MatchId, states[1].MatchId);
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

    [Fact]
    public void Plates_at_1920x1080_yield_the_same_events_as_at_2560x1440()
    {
        static Mat[] At1080p(Mat[] frames) => frames.Select(f => f.Resize(new Size(1920, 1080), 0, 0, InterpolationFlags.Area)).ToArray();

        var events = Run(At1080p(Plates("plates-two.png", 10)), At1080p(Plates("plates-one.png", 10)), At1080p(Plates("plates-zero.png", 10)));

        Assert.Equal(["plates_one", "plates_zero"], Plates_(events).Select(e => e.Type));
        Assert.Equal(["1", "0"], Plates_(events).Select(e => e.Data["plates"]));
    }

    [Fact]
    public void Plates_in_the_native_1920x1080_layout_yield_the_same_events_as_at_2560x1440()
    {
        // The en_* uploads place the squad panel further left (Cue.PlatesLeftNative &c.) and draw the health bar in
        // a paler green. The snippets fixtures/plates/en-*.png are cut from them at exactly that position. None of
        // them shows zero plates with the health bar visible, so for zero the empty grey block is composited from
        // the measured right block of en-plates-one.png onto the left one.
        var events = Run(NativePlates("en-plates-two.png", 10), NativePlates("en-plates-one.png", 10), NativePlates("en-plates-zero.png", 10));

        Assert.Equal(["plates_one", "plates_zero"], Plates_(events).Select(e => e.Type));
        Assert.Equal([Start.AddSeconds(1), Start.AddSeconds(2)], Plates_(events).Select(e => e.OccurredAt));
        Assert.Equal(["1", "0"], Plates_(events).Select(e => e.Data["plates"]));
    }

    // The panel snippet of the native 1920x1080 layout on a 1920x1080 frame, at the spot the en_* clips show it.
    static readonly Point NativePlateSpot = new(290, 970);

    static Mat[] NativePlates(string file, int checks)
    {
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(40, 40, 40));
        // Zero plates: no en_* frame shows the health bar with both blocks empty, so en-plates-one.png is the base
        // and its measured grey right block is copied onto the left one. The blocks of the snippet: 88 px wide,
        // x 304-392 and 398-486, y 984-996 of the frame, so crop-relative x 14 and 108 at y 14.
        using var snippet = Cv2.ImRead(Path.Combine(PlatesDir, file == "en-plates-zero.png" ? "en-plates-one.png" : file));
        if (file == "en-plates-zero.png")
        {
            using var empty = new Mat(snippet, new Rect(108, 14, 88, 12));
            empty.CopyTo(snippet[new Rect(14, 14, 88, 12)]);
        }
        snippet.CopyTo(frame[new Rect(NativePlateSpot, snippet.Size())]);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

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

    // The in-match HUD with the plate bar snippets (plates-zero has no bar, so the plate bar is unreadable).
    static Mat[] Plates(string file, int checks)
    {
        var frame = BlankFrame();
        using var snippet = Cv2.ImRead(Path.Combine(PlatesDir, file));
        snippet.CopyTo(frame[new Rect(PlateSpot, snippet.Size())]);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    // The plate bar with the spectate label over the scene.
    static Mat[] Spectating(string file, int checks)
    {
        var frame = BlankFrame();
        using var snippet = Cv2.ImRead(Path.Combine(PlatesDir, file));
        snippet.CopyTo(frame[new Rect(PlateSpot, snippet.Size())]);
        using var label = Cv2.ImRead(Path.Combine(Cues, "de", "spectate_label.png"));
        label.CopyTo(frame[new Rect(Cue.Spectating.Region(frame.Size()).Location, label.Size())]);
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    // A multiplayer round: the team score boxes at the top centre in team blue and red, and the plate bar below.
    static Mat[] Multiplayer(int checks)
    {
        var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(40, 40, 40));
        using var snippet = Cv2.ImRead(Path.Combine(PlatesDir, "plates-two.png"));
        snippet.CopyTo(frame[new Rect(PlateSpot, snippet.Size())]);
        Cv2.Rectangle(frame, Cue.MpScoreBlue.Region(frame.Size()), new Scalar(255, 170, 0), -1); // team blue in HSV
        Cv2.Rectangle(frame, Cue.MpScoreRed.Region(frame.Size()), new Scalar(0, 0, 255), -1); // team red
        return Enumerable.Repeat(frame, checks).ToArray();
    }

    // In the middle of a Match: the in-match HUD shows at the left of the counter bar.
    static Mat BlankFrame()
    {
        var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(40, 40, 40));
        using var hud = Cv2.ImRead(Path.Combine(Cues, "in_match_hud.png"));
        hud.CopyTo(frame[new Rect(2190, 80, hud.Width, hud.Height)]);
        return frame;
    }

    static string PlatesDir
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!Directory.Exists(Path.Combine(dir.FullName, "fixtures"))) dir = dir.Parent!;
            return Path.Combine(dir.FullName, "fixtures", "plates");
        }
    }
}