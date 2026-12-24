using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace MatchPulse;

/// <summary>
/// Game Watcher: waits for <c>bf6.exe</c>, captures the monitor its window is on while it runs, and ends a
/// running Match when it exits. It only enumerates processes and looks up the window's monitor; it never
/// opens, reads or injects into the game process.
/// </summary>
public static class GameWatcher
{
    static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    // Match Name: the lobby header is read this often while no Match runs; reads older than NameFreshFor at match_started
    // belong to an earlier lobby (the REDSEC lobby and helicopter intro, or a multiplayer briefing, take a few minutes).
    static readonly TimeSpan NameReadEvery = TimeSpan.FromSeconds(2), NameFreshFor = TimeSpan.FromMinutes(5);

    /// <summary>Runs until <paramref name="stop"/> is cancelled. <paramref name="gameRunning"/> is told when <c>bf6.exe</c> starts and exits.
    /// <paramref name="config"/> is read each time <c>bf6.exe</c> starts, so changed settings apply from the next game run without restarting MatchPulse.
    /// When stopped during a Match, <c>match_ended</c> with <c>reason: stopped</c> is dispatched before returning.
    /// With <see cref="Config.Diagnostics"/>, unconfirmed Kill cases are saved to <see cref="DiagnosticSnapshots.DefaultFolder"/> (diagnostic mode).</summary>
    /// With <see cref="Config.LiveMonitor"/> (read at each kill), a full-screen picture of each kill is saved to
    /// <see cref="KillPictures.DefaultFolder"/> and reported to <paramref name="killPicture"/>.
    /// <c>match_started</c> carries the Match Name read in the lobby as <c>data.mode</c> and <c>data.map</c>; names not in
    /// <see cref="Config.MatchNames"/> yet are reported to <paramref name="newMatchNames"/>.
    /// <paramref name="preview"/> gets full frames while the live monitor's live picture is open.
    /// <see cref="Config.CaptureSource"/> is read before each capture and once a second while capturing: a change switches the source at once.
    /// <paramref name="capture"/> is told the source in use and its state (see <see cref="UiHub.SetCapture"/>) immediately.
    /// <paramref name="obsNoPictureNotice"/> tells when the staying top-left OBS restart notice should be shown (<c>true</c>, after
    /// <see cref="PictureWatch.NoPictureAfter"/> without a usable picture while BF6 is in front) or closed (<c>false</c>).
    /// With <see cref="Config.AutoSwitchToObsCamera"/>, <paramref name="autoSwitchToObs"/> is called when the Windows capture brought
    /// no picture twice in a row, with no picture that was there in between, and the OBS Virtual Camera is installed: the source then
    /// changes to <c>obsVirtualCamera</c> without a restart.
    /// <paramref name="playerState"/> gets the Player's REDSEC state (plates, health, dead) each time it changes; it is not a Game Event.
    internal static void Run(Func<Config> config, Action<GameEvent> dispatch, ILogger log, CancellationToken stop, Action<bool>? gameRunning = null, Action<GameEvent, string>? killPicture = null,
        Action<IReadOnlyList<string>>? newMatchNames = null, LivePreview? preview = null, Action<string, string>? capture = null, Action? autoSwitchToObs = null, Action<bool>? obsNoPictureNotice = null,
        Action<PlayerState>? playerState = null)
    {
        log.LogInformation("Waiting for bf6.exe");
        while (!stop.IsCancellationRequested)
        {
            var window = FindGameWindow();
            if (window == 0)
            {
                stop.WaitHandle.WaitOne(Poll);
                continue;
            }

            var monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
            var settings = config();
            var checksPerSecond = settings.ChecksPerSecond;
            var diagnosticsFolder = settings.Diagnostics ? DiagnosticSnapshots.DefaultFolder : null;
            log.LogInformation("bf6.exe started on monitor {Monitor}: watching at {Checks} checks/s", monitor, checksPerSecond);
            gameRunning?.Invoke(true);
            var detector = new MatchDetector(log, hudLostAfter: TimeSpan.FromSeconds(settings.HudLostAfterSeconds), gameLanguage: settings.GameLanguage, killMarkerColor: settings.KillMarkerColor);
            if (playerState is not null) detector.StateChanged += playerState;
            using var snapshots = diagnosticsFolder is null ? null : new DiagnosticSnapshots(diagnosticsFolder, log);
            if (snapshots is not null)
            {
                detector.Unconfirmed += snapshots.Write;
                log.LogInformation("Diagnostic mode: snapshots go to {Folder}", diagnosticsFolder);
            }
            var pictures = new KillPictures(KillPictures.DefaultFolder, log);
            var names = MatchNames.Create(settings.GameLanguage);
            if (names is null) log.LogWarning("Windows has no OCR for game language {Language}: Match Names are not read", settings.GameLanguage);
            var nameReads = new List<(DateTimeOffset At, string Mode, string Map)>();
            var nextNameRead = DateTimeOffset.MinValue;
            var inMatch = false;
            GameEvent? lastEvent = null;
            var protection = new CaptureProtectionLog(log);
            var paused = false;
            var blind = new BlindTracker();
            PictureWatch? cameraWatch = null; // the OBS Virtual Camera's blind clock, kept across reopenings: a camera that still shows the
                                              // same frozen picture does not end the notice with its first picture of the new run
            CompositionNudge? nudge = null; // from the first missing picture until the game exits
            var captureWindow = false; // switched at each missing picture: the monitor (Desktop Duplication) or the game window (Windows.Graphics.Capture)
            string? shownSource = null, cameraProblem = null; // the last OBS Virtual Camera problem logged, so a repeated one is logged once
            var nextVirtualCamera = DateTimeOffset.MinValue; // OBS asked to start its virtual camera at most this often
            string? virtualCameraProblem = null;
            while (!stop.IsCancellationRequested && IsGameRunning())
            {
                var currentWindow = FindGameWindow();
                if (currentWindow != 0)
                {
                    window = currentWindow;
                    monitor = MonitorFromWindow(window, MonitorDefaultToNearest);
                }
                var active = config().Active;
                ObserveProtection(currentWindow, active);
                // Paused (Config.Active off): no capture and no Game Events; a running Match ends with reason "stopped".
                if (!active)
                {
                    if (!paused)
                    {
                        paused = true;
                        log.LogInformation("MatchPulse paused: capture stopped");
                        foreach (var gameEvent in detector.Stopped(DateTimeOffset.Now))
                        {
                            lastEvent = gameEvent;
                            dispatch(gameEvent);
                        }
                        inMatch = false;
                    }
                    stop.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500));
                    continue;
                }
                if (paused)
                {
                    paused = false;
                    cameraWatch?.Restart(DateTimeOffset.Now);
                    blind.Reset();
                    cameraProblem = null;
                    log.LogInformation("MatchPulse active again: capture resumed");
                }
                if (currentWindow == 0)
                {
                    cameraWatch?.Restart(DateTimeOffset.Now);
                    stop.WaitHandle.WaitOne(Poll);
                    continue;
                }
                var source = config().CaptureSource;
                if (source != shownSource)
                {
                    shownSource = source;
                    if (source == "obsVirtualCamera") cameraWatch = null;
                    if (source == "windows") captureWindow = false;
                    blind.Reset();
                    cameraProblem = null;
                    log.LogInformation("Picture source: {Source}", source);
                    capture?.Invoke(source, "waiting"); // a failing source keeps showing its problem while it is retried
                    obsNoPictureNotice?.Invoke(false);
                }
                var cameraGuard = source == "obsVirtualCamera"
                    ? new CameraReadGuard(config, source, IsGameRunning, next => log.LogInformation("Picture source changed to {Source}: switching", next))
                    : null;
                try
                {
                    var nextCheck = DateTimeOffset.MinValue;
                    var first = true;
                    var ok = false; // the picture is there: reported once, then again only after a problem
                    void ReportOk()
                    {
                        if (ok) return;
                        ok = true;
                        first = false;
                        cameraProblem = null;
                        capture?.Invoke(source, "ok");
                        obsNoPictureNotice?.Invoke(false);
                    }
                    if (source == "obsVirtualCamera") StartVirtualCamera();
                    var frames = source == "obsVirtualCamera"
                        ? CameraFrameSource.Read(checksPerSecond, stop, CameraSize(), size => log.LogInformation("OBS Virtual Camera: first picture {Width}x{Height}", size.Width, size.Height),
                            () => GetForegroundWindow() == window,
                            // The Virtual Camera can run and still show nothing: "ok" only with the first picture that is a game picture,
                            // so a repeated one does not make the notice flicker. A picture that is there again also ends the run of
                            // capture failures before it, so the source only switches after two failures without one in between.
                            () => { blind.Picture(); ReportOk(); },
                            // The same watch in every reopening of this game run: a camera that still shows the frozen picture of the
                            // last run does not count its first picture as new, and the notice stays up until a picture returns.
                            cameraWatch ??= new PictureWatch(DateTimeOffset.Now),
                            () => cameraGuard!.KeepReading(DateTimeOffset.Now))
                        : LiveFrameSource.Read(monitor, checksPerSecond, stop, [MatchNames.Region, .. snapshots is null ? [] : DiagnosticSnapshots.Regions], () => pictures.Wanted || preview?.Wanted == true,
                            () => GetForegroundWindow() == window, captureWindow ? window : 0, blind.Picture);
                    foreach (var frame in frames)
                        using (frame.Image)
                        {
                            // The Windows capture brings a picture with its first frame; the camera only with a game picture (the callback),
                            // so a black or frozen first frame of the camera does not end the notice.
                            if (first && source != "obsVirtualCamera") ReportOk();
                            if (!config().Active)
                            {
                                cameraWatch?.Restart(DateTimeOffset.Now);
                                break;
                            }
                            if (pictures.Save(frame) is { } saved) killPicture?.Invoke(saved.Kill, saved.Path);
                            preview?.Offer(frame);
                            snapshots?.Add(frame);
                            if (!inMatch && names is not null && frame.Timestamp >= nextNameRead)
                            {
                                nextNameRead = frame.Timestamp + NameReadEvery;
                                if (names.Read(frame.Image) is { } read) nameReads.Add((frame.Timestamp, read.Mode, read.Map));
                            }
                            foreach (var detected in detector.Process(frame))
                            {
                                var gameEvent = detected;
                                if (gameEvent.Type == "match_started")
                                {
                                    inMatch = true;
                                    gameEvent = Named(gameEvent, nameReads, config().MatchNames, newMatchNames, log);
                                    nameReads.Clear();
                                }
                                else if (gameEvent.Type == "match_ended") inMatch = false;
                                lastEvent = gameEvent;
                                dispatch(gameEvent);
                                if (gameEvent.Type == "kill" && config().LiveMonitor) pictures.Request(gameEvent);
                            }
                            if (frame.Timestamp < nextCheck) continue;
                            if (!IsGameRunning()) break;
                            var observed = FindGameWindow();
                            ObserveProtection(observed, true);
                            if (observed != window || MonitorFromWindow(observed, MonitorDefaultToNearest) != monitor)
                            {
                                log.LogInformation("bf6.exe window or monitor changed: restarting capture");
                                break;
                            }
                            if (source == "obsVirtualCamera") StartVirtualCamera();
                            if (config().CaptureSource != source)
                            {
                                log.LogInformation("Picture source changed to {Source}: switching", config().CaptureSource);
                                break;
                            }
                            nextCheck = frame.Timestamp + TimeSpan.FromSeconds(1);
                        }
                    if (!config().Active) cameraWatch?.Restart(DateTimeOffset.Now);
                }
                catch (CameraFrameSource.CameraException e)
                {
                    if (!config().Active)
                    {
                        cameraWatch?.Restart(DateTimeOffset.Now);
                        continue;
                    }
                    if (config().CaptureSource != source || !IsGameRunning()) continue;
                    // The Player controls OBS: retry every few seconds, logging a repeated problem once.
                    if (cameraProblem != e.Message) log.LogWarning("{Problem}; retrying. Start the virtual camera in OBS with output type Source and the BF6 game source", e.Message);
                    cameraProblem = e.Message;
                    HandleCameraFailure(
                        e.State,
                        cameraWatch ??= new PictureWatch(DateTimeOffset.Now),
                        () => GetForegroundWindow() == window,
                        now => !stop.IsCancellationRequested && (cameraGuard?.KeepReading(now) ?? true),
                        state => capture?.Invoke(source, state),
                        show => obsNoPictureNotice?.Invoke(show),
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromMilliseconds(250),
                        delay => stop.WaitHandle.WaitOne(delay),
                        () => DateTimeOffset.Now);
                }
                catch (TimeoutException e)
                {
                    capture?.Invoke(source, "noPicture");
                    // First try quietly: put the Composition Nudge over the game (anew each time, it may have lost the top)
                    // and have Windows redraw the game window's frame (the window only, never the game process).
                    // Then warn once per game run; the capture keeps restarting quietly.
                    nudge?.Dispose();
                    nudge = new CompositionNudge(System.Windows.Forms.Screen.FromHandle(window).Bounds);
                    var failures = blind.Fail(DateTimeOffset.Now);
                    // Second failure in a row (the monitor and then the game window): with the setting on, the OBS Virtual Camera
                    // is the next source, when it is installed. The Player stays in control of OBS; MatchPulse only picks the source.
                    if (ShouldSwitchToObsCamera(config().AutoSwitchToObsCamera, source, failures) && CameraFrameSource.FindIndex() is { } cameraIndex)
                    {
                        blind.Reset();
                        log.LogInformation("No picture from {Source} after {Failures} tries while bf6.exe is in front ({Reason}): switching the picture source to the OBS Virtual Camera (device {Index})",
                            source, failures, e.Message, cameraIndex);
                        autoSwitchToObs?.Invoke();
                    }
                    else if (failures == 1)
                        log.LogInformation("No picture from monitor {Monitor} while bf6.exe is in front ({Reason}): keeping the game composed, redrawing its window and restarting capture", monitor, e.Message);
                    else if (failures == 2)
                        log.LogWarning("No picture from monitor {Monitor} for {Seconds} s while bf6.exe is in front ({Reason}); capture restarts. See capture protection entries for the observed window state",
                            monitor, LiveFrameSource.NoPictureAfter.TotalSeconds, e.Message);
                    if (e is LiveFrameSource.NoPictureException missing)
                        using (missing.Screen)
                            if (failures <= 3) Diagnose(missing, window, log);
                    Redraw(window);
                    captureWindow = !captureWindow;
                    log.LogInformation("Capture switches to {Source}", captureWindow ? "the bf6 window" : "the monitor");
                    stop.WaitHandle.WaitOne(Poll);
                }
                catch (Exception e)
                {
                    if (source == "obsVirtualCamera") log.LogWarning(e, "Capture of OBS Virtual Camera failed; retrying");
                    else log.LogWarning(e, "Capture of monitor {Monitor} failed; retrying", monitor);
                    stop.WaitHandle.WaitOne(Poll);
                }
            }
            nudge?.Dispose();
            if (stop.IsCancellationRequested)
            {
                foreach (var gameEvent in detector.Stopped(DateTimeOffset.Now)) dispatch(gameEvent);
                return;
            }

