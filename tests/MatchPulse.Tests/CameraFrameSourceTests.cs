using OpenCvSharp;

namespace MatchPulse.Tests;

public class CameraFrameSourceTests
{
    static readonly DateTimeOffset Opened = new(2026, 11, 30, 21, 0, 0, TimeSpan.Zero);

    static Mat Picture(byte value) => new(64, 64, MatType.CV_8UC3, Scalar.All(value));

    [Fact]
    public void A_black_picture_is_not_a_game_picture_and_does_not_start_the_clock_again()
    {
        var watch = new PictureWatch(Opened);
        using var black = Picture(0);
        using var nearlyBlack = Picture((byte)PictureWatch.BlackTolerance);

        Assert.False(watch.Usable(black, Opened.AddSeconds(1)));
        Assert.False(watch.Usable(nearlyBlack, Opened.AddSeconds(9))); // still black
        Assert.True(watch.Blind(Opened.AddSeconds(10.5))); // 10 s without a game picture
        Assert.False(watch.Blind(Opened.AddSeconds(9)));
    }

    [Theory]
    [InlineData(0, false)]      // black
    [InlineData(8, false)]      // black within the tolerance
    [InlineData(9, true)]       // nearly black, but a picture
    [InlineData(128, true)]
    public void Only_a_picture_that_is_not_black_counts_as_a_game_picture(int value, bool usable)
    {
        using var image = Picture((byte)value);

        Assert.Equal(usable, new PictureWatch(Opened).Usable(image, Opened.AddSeconds(1)));
    }

    [Fact]
    public void An_unchanged_picture_is_not_a_game_picture_until_it_changes()
    {
        var watch = new PictureWatch(Opened);
        using var still = Picture(120);
        using var moved = Picture(200);

        Assert.True(watch.Usable(still, Opened.AddSeconds(1)));
        Assert.False(watch.Usable(still, Opened.AddSeconds(2))); // the same picture again
        Assert.False(watch.Blind(Opened.AddSeconds(10)));        // 9 s without a new picture
        Assert.True(watch.Blind(Opened.AddSeconds(11.5)));       // 10 s and more without a new picture
        Assert.True(watch.Usable(moved, Opened.AddSeconds(12)));
        Assert.False(watch.Blind(Opened.AddSeconds(12.5)));
    }

    [Fact]
    public void A_short_blackout_under_ten_seconds_does_not_count_as_missing()
    {
        var watch = new PictureWatch(Opened);
        using var game = Picture(150);
        using var gameAgain = Picture(151);
        using var black = Picture(0);

        Assert.True(watch.Usable(game, Opened.AddSeconds(1)));
        Assert.False(watch.Usable(black, Opened.AddSeconds(5)));
        Assert.False(watch.Blind(Opened.AddSeconds(9)));  // the blackout lasted 4 s
        Assert.True(watch.Usable(gameAgain, Opened.AddSeconds(10)));
        Assert.False(watch.Blind(Opened.AddSeconds(10.5)));
    }

    [Fact]
    public void A_picture_that_is_missing_after_good_ones_is_recognised_too()
    {
        var watch = new PictureWatch(Opened);
        using var game = Picture(150);
        using var gameAgain = Picture(151);
        using var black = Picture(0);

        Assert.True(watch.Usable(game, Opened.AddSeconds(1)));       // OBS shows the game
        Assert.True(watch.Usable(gameAgain, Opened.AddSeconds(2)));  // and keeps showing it
        Assert.False(watch.Blind(Opened.AddSeconds(5)));            // the game source is hidden at 3 s
        foreach (var at in new[] { 6.0, 8.0, 10.0 }) Assert.False(watch.Usable(black, Opened.AddSeconds(at)));
        Assert.False(watch.Blind(Opened.AddSeconds(12)));           // 9 s without a game picture
        Assert.True(watch.Blind(Opened.AddSeconds(13.5)));          // 10 s: OBS runs, but shows no game
    }

