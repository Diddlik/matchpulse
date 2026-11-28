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
    public static void Run(Func<Config> config, Action<GameEvent> dispatch, ILogger log, CancellationToken stop, Action<bool>? gameRunning = null, Action<GameEvent, string>? killPicture = null,
        Action<IReadOnlyList<string>>? newMatchNames = null, LivePreview? preview = null)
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
            var paused = false;
            var blind = 0;
            CompositionNudge? nudge = null; // from the first missing picture until the game exits
            while (!stop.IsCancellationRequested && IsGameRunning())
            {
                // Paused (Config.Active off): no capture and no Game Events; a running Match ends with reason "stopped".
                if (!config().Active)
                {
                    if (!paused)
                    {
                        paused = true;
                        log.LogInformation("MatchPulse paused: capture stopped");
                        foreach (var gameEvent in detector.Stopped(DateTimeOffset.Now)) dispatch(gameEvent);
                        inMatch = false;
                    }
                    stop.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500));
                    continue;
                }
                if (paused)
                {
                    paused = false;
                    log.LogInformation("MatchPulse active again: capture resumed");
                }
                try
                {
                    var nextCheck = DateTimeOffset.MinValue;
                    foreach (var frame in LiveFrameSource.Read(monitor, checksPerSecond, stop, [MatchNames.Region, .. snapshots is null ? [] : DiagnosticSnapshots.Regions], () => pictures.Wanted || preview?.Wanted == true,
                        () => GetForegroundWindow() == window))
                        using (frame.Image)
                        {
                            if (!config().Active) break;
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
                                dispatch(gameEvent);
                                if (gameEvent.Type == "kill" && config().LiveMonitor) pictures.Request(gameEvent);
                            }
                            if (frame.Timestamp < nextCheck) continue;
                            if (!IsGameRunning()) break;
                            if (FindGameWindow() is var moved and not 0 && MonitorFromWindow(moved, MonitorDefaultToNearest) is var now && now != monitor)
                            {
                                log.LogInformation("bf6.exe moved to monitor {Monitor}: restarting capture", now);
                                monitor = now;
                                break;
                            }
                            nextCheck = frame.Timestamp + TimeSpan.FromSeconds(1);
                        }
                }
                catch (TimeoutException e)
                {
                    // First try quietly: put the Composition Nudge over the game (anew each time, it may have lost the top)
                    // and have Windows redraw the game window's frame (the window only, never the game process).
                    // Then warn once per game run; the capture keeps restarting quietly.
                    nudge?.Dispose();
                    nudge = new CompositionNudge(System.Windows.Forms.Screen.FromHandle(window).Bounds);
                    if (++blind == 1)
                        log.LogInformation("No picture from monitor {Monitor} while bf6.exe is in front ({Reason}): keeping the game composed, redrawing its window and restarting capture", monitor, e.Message);
                    else if (blind == 2)
                        log.LogWarning("No picture from monitor {Monitor} for {Seconds} s while bf6.exe is in front ({Reason}); capture restarts. Exclusive fullscreen hides the game from screen capture: use borderless. Otherwise restart bf6.exe",
                            monitor, LiveFrameSource.NoPictureAfter.TotalSeconds, e.Message);
                    if (e is LiveFrameSource.NoPictureException missing)
                        using (missing.Screen)
                            if (blind <= 3) Diagnose(missing, window, log);
                    Redraw(window);
                    stop.WaitHandle.WaitOne(Poll);
                }
                catch (Exception e)
                {
                    log.LogWarning(e, "Capture of monitor {Monitor} failed; retrying", monitor);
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
    static bool IsGameRunning()
    {
        var processes = Process.GetProcessesByName("bf6");
        foreach (var p in processes) p.Dispose();
        return processes.Length > 0;
    }

    // MainWindowHandle enumerates top-level windows by process id; 0 while the game has no window yet.
    static IntPtr FindGameWindow()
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
