using System.Text.Json;
using OpenCvSharp;

namespace MatchPulse.Tests;

// Replays the clips in fixtures/clips and compares the Game Events with the clip's .expected.json.
public class FixtureClipTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 22, 20, 0, 0, TimeSpan.FromHours(1));

    // Expected offsets were measured on the Kill Marker; the Kill Badge settles 0.4-0.6 s later.
    const double KillBadgeLagTolerance = 0.75;

    // Clips without the in-match HUD on screen need a Match that started earlier.
    static readonly string[] StartedMatchClips = ["kill_jammer_1119-2047"];

    // Known miss on the English third-party footage (see ticket 07's comments): its defeat emblem shows
    // another player's cosmetic badge inside the shield.
    static readonly string[] KnownMisses = ["en_defeat_redsec-en2"];

    static IEnumerable<string> ClipNames() =>
        Directory.GetFiles(Clips, "*.expected.json").Select(f => Path.GetFileName(f)[..^".expected.json".Length]).Except(KnownMisses);

    public static TheoryData<string> AllClips() => new(ClipNames());

    [Theory]
    [MemberData(nameof(AllClips))]
    public void Clip_yields_its_expected_Game_Events(string clip)
    {
        var expected = ExpectedEvents(clip);

        var events = Replay(clip);

        Assert.Equal(expected.Select(e => e.Type), events.Select(e => e.Type));
        foreach (var ((type, offset, data), actual) in expected.Zip(events))
        {
            var tolerance = type is "kill" or "knockdown" ? KillBadgeLagTolerance : 0.5;
            Assert.InRange((actual.OccurredAt - Start).TotalSeconds, offset - tolerance, offset + tolerance);
            Assert.Equal(data, actual.Data);
        }
        Assert.Equal(Enumerable.Range(events.FirstOrDefault()?.Sequence ?? 1, events.Count), events.Select(e => e.Sequence));
        Assert.True(events.Select(e => e.MatchId).Distinct().Count() <= 1);
    }

    [Fact]
    public void Full_Match_yields_match_started_its_kills_and_match_ended_under_one_matchId()
    {
        // A Match from the helicopter intro to the victory screen, replayed clip after clip by one Match Detector.
        var detector = new MatchDetector();
        var events = new List<GameEvent>();
        var at = Start;
        foreach (var clip in new[] { "match-start_1106-2253", "kill_direct_1108-2157", "kill_finish-downed_1105-2236", "victory_1108-2157" })
        {
            var last = at;
            foreach (var frame in ReplayFrameSource.Read(Path.Combine(Clips, clip + ".mkv"), at, checksPerSecond: 10))
                using (frame.Image)
                {
                    events.AddRange(detector.Process(frame));
                    last = frame.Timestamp;
                }
            at = last.AddSeconds(0.1);
        }

        // The Player has one plate in the first clip and two in the second, so the change is sent at the clip change.
        Assert.Equal(["match_started", "plates_two", "kill", "kill", "match_ended"], events.Select(e => e.Type));
        Assert.Equal([1, 2, 3, 4, 5], events.Select(e => e.Sequence));
        Assert.Single(events.Select(e => e.MatchId).Distinct());
        Assert.Equal("victory", events[^1].Data["result"]);
    }

    // The critical bar of the native 1920x1080 layout pulses between white and salmon (en_defeat_redsec-en2 until 2.6 s). The
    // clip starts at critical health, which is only learned, so a clip of the same recording with a full bar runs before it.
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    public void Pulsing_critical_health_in_the_native_layout_yields_one_health_critical(int width, int height)
    {
        var detector = new MatchDetector(gameLanguage: "en");
        var states = new List<PlayerState>();
        detector.StateChanged += states.Add;
        var events = new List<GameEvent>();
        var (at, critical) = (Start, Start);
        foreach (var clip in new[] { "en_knock-then-kill_redsec-en2", "en_defeat_redsec-en2" })
        {
            critical = at;
            var last = at;
            foreach (var frame in ReplayFrameSource.Read(Path.Combine(Clips, clip + ".mkv"), at, checksPerSecond: 10))
                using (frame.Image)
                {
                    using var sized = frame.Image.Resize(new Size(width, height), 0, 0, InterpolationFlags.Linear);
                    events.AddRange(detector.Process(frame with { Image = sized }));
                    last = frame.Timestamp;
                }
            at = last.AddSeconds(0.1);
        }

        var changes = events.Where(e => e.Type.StartsWith("health_") || e.Type.StartsWith("plates_")).ToList();
        Assert.Equal(["plates_zero", "health_critical"], changes.Select(e => e.Type).OrderDescending());
        Assert.All(changes, e => Assert.InRange((e.OccurredAt - critical).TotalSeconds, 0, 0.5));
        Assert.InRange(int.Parse(changes.Single(e => e.Type == "health_critical").Data["health"]), 14, 18);
        Assert.Equal((2, "full"), (states[0].Plates, states[0].Health));
        Assert.Equal((0, "critical"), (states[^1].Plates, states[^1].Health));
    }

    static readonly string[] KillClips =
    [
        "kill_direct_1108-2157",
        "kill_finish-downed_1105-2236",
        "kill_knock-then-finish_1105-2236",
        "kill_jammer_1119-2047",
        "knock_squad-finishes_1108-2157",
        "squad-kill-wipes-players-knock_1108-2157",
        "kill_then-wipe-credit_1105-2139",
        "en_squad-credit_redsec-en2",
    ];

    // Without the kill counter flash (no REDSEC counter bar), the Kill Badge alone must find every kill.
    public static TheoryData<string, bool> KillClipsWithAndWithoutCounterFlash()
    {
        var data = new TheoryData<string, bool>();
        foreach (var clip in KillClips)
        {
            data.Add(clip, true);
            data.Add(clip, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(KillClipsWithAndWithoutCounterFlash))]
    public void Clip_yields_its_expected_kills(string clip, bool killCounterFlash)
    {
        var expected = ExpectedKillOffsets(clip);

        var kills = Replay(clip, killCounterFlash: killCounterFlash).Where(e => e.Type == "kill").ToList();

        Assert.Equal(expected.Count, kills.Count);
        foreach (var (offset, kill) in expected.Zip(kills))
            Assert.InRange((kill.OccurredAt - Start).TotalSeconds, offset - KillBadgeLagTolerance, offset + KillBadgeLagTolerance);
    }

    // The game at 1920x1080 draws the same HUD at 0.75 of the 2560x1440 size; downscaled clips stand in for it.
    [Theory]
    [MemberData(nameof(ClipsAt1440p))]
    public void Clip_at_1920x1080_yields_the_same_Game_Events(string clip)
    {
        var at1440p = Replay(clip).Select(e => (e.Type, e.OccurredAt, string.Join(",", e.Data)));

        var at1080p = Replay(clip, resizeTo: new Size(1920, 1080)).Select(e => (e.Type, e.OccurredAt, string.Join(",", e.Data)));

        Assert.Equal(at1440p, at1080p);
    }

    public static TheoryData<string> ClipsAt1440p() => new(ClipNames().Where(c => !c.StartsWith("en_")));

    [Theory]
    [InlineData("kill_jammer_1119-2047", 2.2)] // Knockdown Badge from 1.5 s under a Jammer
    public void Knockdown_Badge_queued_behind_a_Kill_Badge_yields_no_kill_of_its_own(string clip, double until)
    {
        Assert.DoesNotContain(Replay(clip, until), e => e.Type == "kill");
    }

    // The Match Detector uses the clip's game language from its .expected.json.
    static List<GameEvent> Replay(string clip, double until = double.MaxValue, bool killCounterFlash = true, Size? resizeTo = null)
    {
        var detector = new MatchDetector(killCounterFlash: killCounterFlash, gameLanguage: Expected(clip).GetProperty("gameLanguage").GetString()!);
        if (StartedMatchClips.Contains(clip)) StartMatch(detector);
        var events = new List<GameEvent>();
        foreach (var frame in ReplayFrameSource.Read(Path.Combine(Clips, clip + ".mkv"), Start, checksPerSecond: 10))
        {
            using (frame.Image)
            {
                if ((frame.Timestamp - Start).TotalSeconds >= until) break;
                if (resizeTo is { } size)
                {
                    using var resized = frame.Image.Resize(size, 0, 0, InterpolationFlags.Area);
                    events.AddRange(detector.Process(frame with { Image = resized }));
                }
                else events.AddRange(detector.Process(frame));
            }
        }
        return events;
    }

    static JsonElement Expected(string clip) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Clips, clip + ".expected.json"))).RootElement;

    // A Match started a minute before the clip, from frames showing the in-match HUD.
    static void StartMatch(MatchDetector detector)
    {
        using var hud = Cv2.ImRead(Path.Combine(AppContext.BaseDirectory, "cues", "in_match_hud.png"));
        using var frame = new Mat(1440, 2560, MatType.CV_8UC3, new Scalar(40, 40, 40));
        hud.CopyTo(frame[new Rect(2190, 80, hud.Width, hud.Height)]);
        for (var i = 0; i < 10; i++)
            Assert.DoesNotContain(detector.Process(new Frame(Start.AddSeconds(-60 + 0.1 * i), frame)), e => e.Type != "match_started");
    }

    static List<(string Type, double Offset, Dictionary<string, string> Data)> ExpectedEvents(string clip)
    {
        return Expected(clip).GetProperty("events").EnumerateArray()
            .Select(e => (e.GetProperty("type").GetString()!, e.GetProperty("offset").GetDouble(),
                e.GetProperty("data").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)))
            .ToList();
    }

    static List<double> ExpectedKillOffsets(string clip)
    {
        return Expected(clip).GetProperty("events").EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "kill")
            .Select(e => e.GetProperty("offset").GetDouble())
            .ToList();
    }

    static string Clips
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!Directory.Exists(Path.Combine(dir.FullName, "fixtures"))) dir = dir.Parent!;
            return Path.Combine(dir.FullName, "fixtures", "clips");
        }
    }
}