    [Fact]
    public void A_frozen_picture_after_good_ones_is_recognised_too()
    {
        var watch = new PictureWatch(Opened);
        using var frozen = Picture(150);
        using var moved = Picture(220);

        Assert.True(watch.Usable(frozen, Opened.AddSeconds(1))); // the last game picture
        foreach (var at in new[] { 2.0, 5.0, 8.0, 11.0 }) Assert.False(watch.Usable(frozen, Opened.AddSeconds(at))); // it never changes
        Assert.False(watch.Blind(Opened.AddSeconds(10.5)));      // 9 s without a game picture
        Assert.True(watch.Blind(Opened.AddSeconds(11.5)));       // 10 s and more: OBS shows a still placeholder or a stopped output
        Assert.True(watch.Usable(moved, Opened.AddSeconds(12))); // the game is there again
        Assert.False(watch.Blind(Opened.AddSeconds(12.5)));
    }

    [Fact]
    public void A_reopened_camera_that_still_shows_the_same_frozen_picture_keeps_the_notice()
    {
        // The Game Watcher keeps one PictureWatch for the OBS Virtual Camera across its reopenings after an exception.
        var watch = new PictureWatch(Opened);
        using var frozen = Picture(150);
        using var game = Picture(220);

        Assert.True(watch.Usable(frozen, Opened.AddSeconds(1)));       // the last game picture before OBS froze
        Assert.False(watch.Usable(frozen, Opened.AddSeconds(12)));     // the picture never changes
        Assert.True(watch.Blind(Opened.AddSeconds(11.5)));             // the notice appears and the camera run ends

        Assert.False(watch.Usable(frozen, Opened.AddSeconds(30)));     // the reopened camera still shows the frozen picture:
        Assert.True(CameraFrameSource.CountAsBlind(watch, true, Opened.AddSeconds(30.1))); // its first picture is no new one
        Assert.False(watch.Usable(frozen, Opened.AddSeconds(35)));     // still frozen: the notice stays while the attempts go on
        Assert.True(watch.Blind(Opened.AddSeconds(35.1)));

        Assert.True(watch.Usable(game, Opened.AddSeconds(40)));        // the game is there again
        Assert.False(watch.Blind(Opened.AddSeconds(40.5)));
    }

    [Fact]
    public void The_black_clock_only_runs_while_BF6_is_in_front()
    {
        var watch = new PictureWatch(Opened);
        using var black = Picture(0);
        using var game = Picture(150);

        Assert.False(watch.Usable(black, Opened.AddSeconds(1)));
        foreach (var at in new[] { 2.0, 20.0, 45.0, 60.0 })            // BF6 in the background: the clock does not run
            Assert.False(CameraFrameSource.CountAsBlind(watch, false, Opened.AddSeconds(at)));
        Assert.False(watch.Usable(black, Opened.AddSeconds(61)));      // BF6 comes to the front during a short blackout
        Assert.False(CameraFrameSource.CountAsBlind(watch, true, Opened.AddSeconds(63))); // 2 s without a picture: no notice
        Assert.True(CameraFrameSource.CountAsBlind(watch, true, Opened.AddSeconds(72)));  // it lasts: 10 s in front and more
        Assert.True(watch.Usable(game, Opened.AddSeconds(73)));
        Assert.False(CameraFrameSource.CountAsBlind(watch, false, Opened.AddSeconds(80)));// the game slips to the background again
        Assert.False(CameraFrameSource.CountAsBlind(watch, true, Opened.AddSeconds(85))); // 5 s of a later blackout: still fine
    }

    [Fact]
    public void The_brightness_of_a_picture_is_its_mean_value_over_all_channels()
    {
        using var half = Picture(100);
        using var black = Picture(0);
        using var empty = new Mat();

        Assert.Equal(100, PictureWatch.Brightness(half), 3);
        Assert.Equal(0, PictureWatch.Brightness(black), 3);
        Assert.Equal(0, PictureWatch.Brightness(empty), 3);
    }

    [Fact]
    public void DirectShow_devices_are_enumerated_without_opening_one()
    {
        var index = CameraFrameSource.FindIndex(); // null without OBS installed

        Assert.True(index is null or >= 0);
    }

