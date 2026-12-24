using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

static class Program
{
    /// <summary>
    /// No arguments: tray app. <c>MatchPulse replay &lt;video&gt; [--config &lt;path&gt;]</c>: replay a recording to the configured Event Sinks.
    /// <c>MatchPulse live [--config &lt;path&gt;]</c>: run the Game Watcher in the terminal until Ctrl+C. All modes log to the console and to <see cref="FileLog.DefaultPath"/>.
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        AttachConsole(-1); // WinExe: write to the parent terminal's console, if there is one
        using var file = new FileLog(FileLog.DefaultPath);
        using var logging = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.TimestampFormat = "HH:mm:ss.fff ").AddProvider(file));
        var log = logging.CreateLogger("MatchPulse");

        var configPath = args is [.., "--config", var path] ? path : Config.DefaultPath;
        switch (args)
        {
            case [] or ["--show"] or ["--after-setup"]:
            {
                // An auto-update the installer did not carry out (the game was running, installer/MatchPulse.iss) starts
                // MatchPulse again with --after-setup while it still runs: wait for it to end, then start as usual.
                if (args is ["--after-setup"]) WaitForSetupToEnd(TimeSpan.FromMinutes(2));
                // An installer is replacing the files (SetupMutex in installer/MatchPulse.iss): starting now would lock
                // them and make it fail. It starts MatchPulse itself when done.
                if (SetupRunning())
                {
                    log.LogWarning("MatchPulse is being installed or updated; not starting");
                    return 0;
                }

                // One tray app per user: a second start (e.g. from the Start menu) only opens the running one's window.
                using var single = new Mutex(true, @"Local\MatchPulse", out var first);
                using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MatchPulse.Show");
                if (!first)
                {
                    // This start was clicked, so it may bring a window to the front; without passing that on, the
                    // running one's window opens behind the others.
                    AllowSetForegroundWindow(AnyProcess);
                    show.Set();
                    return 0;
                }
                ApplicationConfiguration.Initialize();
                Application.Run(new TrayApp(Config.DefaultPath, file, log, showWindow: args is ["--show"], showRequested: show));
                return 0;
            }
            case ["replay", var video, .. var rest] when rest is [] or ["--config", _]:
                return Replay(video, configPath, log);
            case ["live"] or ["live", "--config", _]:
                return Live(configPath, log);
            default:
                Console.Error.WriteLine("Usage: MatchPulse [--show]\n       MatchPulse replay <video> [--config <path>]\n       MatchPulse live [--config <path>]");
                return 2;
        }
    }

    static int Live(string configPath, ILogger log)
    {
        var config = configPath == Config.DefaultPath ? Config.LoadOrDefault(configPath) : Config.Load(configPath);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // The WLED plugin keeps its connections across the run; they close before the HttpClient below.
        var wled = new WledConnections(log, http);
        wled.Configure(config.Wled);
        try
        {
            var dispatcher = new EventDispatcher(Sinks(config, http, wled: wled), log);
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            GameWatcher.Run(() => config, dispatcher.Dispatch, log, stop.Token, playerState: dispatcher.DispatchState);
            dispatcher.CompleteAsync().GetAwaiter().GetResult();
        }
        finally
        {
            wled.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
        return 0;
    }

    static int Replay(string video, string configPath, ILogger log)
    {
        var config = configPath == Config.DefaultPath ? Config.LoadOrDefault(configPath) : Config.Load(configPath);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var dispatcher = new EventDispatcher(Sinks(config, http), log);
        var detector = new MatchDetector(log, hudLostAfter: TimeSpan.FromSeconds(config.HudLostAfterSeconds), gameLanguage: config.GameLanguage, killMarkerColor: config.KillMarkerColor);
        detector.StateChanged += dispatcher.DispatchState;

        using var snapshots = config.Diagnostics ? new DiagnosticSnapshots(DiagnosticSnapshots.DefaultFolder, log) : null;
        if (snapshots is not null) detector.Unconfirmed += snapshots.Write;
        log.LogInformation("Replaying {Video} at {Checks} checks/s to {Count} webhook(s) and {Scripts} script(s)", video, config.ChecksPerSecond, config.Webhooks.Count, config.Scripts.Count);
        foreach (var frame in ReplayFrameSource.Read(video, DateTimeOffset.Now, config.ChecksPerSecond))
            using (frame.Image)
            {
                snapshots?.Add(frame);
                foreach (var gameEvent in detector.Process(frame))
                    dispatcher.Dispatch(gameEvent);
            }

        dispatcher.CompleteAsync().GetAwaiter().GetResult();
        return 0;
    }

    /// <summary>The Event Sinks the config file asks for.</summary>
    /// <param name="later">Results of OBS rules that run after a delay.</param>
    /// <param name="log">What the OBS plugin writes to the log.</param>
    /// <param name="recording">The Match Recording, kept across calls (settings saves).</param>
    /// <param name="wled">The kept WLED connections (live modes); null (replay, tests) sends the WLED rules over plain HTTP.</param>
    public static IEnumerable<IEventSink> Sinks(Config config, HttpClient http, Action<IEventSink, Exception?>? later = null, Action<string>? log = null,
        MatchRecording? recording = null, WledConnections? wled = null) =>
        [
            .. config.Webhooks.Select(url => new WebhookSink(http, url)),
            .. config.Scripts.Select(command => new ScriptSink(command, TimeSpan.FromSeconds(10))),
            .. config.Obs is { Enabled: true } obs && (recording is not null || obs.Rules.Count > 0 || obs.Recording.Enabled
                || obs.Outcomes.Concat(obs.ModeOutcomes).Any(o => o.Shortcut != "")) ? [new ObsSink(obs, later, log, recording: recording)] : Array.Empty<IEventSink>(),
            .. config.Mqtt.Enabled ? [new MqttSink(config.Mqtt, config.HomeAssistant, later)] : Array.Empty<IEventSink>(),
            // A device without rules still gets a sink when its steady light shows the Player's status.
            .. config.Wled.Enabled ? config.Wled.Devices.Where(d => (d.Rules.Count > 0 || d.Steady.Mode != "off") && d.Host.Trim() != "").Select(d =>
                wled?.For(d.Host) is { } connection ? new WledSink(connection, connection.BaseUrl, d, later, http) : (IEventSink)new WledSink(http, d, later)) : [],
            .. config.Hue.Enabled ? config.Hue.Bridges.Where(b => (b.Rules.Count > 0 || b.Steady.Mode != "off") && b.Host.Trim() != "" && b.AppKey != "").Select(b => new HueSink(http, b, later)) : [],
            .. config.Sound is { Enabled: true, Rules.Count: > 0 } ? [new SoundSink(config.Sound)] : Array.Empty<IEventSink>(),
        ];

    static void WaitForSetupToEnd(TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (SetupRunning() && DateTime.UtcNow < until) Thread.Sleep(500);
    }

    static bool SetupRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(@"Global\MatchPulseSetup", out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; } // created by an elevated installer
    }

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int processId);

    const int AnyProcess = -1;

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);
}