            log.LogInformation("bf6.exe exited: watching stopped");
            foreach (var gameEvent in detector.GameExited(DateTimeOffset.Now)) dispatch(gameEvent);
            gameRunning?.Invoke(false);

            // With the OBS connection on (OBS plugin), starts the virtual camera when it is off; it is never stopped, OBS stays the Player's.
            // In the background, at most every 10 s, so the checks go on; a repeated failure is logged once.
            void StartVirtualCamera()
            {
                var obs = config().Obs;
                if (!obs.Enabled || DateTimeOffset.Now < nextVirtualCamera) return;
                nextVirtualCamera = DateTimeOffset.Now + TimeSpan.FromSeconds(10);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (await ObsSink.StartVirtualCameraAsync(obs, stop)) log.LogInformation("OBS virtual camera started");
                        virtualCameraProblem = null;
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
                    {
                        if (virtualCameraProblem != e.Message) log.LogWarning("OBS virtual camera could not be started ({Reason})", e.Message);
                        virtualCameraProblem = e.Message;
                    }
                });
            }

            // The OBS output size when the OBS connection is on and tells it, else the default.
            OpenCvSharp.Size CameraSize()
            {
                var obs = config().Obs;
                if (obs.Enabled)
                    try
                    {
                        var (width, height) = ObsSink.OutputSizeAsync(obs, stop).GetAwaiter().GetResult();
                        if (width > 0 && height > 0) return new(width, height);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        log.LogInformation("OBS output size unknown ({Reason}): asking the camera for {Width}x{Height}", e.Message, CameraFrameSource.DefaultSize.Width, CameraFrameSource.DefaultSize.Height);
                    }
                return CameraFrameSource.DefaultSize;
            }

            void ObserveProtection(IntPtr observed, bool active)
            {
                string state;
                if (observed == 0) state = "no game window";
                else if (!GetWindowDisplayAffinity(observed, out var affinity))
                    state = $"unknown (Win32 error {Marshal.GetLastPInvokeError()})";
                else state = affinity switch
                {
                    0 => "off (0x00)",
                    1 => "monitor only (0x01)",
                    0x11 => "excluded from capture (0x11)",
                    _ => $"unknown affinity (0x{affinity:X})"
                };
                protection.Observe(observed, state, observed != 0 && GetForegroundWindow() == observed,
                    active, inMatch, lastEvent);
            }
        }
    }

    /// <summary>What a camera state means for the staying top-left OBS restart notice.</summary>
    internal enum ObsNoticeAction { Keep, Show, Close }

    /// <summary>Applies the 10-second foreground rule to the OBS restart notice for <c>noPicture</c>, <c>noFrames</c>,
    /// <c>busy</c>, and <c>notFound</c>. <c>wrongSize</c> closes the notice and restarts the blind clock.</summary>
    internal static ObsNoticeAction EvaluateCameraNotice(string state, PictureWatch watch, bool gameInFront, DateTimeOffset now)
    {
        if (state == "wrongSize")
        {
            watch.Restart(now);
            return ObsNoticeAction.Close;
        }
        if (state is "noPicture" or "noFrames" or "busy" or "notFound")
            return CameraFrameSource.CountAsBlind(watch, gameInFront, now) ? ObsNoticeAction.Show : ObsNoticeAction.Keep;
        return ObsNoticeAction.Keep;
    }

    /// <summary>Reports the camera failure state immediately to the UI, applies <see cref="EvaluateCameraNotice"/>
    /// for the staying OBS restart notice, and waits before retrying while watching for background transitions.</summary>
    internal static void HandleCameraFailure(string state, PictureWatch watch, Func<bool> gameInFront, Func<DateTimeOffset, bool> keepReading,
        Action<string> reportState, Action<bool> notice, TimeSpan retryDelay, TimeSpan retryPoll, Action<TimeSpan> wait, Func<DateTimeOffset> clock)
    {
        reportState(state);
        var now = clock();
        var action = EvaluateCameraNotice(state, watch, gameInFront(), now);
        var noticeShown = false;
        if (action == ObsNoticeAction.Show)
        {
            notice(true);
            noticeShown = true;
        }
        else if (action == ObsNoticeAction.Close)
        {
            notice(false);
        }

        var retryUntil = now + retryDelay;
        while (now < retryUntil && keepReading(now))
        {
            var step = retryUntil - now;
            wait(step < retryPoll ? step : retryPoll);
            now = clock();
            if (!keepReading(now)) break;
            var tickAction = EvaluateCameraNotice(state, watch, gameInFront(), now);
            if (tickAction == ObsNoticeAction.Show && !noticeShown)
                break; // 10 s in foreground elapsed during the wait: retry immediately to confirm before showing the notice
        }
    }

    /// <summary>Whether the picture source changes to the OBS Virtual Camera after a capture that brought no picture:
    /// the setting is on and the source in use is still the Windows one, after <see cref="ObsSwitchAfter"/> failures in a row.</summary>
    internal static bool ShouldSwitchToObsCamera(bool autoSwitch, string source, int failures) => autoSwitch && source == "windows" && failures >= ObsSwitchAfter;

    /// <summary>Failures in a row (the monitor and then the game window) before the source switches.</summary>
    internal const int ObsSwitchAfter = 2;

    /// <summary>Counts the captures that brought no picture in a row; a gap longer than <see cref="RestartAfter"/> starts again at 1,
    /// and a good picture, a pause, a source switch or a requested switch starts again at 0 (<see cref="Reset"/> / <see cref="Picture"/>).</summary>
    internal sealed class BlindTracker
    {
        public static readonly TimeSpan RestartAfter = TimeSpan.FromSeconds(30);
        int _failures;
        DateTimeOffset _last;

        /// <summary>How many captures brought no picture since the last picture that was there.</summary>
        public int Failures => _failures;

        /// <summary>Counts this failure and returns how many came in a row.</summary>
        public int Fail(DateTimeOffset now)
        {
            _failures = now - _last > RestartAfter ? 1 : _failures + 1;
            _last = now;
            return _failures;
        }

        /// <summary>Starts the failure streak again at 0 (after a pause, a source switch, a requested switch or a good picture).</summary>
        public void Reset() => _failures = 0;

        /// <summary>The picture is there again: the failures before it no longer count in a row.</summary>
        public void Picture() => Reset();
    }

    /// <summary>Decides while reading the OBS Virtual Camera whether the read should keep going: stops on pause,
    /// a source change or game exit, even when the camera delivers no frames while BF6 is in the background.
    /// The process check is throttled to <see cref="GameCheckInterval"/>.</summary>
    internal sealed class CameraReadGuard(Func<Config> config, string source, Func<bool> isGameRunning, Action<string>? onSourceChanged = null)
    {
        public static readonly TimeSpan GameCheckInterval = TimeSpan.FromSeconds(1);
        DateTimeOffset _nextGameCheck = DateTimeOffset.MinValue;

        public bool KeepReading(DateTimeOffset now)
        {
            var current = config();
            if (!current.Active) return false;
            if (current.CaptureSource != source)
            {
                onSourceChanged?.Invoke(current.CaptureSource);
                return false;
            }
            if (now >= _nextGameCheck)
            {
                _nextGameCheck = now + GameCheckInterval;
                if (!isGameRunning()) return false;
            }
            return true;
        }
    }

    /// <summary><paramref name="e"/> with the Match Name agreed on by the recent lobby reads, each replaced by the known name nearly the same.</summary>
    static GameEvent Named(GameEvent e, List<(DateTimeOffset At, string Mode, string Map)> reads, IReadOnlyList<string> known, Action<IReadOnlyList<string>>? newNames, ILogger log)
    {
        var recent = reads.Where(r => e.OccurredAt - r.At <= NameFreshFor).ToList();
        if (recent.Count == 0)
        {
            log.LogInformation("No Match Name read in the lobby");
            return e;
        }
        var mode = MatchNames.Resolve(MatchNames.Consensus([.. recent.Select(r => r.Mode)]), known);
        var map = MatchNames.Resolve(MatchNames.Consensus([.. recent.Select(r => r.Map)]), known);
        log.LogInformation("Match Name {Mode}, {Map} from {Reads} lobby read(s)", mode.Name, map.Name, recent.Count);
        if (new[] { mode, map }.Where(n => !n.Known).Select(n => n.Name).Distinct().ToList() is { Count: > 0 } added) newNames?.Invoke(added);
        return e with { Data = new Dictionary<string, string>(e.Data) { ["mode"] = mode.Name, ["map"] = map.Name } };
    }

    // Process enumeration takes a system snapshot; no handle to the game process is opened.
    internal static bool IsGameRunning()
    {
        var processes = Process.GetProcessesByName("bf6");
        foreach (var p in processes) p.Dispose();
        return processes.Length > 0;
    }

    // MainWindowHandle enumerates top-level windows by process id; 0 while the game has no window yet.
    internal static IntPtr FindGameWindow()
    {
        var processes = Process.GetProcessesByName("bf6");
        try
        {
            return processes.Select(p => p.MainWindowHandle).FirstOrDefault(h => h != 0);
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    /// <summary>Folder for the screens saved when the picture is missing (the newest 20 are kept).</summary>
    public static readonly string NoPictureFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MatchPulse", "nopicture");

    // Logs what the capture got, the game window and the window in front, and saves the screen as the capture saw it.
    static void Diagnose(LiveFrameSource.NoPictureException e, IntPtr window, ILogger log)
    {
        GetWindowRect(window, out var r);
        var front = GetForegroundWindow();
        GetWindowThreadProcessId(front, out var frontPid);
        string frontProcess;
        try { using var p = Process.GetProcessById((int)frontPid); frontProcess = p.ProcessName; }
        catch (ArgumentException) { frontProcess = "?"; }
        var title = new System.Text.StringBuilder(256);
        GetWindowText(front, title, title.Capacity);
        log.LogInformation("No picture diagnosis: {Details}; bf6 window {Left},{Top} {Width}x{Height}{Minimized}, style {Style:X8}; in front {Process} \"{Title}\"",
            e.Details, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, IsIconic(window) ? " minimized" : "", GetWindowLong(window, -16), frontProcess, title);
        if (e.Screen is null)
        {
            log.LogInformation("No picture diagnosis: no screen image arrived to save");
            return;
        }
        try
        {
            Directory.CreateDirectory(NoPictureFolder);
            var path = Path.Combine(NoPictureFolder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.jpg");
            Cv2.ImWrite(path, e.Screen, new ImageEncodingParam(ImwriteFlags.JpegQuality, 80));
            foreach (var old in Directory.GetFiles(NoPictureFolder, "*.jpg").OrderDescending().Skip(20)) File.Delete(old);
            log.LogInformation("No picture diagnosis: screen as captured {Path}", path);
        }
        catch (Exception x)
        {
            log.LogWarning(x, "No picture diagnosis: saving the screen failed");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr window, System.Text.StringBuilder text, int max);

    // Recomputes the window frame and redraws it, without moving, resizing, reordering or activating it.
    static void Redraw(IntPtr window)
    {
        const uint NoSize = 0x1, NoMove = 0x2, NoZOrder = 0x4, NoActivate = 0x10, FrameChanged = 0x20;
        const uint Invalidate = 0x1, AllChildren = 0x80, Frame = 0x400;
        SetWindowPos(window, 0, 0, 0, 0, 0, NoSize | NoMove | NoZOrder | NoActivate | FrameChanged);
        RedrawWindow(window, 0, 0, Invalidate | AllChildren | Frame);
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    static extern bool RedrawWindow(IntPtr window, IntPtr updateRect, IntPtr updateRegion, uint flags);

    const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
}