    // The switch to the OBS Virtual Camera after the Windows capture brought no picture (GameWatcher).
    [Theory]
    [InlineData(true, "windows", 2, true)]     // the setting is on, the source is the Windows one, two failures in a row
    [InlineData(true, "windows", 1, false)]    // only the monitor failed: the game window is tried first
    [InlineData(true, "windows", 3, true)]
    [InlineData(false, "windows", 2, false)]   // the setting is off: the source stays and the notice appears
    [InlineData(true, "obsVirtualCamera", 2, false)] // already the OBS Virtual Camera
    public void The_source_switches_to_the_OBS_Virtual_Camera_only_when_it_is_asked_for_and_the_capture_failed_twice(
        bool autoSwitch, string source, int failures, bool expected)
    {
        Assert.Equal(expected, GameWatcher.ShouldSwitchToObsCamera(autoSwitch, source, failures));
    }

    [Fact]
    public void Failures_more_than_thirty_seconds_apart_are_counted_apart()
    {
        var blind = new GameWatcher.BlindTracker();

        Assert.Equal(1, blind.Fail(Opened));
        Assert.Equal(2, blind.Fail(Opened.AddSeconds(20)));            // the game window follows the monitor
        Assert.Equal(1, blind.Fail(Opened.AddSeconds(60)));            // a long pause between them starts again
        Assert.Equal(2, blind.Fail(Opened.AddSeconds(80)));
    }

    [Fact]
    public void A_picture_that_is_there_again_starts_the_failures_from_the_beginning()
    {
        var blind = new GameWatcher.BlindTracker();

        Assert.Equal(1, blind.Fail(Opened));
        Assert.Equal(1, blind.Failures);
        blind.Picture();                                          // the capture brings a picture again
        Assert.Equal(0, blind.Failures);
        Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        Assert.Equal(1, blind.Fail(Opened.AddSeconds(20)));      // one failure after a good picture: no switch yet
        Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        Assert.Equal(2, blind.Fail(Opened.AddSeconds(40)));      // two in a row now
        Assert.True(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
    }

    [Fact]
    public void Failures_with_a_picture_in_between_never_reach_the_switch()
    {
        var blind = new GameWatcher.BlindTracker();
        var at = Opened;
        for (var round = 0; round < 5; round++)
        {
            blind.Fail(at); at = at.AddSeconds(12);               // the capture brings no picture
            blind.Picture(); at = at.AddSeconds(12);              // and brings one again
            Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        }
    }

    [Fact]
    public void The_blind_clock_restarts_after_a_pause_while_keeping_a_frozen_picture_unchanged()
    {
        using var black = Picture(0);
        using var game = Picture(150);

        // Short blackout after resuming from a pause must not raise the OBS notice.
        var afterPause = new PictureWatch(Opened);
        Assert.True(afterPause.Usable(game, Opened.AddSeconds(1)));
        afterPause.Restart(Opened.AddSeconds(40));
        foreach (var at in new[] { 41.0, 45.0, 49.0 })
        {
            Assert.False(afterPause.Usable(black, Opened.AddSeconds(at)));
            Assert.False(CameraFrameSource.CountAsBlind(afterPause, true, Opened.AddSeconds(at)));
        }
        Assert.True(CameraFrameSource.CountAsBlind(afterPause, true, Opened.AddSeconds(50.5)));

        // Still-frozen frame after a pause gets a fresh 10 s grace, remains unchanged,
        // and stays immediately blind on a subsequent automatic reopening (no Restart).
        var frozenWatch = new PictureWatch(Opened);
        Assert.True(frozenWatch.Usable(game, Opened.AddSeconds(1)));
        frozenWatch.Restart(Opened.AddSeconds(40));
        Assert.False(frozenWatch.Usable(game, Opened.AddSeconds(41)));
        Assert.False(CameraFrameSource.CountAsBlind(frozenWatch, true, Opened.AddSeconds(49)));
        Assert.True(CameraFrameSource.CountAsBlind(frozenWatch, true, Opened.AddSeconds(50.5)));
        Assert.False(frozenWatch.Usable(game, Opened.AddSeconds(56)));
        Assert.True(CameraFrameSource.CountAsBlind(frozenWatch, true, Opened.AddSeconds(56)));
    }

    [Fact]
    public void Auto_switch_is_allowed_again_after_returning_to_Windows_capture()
    {
        var blind = new GameWatcher.BlindTracker();

        Assert.Equal(1, blind.Fail(Opened));
        Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        Assert.Equal(2, blind.Fail(Opened.AddSeconds(12)));
        Assert.True(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        blind.Reset(); // requested switch to OBS Virtual Camera

        // User switches manually back to Windows capture with no usable picture in between.
        blind.Reset();
        Assert.Equal(1, blind.Fail(Opened.AddSeconds(20)));
        Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        Assert.Equal(2, blind.Fail(Opened.AddSeconds(32)));
        Assert.True(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));

        // Reset also clears a partial streak (e.g. across a pause).
        blind.Reset();
        Assert.Equal(1, blind.Fail(Opened.AddSeconds(40)));
        Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
    }

    [Fact]
    public void No_frames_clock_only_runs_while_BF6_is_in_front()
    {
        var lastFrame = Opened;
        foreach (var at in new[] { 2.0, 20.0, 45.0, 60.0 }) // BF6 in the background: noFrames clock does not run
            Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, false, Opened.AddSeconds(at)));

