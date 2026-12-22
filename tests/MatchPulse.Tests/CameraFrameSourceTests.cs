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

    static Mat SplitHorizontal(byte left, byte right)
    {
        var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(left));
        image[new Rect(32, 0, 32, 64)].SetTo(Scalar.All(right));
        return image;
    }

    static Mat WithPatch(int x, int y, byte background, byte patch)
    {
        var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(background));
        image[new Rect(x, y, 16, 16)].SetTo(Scalar.All(patch));
        return image;
    }

    static Mat SolidColor(byte b, byte g, byte r) => new(64, 64, MatType.CV_8UC3, new Scalar(b, g, r));

    [Fact]
    public void A_spatially_changed_picture_with_the_same_color_sum_counts_as_a_new_game_picture()
    {
        using var leftRight = SplitHorizontal(200, 20);
        using var rightLeft = SplitHorizontal(20, 200);
        using var topLeftPatch = WithPatch(0, 0, 40, 200);
        using var bottomRightPatch = WithPatch(48, 48, 40, 200);
        using var blue = SolidColor(200, 0, 0);
        using var red = SolidColor(0, 0, 200);

        // Split horizontal flip (identical per-channel and total sum).
        var splitWatch = new PictureWatch(Opened);
        Assert.True(splitWatch.Usable(leftRight, Opened.AddSeconds(1)));
        Assert.False(splitWatch.Usable(leftRight, Opened.AddSeconds(12)));
        Assert.True(splitWatch.Blind(Opened.AddSeconds(12)));
        Assert.True(splitWatch.Usable(rightLeft, Opened.AddSeconds(13)));
        Assert.False(splitWatch.Blind(Opened.AddSeconds(13.5)));

        // Moving patch (identical per-channel and total sum).
        var patchWatch = new PictureWatch(Opened);
        Assert.True(patchWatch.Usable(topLeftPatch, Opened.AddSeconds(1)));
        Assert.False(patchWatch.Usable(topLeftPatch, Opened.AddSeconds(12)));
        Assert.True(patchWatch.Blind(Opened.AddSeconds(12)));
        Assert.True(patchWatch.Usable(bottomRightPatch, Opened.AddSeconds(13)));
        Assert.False(patchWatch.Blind(Opened.AddSeconds(13.5)));

        // Channel swap (identical total sum).
        var colorWatch = new PictureWatch(Opened);
        Assert.True(colorWatch.Usable(blue, Opened.AddSeconds(1)));
        Assert.False(colorWatch.Usable(blue, Opened.AddSeconds(12)));
        Assert.True(colorWatch.Blind(Opened.AddSeconds(12)));
        Assert.True(colorWatch.Usable(red, Opened.AddSeconds(13)));
        Assert.False(colorWatch.Blind(Opened.AddSeconds(13.5)));
    }

    [Fact]
    public void Reopening_with_a_spatially_changed_same_sum_frame_reports_picture_recovery()
    {
        var watch = new PictureWatch(Opened);
        var now = Opened;
        var recoveries = 0;

        // First run: frozen frameA for > 10 s -> noPicture.
        var firstError = Assert.Throws<CameraFrameSource.CameraException>(() =>
            CameraFrameSource.ReadFrames(
                target =>
                {
                    now = now.AddSeconds(2);
                    using var frame = WithPatch(0, 0, 40, 200);
                    frame.CopyTo(target);
                    return true;
                },
                TimeSpan.Zero,
                CancellationToken.None,
                gameInFront: () => true,
                picture: () => recoveries++,
                watch: watch,
                clock: () => now).ToList());
        Assert.Equal("noPicture", firstError.State);
        Assert.Equal(1, recoveries); // only the very first frame

        // Second run: still-frozen frameA -> stays blind, no new recovery callback.
        var secondError = Assert.Throws<CameraFrameSource.CameraException>(() =>
            CameraFrameSource.ReadFrames(
                target =>
                {
                    now = now.AddSeconds(1);
                    using var frame = WithPatch(0, 0, 40, 200);
                    frame.CopyTo(target);
                    return true;
                },
                TimeSpan.Zero,
                CancellationToken.None,
                gameInFront: () => true,
                picture: () => recoveries++,
                watch: watch,
                clock: () => now).ToList());
        Assert.Equal("noPicture", secondError.State);
        Assert.Equal(1, recoveries);

        // Third run: spatially moved patch with identical color sum -> recognized as recovered picture.
        using var stop = new CancellationTokenSource();
        var delivered = CameraFrameSource.ReadFrames(
            target =>
            {
                now = now.AddSeconds(1);
                using var frame = WithPatch(48, 48, 40, 200);
                frame.CopyTo(target);
                stop.CancelAfter(0);
                return true;
            },
            TimeSpan.Zero,
            stop.Token,
            gameInFront: () => true,
            picture: () => recoveries++,
            watch: watch,
            clock: () => now).ToList();

        Assert.Empty(delivered); // cancelled after readFrame; test via non-cancelling read below
        Assert.Equal(1, recoveries);

        // Verify with a normal readFrame where stop is cancelled only after picture fires.
        using var stopAfterRecovery = new CancellationTokenSource();
        var frames = CameraFrameSource.ReadFrames(
            target =>
            {
                now = now.AddSeconds(1);
                using var frame = WithPatch(48, 48, 40, 200);
                frame.CopyTo(target);
                return true;
            },
            TimeSpan.Zero,
            stopAfterRecovery.Token,
            gameInFront: () => true,
            picture: () => { recoveries++; stopAfterRecovery.Cancel(); },
            watch: watch,
            clock: () => now).ToList();

        Assert.Single(frames);
        foreach (var f in frames) f.Image.Dispose();
        Assert.Equal(2, recoveries);
        Assert.False(watch.Blind(now));
    }

    sealed class FakeCapture(Func<Mat?> next, Action? onStep = null) : LiveFrameSource.ICapture
    {
        readonly LiveFrameSource.PictureTracker _tracker = new();
        readonly Rect[] _regions = [new Rect(0, 0, 64, 64)];
        public long Pictures { get; private set; }
        public LiveFrameSource.Counts Counts { get; set; }
        public string Mode => "fake capture";

        public Mat? Next(bool wantFull, out bool full, out bool picture)
        {
            full = wantFull;
            onStep?.Invoke();
            var image = next();
            if (image is null)
            {
                picture = false;
                var counts = Counts;
                counts.Nothing++;
                Counts = counts;
                return new Mat(64, 64, MatType.CV_8UC3, Scalar.All(0));
            }
            Pictures++;
            var c = Counts;
            c.Images++;
            picture = _tracker.Observe(image, _regions, ref c);
            Counts = c;
            return image;
        }

        public void Dispose() { }
    }

    [Fact]
    public void PictureTracker_treats_first_non_black_frame_as_baseline_and_detects_later_changes()
    {
        var tracker = new LiveFrameSource.PictureTracker();
        Rect[] regions = [new Rect(0, 0, 64, 64)];
        var counts = default(LiveFrameSource.Counts);

        using var black = Picture(0);
        using var start = SplitHorizontal(200, 20);
        using var moved = SplitHorizontal(20, 200);
        using var brighter = Picture(180);

        // Leading black frame counts as black and does not set baseline.
        Assert.False(tracker.Observe(black, regions, ref counts));
        Assert.Equal(1, counts.Black);
        Assert.Equal(0, counts.Unchanged);

        // First non-black frame sets baseline only: not a live picture, not unchanged.
        Assert.False(tracker.Observe(start, regions, ref counts));
        Assert.Equal(1, counts.Black);
        Assert.Equal(0, counts.Unchanged);

        // Repeating the frozen start frame counts as unchanged.
        Assert.False(tracker.Observe(start, regions, ref counts));
        Assert.Equal(1, counts.Unchanged);

        // Spatially changed frame with same color sum counts as a live picture.
        Assert.True(tracker.Observe(moved, regions, ref counts));

        // Brightness change counts as a live picture.
        Assert.True(tracker.Observe(brighter, regions, ref counts));
    }

    [Fact]
    public void Frozen_start_frame_after_monitor_failure_does_not_reset_auto_switch_streak()
    {
        var blind = new GameWatcher.BlindTracker();
        var now = Opened;

        // First failure: monitor capture.
        Assert.Equal(1, blind.Fail(now));
        Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));

        // Case A: window capture sends repeated identical non-black start frames.
        var errorRepeated = Assert.Throws<LiveFrameSource.NoPictureException>(() =>
            LiveFrameSource.ReadFrames(
                () => new FakeCapture(() => Picture(120), () => now = now.AddSeconds(2)),
                TimeSpan.Zero,
                CancellationToken.None,
                gameInFront: () => true,
                onPicture: blind.Picture,
                clock: () => now).ToList());
        Assert.Equal(2, blind.Fail(now));
        Assert.True(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        errorRepeated.Screen?.Dispose();

        // Case B: window capture sends one non-black start frame followed by nothing.
        blind.Reset();
        now = Opened;
        Assert.Equal(1, blind.Fail(now));
        var sentFirst = false;
        var errorSingle = Assert.Throws<LiveFrameSource.NoPictureException>(() =>
            LiveFrameSource.ReadFrames(
                () => new FakeCapture(() =>
                {
                    if (sentFirst) return null;
                    sentFirst = true;
                    return Picture(120);
                }, () => now = now.AddSeconds(2)),
                TimeSpan.Zero,
                CancellationToken.None,
                gameInFront: () => true,
                onPicture: blind.Picture,
                clock: () => now).ToList());
        Assert.Equal(2, blind.Fail(now));
        Assert.True(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        errorSingle.Screen?.Dispose();

        // Case C: black frame followed by frozen non-black start frames.
        blind.Reset();
        now = Opened;
        Assert.Equal(1, blind.Fail(now));
        var blackSent = false;
        var errorBlackThenFrozen = Assert.Throws<LiveFrameSource.NoPictureException>(() =>
            LiveFrameSource.ReadFrames(
                () => new FakeCapture(() =>
                {
                    if (!blackSent) { blackSent = true; return Picture(0); }
                    return Picture(120);
                }, () => now = now.AddSeconds(2)),
                TimeSpan.Zero,
                CancellationToken.None,
                gameInFront: () => true,
                onPicture: blind.Picture,
                clock: () => now).ToList());
        Assert.Equal(2, blind.Fail(now));
        Assert.True(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
        errorBlackThenFrozen.Screen?.Dispose();
    }

    [Fact]
    public void Live_changing_picture_after_monitor_failure_resets_auto_switch_streak()
    {
        var blind = new GameWatcher.BlindTracker();
        var now = Opened;

        // First failure: monitor capture.
        Assert.Equal(1, blind.Fail(now));

        // Window capture sends frame 1 (baseline) then a different frame 2 (live picture) -> resets streak.
        var index = 0;
        using var stop = new CancellationTokenSource();
        var frames = LiveFrameSource.ReadFrames(
            () => new FakeCapture(() => Picture((byte)(index++ == 0 ? 120 : 180)), () => now = now.AddSeconds(1)),
            TimeSpan.Zero,
            stop.Token,
            gameInFront: () => true,
            onPicture: () => { blind.Picture(); stop.Cancel(); },
            clock: () => now).ToList();

        Assert.Equal(2, frames.Count);
        foreach (var f in frames) f.Image.Dispose();
        Assert.Equal(0, blind.Failures);
        Assert.Equal(1, blind.Fail(now.AddSeconds(5)));
        Assert.False(GameWatcher.ShouldSwitchToObsCamera(true, "windows", blind.Failures));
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

        Assert.True(TrayApp.ShouldShowObsNotice(activeObs, show: true));
        Assert.False(TrayApp.ShouldShowObsNotice(activeObs, show: false));
        Assert.False(TrayApp.ShouldShowObsNotice(pausedObs, show: true));
        Assert.False(TrayApp.ShouldShowObsNotice(quietObs, show: true));
        Assert.False(TrayApp.ShouldShowObsNotice(activeWindows, show: true));

        foreach (var state in new[] { "noPicture", "noFrames", "busy", "notFound" })
        {
            var watch = new PictureWatch(Opened);
            Assert.Equal(GameWatcher.ObsNoticeAction.Keep, GameWatcher.EvaluateCameraNotice(state, watch, gameInFront: true, Opened.AddSeconds(10)));
            Assert.Equal(GameWatcher.ObsNoticeAction.Show, GameWatcher.EvaluateCameraNotice(state, watch, gameInFront: true, Opened.AddSeconds(10.1)));
            Assert.Equal(GameWatcher.ObsNoticeAction.Keep, GameWatcher.EvaluateCameraNotice(state, watch, gameInFront: false, Opened.AddSeconds(20)));
        }

        var wrongSizeWatch = new PictureWatch(Opened);
        Assert.Equal(GameWatcher.ObsNoticeAction.Close, GameWatcher.EvaluateCameraNotice("wrongSize", wrongSizeWatch, gameInFront: true, Opened.AddSeconds(12)));
        Assert.False(wrongSizeWatch.Blind(Opened.AddSeconds(21)));

        foreach (var state in new[] { "ok", "waiting" })
        {
            var watch = new PictureWatch(Opened);
            Assert.Equal(GameWatcher.ObsNoticeAction.Keep, GameWatcher.EvaluateCameraNotice(state, watch, gameInFront: true, Opened.AddSeconds(12)));
        }
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("notFound")]
    public void Camera_failure_reports_status_immediately_and_shows_notice_only_after_ten_seconds_in_foreground(string state)
    {
        var now = Opened;
        var watch = new PictureWatch(Opened);
        var reported = new List<(DateTimeOffset At, string State)>();
        var notices = new List<(DateTimeOffset At, bool Show)>();
        var waits = new List<TimeSpan>();

        // t = 0 s: status reported immediately, no notice yet; waits full 5 s.
        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            s => reported.Add((now, s)), show => notices.Add((now, show)),
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => { waits.Add(delay); now += delay; }, () => now);
        Assert.Single(reported);
        Assert.Equal((Opened, state), reported[0]);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(5), now);

        // t = 5 s: status reported immediately, still no notice; waits full 5 s to t = 10 s.
        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            s => reported.Add((now, s)), show => notices.Add((now, show)),
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => { waits.Add(delay); now += delay; }, () => now);
        Assert.Equal(2, reported.Count);
        Assert.Equal((Opened.AddSeconds(5), state), reported[1]);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(10), now);

        // t = 10 s: breaks early at 10.25 s to confirm before showing the notice.
        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            s => reported.Add((now, s)), show => notices.Add((now, show)),
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => { waits.Add(delay); now += delay; }, () => now);
        Assert.Equal(3, reported.Count);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(10.25), now);

        // t = 10.25 s: confirming failure shows notice(true) and waits the full 5 s retry delay.
        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            s => reported.Add((now, s)), show => notices.Add((now, show)),
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => { waits.Add(delay); now += delay; }, () => now);
        Assert.Equal(4, reported.Count);
        Assert.Equal([(Opened.AddSeconds(10.25), true)], notices);
        Assert.Equal(Opened.AddSeconds(15.25), now);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("notFound")]
    public void Camera_failure_in_background_reports_status_without_showing_notice_until_ten_seconds_in_foreground(string state)
    {
        var now = Opened;
        var watch = new PictureWatch(Opened);
        var reported = new List<string>();
        var notices = new List<bool>();
        var inFront = false;

        // 60 s in background (12 retry cycles): status reported every time, notice never shown.
        for (var i = 0; i < 12; i++)
            GameWatcher.HandleCameraFailure(state, watch, () => inFront, _ => true,
                reported.Add, notices.Add,
                TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
                delay => now += delay, () => now);

        Assert.Equal(12, reported.Count);
        Assert.All(reported, s => Assert.Equal(state, s));
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(60), now);

        // Game returns to foreground at t = 60 s: must wait a fresh > 10 s.
        inFront = true;
        GameWatcher.HandleCameraFailure(state, watch, () => inFront, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        GameWatcher.HandleCameraFailure(state, watch, () => inFront, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(70), now);

        GameWatcher.HandleCameraFailure(state, watch, () => inFront, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(70.25), now);

        GameWatcher.HandleCameraFailure(state, watch, () => inFront, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal([true], notices);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("notFound")]
    public void Mid_wait_background_dip_resets_the_ten_second_foreground_clock_for_camera_failure(string state)
    {
        var now = Opened;
        var watch = new PictureWatch(Opened);
        var notices = new List<bool>();
        bool InFront() => now < Opened.AddSeconds(6) || now >= Opened.AddSeconds(8);

        // Foreground 0..6, background 6..8 (observed during wait), foreground 8..10.
        GameWatcher.HandleCameraFailure(state, watch, InFront, _ => true,
            _ => { }, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        GameWatcher.HandleCameraFailure(state, watch, InFront, _ => true,
            _ => { }, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(10), now);

        // At t = 14 s (6 s after background ended): still no notice.
        GameWatcher.HandleCameraFailure(state, watch, InFront, _ => true,
            _ => { }, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(15), now);

        // Last background tick was 7.75 s, so notice becomes eligible right after 17.75 s (at 18.0 s).
        GameWatcher.HandleCameraFailure(state, watch, InFront, _ => true,
            _ => { }, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Empty(notices);
        Assert.Equal(Opened.AddSeconds(18), now);

        GameWatcher.HandleCameraFailure(state, watch, InFront, _ => true,
            _ => { }, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal([true], notices);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("notFound")]
    public void Already_shown_notice_is_neither_retriggered_nor_closed_when_camera_fails_in_background(string state)
    {
        var now = Opened.AddSeconds(11);
        var watch = new PictureWatch(Opened);
        var reported = new List<string>();
        var notices = new List<bool>();

        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal([true], notices);

        // BF6 moves to background while camera keeps failing: UI status updates, notice is neither shown again nor closed.
        GameWatcher.HandleCameraFailure(state, watch, () => false, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);

        Assert.Equal([state, state], reported);
        Assert.Equal([true], notices);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("notFound")]
    public void Wrong_size_closes_notice_and_restarts_clock_for_subsequent_camera_failure(string state)
    {
        var now = Opened.AddSeconds(11);
        var watch = new PictureWatch(Opened);
        var reported = new List<string>();
        var notices = new List<bool>();

        GameWatcher.HandleCameraFailure("wrongSize", watch, () => true, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal(["wrongSize"], reported);
        Assert.Equal([false], notices);
        Assert.Equal(Opened.AddSeconds(16), now);

        // Subsequent busy/notFound at t = 16 s gets a fresh 10 s (from t = 16 s -> 26 s).
        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal([false], notices);
        Assert.Equal(Opened.AddSeconds(21), now);

        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal([false], notices);
        Assert.Equal(Opened.AddSeconds(26), now);

        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal([false], notices);
        Assert.Equal(Opened.AddSeconds(26.25), now);

        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => true,
            reported.Add, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => now += delay, () => now);
        Assert.Equal([false, true], notices);
        Assert.Equal(Opened.AddSeconds(31.25), now);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("notFound")]
    public void HandleCameraFailure_stops_retry_wait_cleanly_when_keepReading_turns_false(string state)
    {
        var now = Opened;
        var watch = new PictureWatch(Opened);
        var keepReading = true;
        var notices = new List<bool>();

        GameWatcher.HandleCameraFailure(state, watch, () => true, _ => keepReading,
            _ => { }, notices.Add,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250),
            delay => { now += delay; if (now >= Opened.AddSeconds(1)) keepReading = false; }, () => now);

        Assert.Equal(Opened.AddSeconds(1), now);
        Assert.Empty(notices);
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
                gameInFront: () => now > Opened.AddSeconds(30),
                keepReading: () => true,
                clock: () => now).ToList());

        Assert.Equal("noFrames", error.State);
        Assert.Equal(Opened.AddSeconds(41), now);
    }

    [Fact]
    public void ReadFrames_stops_cleanly_in_foreground_when_keepReading_turns_false_after_ten_seconds()
    {
        var now = Opened;
        var keepReading = true;

        var frames = CameraFrameSource.ReadFrames(
            _ =>
            {
                now = now.AddSeconds(12);
                keepReading = false;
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