        // Returning to BF6 does not trigger immediately; the full 10 s must pass in front.
        Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(60.5)));
        Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(65.0)));
        Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(70.0)));
        Assert.True(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(70.5)));

        // A partial foreground outage resets once BF6 goes to the background again.
        lastFrame = Opened.AddSeconds(70);
        Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(76.0)));
        Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, false, Opened.AddSeconds(76.0)));
        Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(82.0)));
        Assert.False(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(86.0)));
        Assert.True(CameraFrameSource.CountAsNoFrames(ref lastFrame, true, Opened.AddSeconds(86.5)));
    }

    [Fact]
    public void The_OBS_notice_is_not_shown_while_MatchPulse_is_paused_or_not_applicable()
    {
        var activeObs = new Config([], CaptureSource: "obsVirtualCamera", Active: true, NotifyOnProblems: true);
        var pausedObs = activeObs with { Active = false };
        var quietObs = activeObs with { NotifyOnProblems = false };
        var activeWindows = activeObs with { CaptureSource = "windows" };

        foreach (var state in new[] { "noPicture", "noFrames", "busy", "notFound" })
        {
            Assert.True(TrayApp.ShouldShowCaptureNotice(activeObs, "obsVirtualCamera", state));
            Assert.False(TrayApp.ShouldShowCaptureNotice(pausedObs, "obsVirtualCamera", state));
            Assert.False(TrayApp.ShouldShowCaptureNotice(quietObs, "obsVirtualCamera", state));
            Assert.False(TrayApp.ShouldShowCaptureNotice(activeWindows, "obsVirtualCamera", state));
            Assert.False(TrayApp.ShouldShowCaptureNotice(activeObs, "windows", state));
        }

        foreach (var state in new[] { "ok", "waiting", "wrongSize" })
            Assert.False(TrayApp.ShouldShowCaptureNotice(activeObs, "obsVirtualCamera", state));
    }

    [Theory]
    [InlineData(640, 480, false)]   // DirectShow's default: 4:3 and too small for the HUD
    [InlineData(1024, 576, false)]
    [InlineData(1920, 1440, false)]
    [InlineData(1280, 720, true)]
    [InlineData(1920, 1080, true)]
    [InlineData(2560, 1440, true)]
    public void Only_16_9_pictures_of_1280x720_or_more_are_usable(int width, int height, bool usable)
    {
        Assert.Equal(usable, CameraFrameSource.Usable(new OpenCvSharp.Size(width, height)));
    }

    [Fact]
    public void A_no_frame_background_camera_read_ends_cleanly_on_source_switch()
    {
        var now = Opened;
        var config = new Config([], CaptureSource: "obsVirtualCamera", Active: true);
        string? switchedTo = null;
        var guard = new GameWatcher.CameraReadGuard(() => config, "obsVirtualCamera", () => true, next => switchedTo = next);

        var frames = CameraFrameSource.ReadFrames(
            _ =>
            {
                now = now.AddSeconds(1);
                if (now >= Opened.AddSeconds(25)) config = config with { CaptureSource = "windows" };
                return false;
            },
            TimeSpan.Zero,
            CancellationToken.None,
            gameInFront: () => false,
            keepReading: () => guard.KeepReading(now),
            clock: () => now).ToList();

        Assert.Empty(frames);
        Assert.Equal("windows", switchedTo);
        Assert.Equal(Opened.AddSeconds(25), now);
    }

    [Fact]
    public void A_no_frame_background_camera_read_ends_cleanly_on_pause()
    {
        var now = Opened;
        var config = new Config([], CaptureSource: "obsVirtualCamera", Active: true);
        var guard = new GameWatcher.CameraReadGuard(() => config, "obsVirtualCamera", () => true);

        var frames = CameraFrameSource.ReadFrames(
            _ =>
            {
                now = now.AddSeconds(1);
                if (now >= Opened.AddSeconds(25)) config = config with { Active = false };
                return false;
            },
            TimeSpan.Zero,
            CancellationToken.None,
            gameInFront: () => false,
            keepReading: () => guard.KeepReading(now),
            clock: () => now).ToList();

        Assert.Empty(frames);
        Assert.Equal(Opened.AddSeconds(25), now);
    }

    [Fact]
    public void A_no_frame_background_camera_read_ends_cleanly_on_game_exit()
    {
        var now = Opened;
        var config = new Config([], CaptureSource: "obsVirtualCamera", Active: true);
        var running = true;
        var guard = new GameWatcher.CameraReadGuard(() => config, "obsVirtualCamera", () => running);

        var frames = CameraFrameSource.ReadFrames(
            _ =>
            {
                now = now.AddMilliseconds(200);
                if (now >= Opened.AddSeconds(25)) running = false;
                return false;
            },
            TimeSpan.Zero,
            CancellationToken.None,
            gameInFront: () => false,
            keepReading: () => guard.KeepReading(now),
            clock: () => now).ToList();

        Assert.Empty(frames);
        Assert.InRange(now, Opened.AddSeconds(25), Opened.AddSeconds(25) + GameWatcher.CameraReadGuard.GameCheckInterval);
    }

    [Fact]
    public void ReadFrames_preserves_the_ten_second_foreground_only_no_frames_rule()
    {
        var now = Opened;

        var error = Assert.Throws<CameraFrameSource.CameraException>(() =>
            CameraFrameSource.ReadFrames(
                _ =>
                {
                    now = now.AddSeconds(1);
                    return false;
                },
                TimeSpan.Zero,
                CancellationToken.None,
                gameInFront: () => now >= Opened.AddSeconds(30),
                keepReading: () => true,
                clock: () => now).ToList());

        Assert.Equal("noFrames", error.State);
        Assert.True(now > Opened.AddSeconds(40));
    }

    [Fact]
    public void ReadFrames_stops_cleanly_in_foreground_when_keepReading_turns_false_after_ten_seconds()
    {
        var now = Opened;
        var keepReading = true;

        var frames = CameraFrameSource.ReadFrames(
            _ =>
            {
                now = now.AddSeconds(1);
                if (now >= Opened.AddSeconds(12)) keepReading = false;
                return false;
            },
            TimeSpan.Zero,
            CancellationToken.None,
            gameInFront: () => true,
            keepReading: () => keepReading,
            clock: () => now).ToList();

        Assert.Empty(frames);
        Assert.Equal(Opened.AddSeconds(12), now);
    }

    [Fact]
    public void CameraReadGuard_throttles_game_checks_but_stops_immediately_on_pause_or_source_switch()
    {
        var config = new Config([], CaptureSource: "obsVirtualCamera", Active: true);
        var gameChecks = 0;
        var guard = new GameWatcher.CameraReadGuard(() => config, "obsVirtualCamera", () => { gameChecks++; return true; });

        Assert.True(guard.KeepReading(Opened));
        Assert.True(guard.KeepReading(Opened.AddMilliseconds(500)));
        Assert.Equal(1, gameChecks);

        Assert.True(guard.KeepReading(Opened.AddSeconds(1)));
        Assert.Equal(2, gameChecks);

        config = config with { Active = false };
        Assert.False(guard.KeepReading(Opened.AddMilliseconds(1100)));
        Assert.Equal(2, gameChecks);

        config = config with { Active = true, CaptureSource = "windows" };
        Assert.False(guard.KeepReading(Opened.AddMilliseconds(1200)));
        Assert.Equal(2, gameChecks);
    }
}
