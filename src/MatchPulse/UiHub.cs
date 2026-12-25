using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>
/// The state behind the main window (<c>ui/</c>, see its README for the messages): Game Events, Match, Event Sink
/// health, log, diagnostics, kill pictures. It lives as long as the app, so the window shows the history when it opens.
/// Host → UI messages go out through <see cref="Post"/>; UI → host messages come in through <see cref="Receive"/>.
/// All members are thread-safe; <see cref="Post"/> and <see cref="Problem"/> are raised on the calling thread.
/// </summary>
public sealed class UiHub : IEventSink
{
    const int MaxEvents = 500, MaxLog = 1000;
    /// <summary>Serves the data folder to the window: <c>diagnostics/</c> and <c>kills/</c>.</summary>
    public const string ImageHost = "matchpulse.local";

    readonly Func<Config> _config;
    readonly Action<Config> _apply;
    readonly Func<Config, IEnumerable<IEventSink>> _sinks;
    readonly string _dataFolder, _diagnosticsFolder, _killsFolder;
    readonly Lock _lock = new();
    readonly List<JsonNode> _events = [];
    readonly List<JsonNode> _logLines = [];
    readonly Dictionary<string, SinkHealth> _health = [];
    readonly HashSet<string> _problems = [];
    bool _game;
    JsonObject? _match;
    DateTimeOffset _since = DateTimeOffset.Now; // outside a Match, the live monitor shows kills from here on
    readonly Dictionary<string, (string Status, string? Error)> _plugins = new() { ["obs"] = ("disconnected", null), ["mqtt"] = ("disconnected", null), ["homeassistant"] = ("disconnected", null),
        ["wled"] = ("disconnected", null), ["hue"] = ("disconnected", null), ["sound"] = ("ready", null), ["overlay"] = ("disconnected", null) };
    // Per device of the WLED and Hue plugins, by device id; the plugin's entry above is the worst of them.
    readonly Dictionary<string, Dictionary<string, (string Status, string? Error)>> _devices = new() { ["wled"] = [], ["hue"] = [] };
    readonly Dictionary<string, (JsonArray Rooms, JsonArray Scenes, JsonArray Lights)> _hueLists = []; // per Hue Bridge id, from its last test
    readonly Dictionary<string, string> _wledHosts = []; // WLED device id -> last normalized address
    readonly Dictionary<string, string> _wledDeviceHosts = []; // WLED device id -> last normalized host (even while disabled)
    readonly Dictionary<string, (string Address, string? Protocol)> _wledTestProtocols = []; // WLED device id -> last test protocol for its address
    readonly Dictionary<string, (string Address, int? LedCount, int? MaxSegments)> _wledDeviceLeds = []; // WLED device id -> last LED limits for its address
    long _nextWledTestSeq; // guarded by _lock
    readonly Dictionary<string, long> _wledTestSeq = []; // WLED device id -> latest started/invalidated test sequence, guarded by _lock
    readonly Lock _wledSendLock = new(); // serializes wledConnection builds and sends; lock order is always _wledSendLock -> _lock
    readonly Dictionary<string, IReadOnlyDictionary<int, string>?> _wledSentPresets = []; // guarded by _wledSendLock
    readonly Dictionary<string, string?> _wledSentTestProtocols = []; // guarded by _wledSendLock
    readonly Lock _wledThrottleLock = new();
    readonly Dictionary<string, WledContactThrottle> _wledContactThrottles = new(StringComparer.OrdinalIgnoreCase);
    static readonly HttpClient PluginHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    sealed class WledContactThrottle
    {
        public DateTimeOffset LastSentAt = DateTimeOffset.MinValue;
        public bool Pending;
        public System.Threading.Timer? Timer;
    }

    sealed record SinkHealth(DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt, string? Code, string? Message);

    /// <param name="config">The current settings.</param>
    /// <param name="apply">Saves and applies new settings; throws <see cref="InvalidDataException"/> when they are invalid.</param>
    /// <param name="sinks">Builds the Event Sinks of a config (used for test events).</param>
    /// <param name="dataFolder">Holds <c>diagnostics/</c> and <c>kills/</c>, served under <see cref="ImageHost"/>.</param>
    public UiHub(Func<Config> config, Action<Config> apply, Func<Config, IEnumerable<IEventSink>> sinks, string dataFolder)
    {
        _config = config;
        _apply = apply;
        _sinks = sinks;
        _dataFolder = dataFolder;
        _diagnosticsFolder = Path.Combine(dataFolder, "diagnostics");
        _killsFolder = Path.Combine(dataFolder, "kills");
        Preview.Picture += (url, at) => Send("livePreview", new JsonObject { ["imageUrl"] = url, ["capturedAt"] = at });
    }

    public string DataFolder => _dataFolder;

    /// <summary>The live monitor's live picture, sent as <c>livePreview</c> while the window asks for it.</summary>
    public LivePreview Preview { get; } = new();

    /// <summary>Auto-update; set once by the tray app (null in tests and the terminal modes).</summary>
    public UpdateService? Updates
    {
        get => _updates;
        set
        {
            _updates = value;
            if (value is not null) value.Changed += () => Send("update", value.State());
        }
    }
    UpdateService? _updates;

    /// <summary>The connected monitors, for the Match Note's monitor list; set by the tray app.</summary>
    public Func<IReadOnlyList<NoteMonitor>> Monitors { get; set; } = () => [];

    /// <summary>Minimum interval between contact-only <c>wledConnection</c> updates per controller address.</summary>
    internal TimeSpan WledContactInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Timeout for the short WebSocket probe during a WLED connection test.</summary>
    internal TimeSpan WledTestWebSocketTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The kept WLED connections (null in tests and the replay): their state messages drive the WLED
    /// plugin's status, and the play button of a rule goes over them.</summary>
    public WledConnections? Wled
    {
        get => _wled;
        set
        {
            if (ReferenceEquals(_wled, value)) return;
            if (_wled is not null)
            {
                _wled.StateChanged -= OnWledStateChanged;
                _wled.ContactChanged -= OnWledContactChanged;
                _wled.MetadataChanged -= OnWledMetadataChanged;
                _wled.InfoChanged -= OnWledInfoChanged;
                _wled.Configured -= OnWledConfigured;
            }
            ClearWledThrottles();
            _wled = value;
            if (value is not null)
            {
                value.StateChanged += OnWledStateChanged;
                value.ContactChanged += OnWledContactChanged;
                value.MetadataChanged += OnWledMetadataChanged;
                value.InfoChanged += OnWledInfoChanged;
                value.Configured += OnWledConfigured;
                OnWledConfigured();
            }
        }
    }
    WledConnections? _wled;

    /// <summary>Where ffmpeg and winget are (null: not installed), runs <c>winget install Gyan.FFmpeg</c> in a visible
    /// console, returning its exit code, and downloads ffmpeg without winget (the fallback). Replaced in tests.</summary>
    public Func<string?> FindFfmpeg { get; set; } = HighlightReel.FindFfmpeg;
    public Func<string?> FindWinget { get; set; } = () => HighlightReel.FindOnPath("winget.exe");
    public Func<string, Task<int>> RunWinget { get; set; } = async winget =>
    {
        using var process = Process.Start(new ProcessStartInfo(winget, "install Gyan.FFmpeg") { UseShellExecute = true })
            ?? throw new InvalidOperationException("winget did not start.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    };
    public Func<Task> DownloadFfmpeg { get; set; } = () => FfmpegDownload.DownloadAsync();

    int _ffmpegInstalling; // 1 while winget or the download runs: a second installFfmpeg is ignored

    void SendFfmpeg(string? error = null) =>
        Send("ffmpeg", new JsonObject { ["found"] = FindFfmpeg() is not null, ["winget"] = FindWinget() is not null,
            ["installing"] = Volatile.Read(ref _ffmpegInstalling) == 1, ["error"] = error });

    /// <summary>winget first; when there is no winget or ffmpeg is still missing after it (a broken winget source,
    /// for example), the download.</summary>
    async Task InstallFfmpegAsync()
    {
        if (Interlocked.Exchange(ref _ffmpegInstalling, 1) == 1) return;
        string? error = null;
        try
        {
            SendFfmpeg();
            string? wingetError = null;
            if (FindWinget() is { } winget)
            {
                try
                {
                    var code = await RunWinget(winget);
                    if (FindFfmpeg() is null) wingetError = $"winget ended with code {code}, ffmpeg was not found.";
                }
                catch (Exception e)
                {
                    wingetError = e.Message;
                }
            }
            if (FindFfmpeg() is null)
            {
                string? downloadError = null;
                try
                {
                    await DownloadFfmpeg();
                    if (FindFfmpeg() is null) downloadError = "the download ended, but ffmpeg was not found.";
                }
                catch (Exception e)
                {
                    downloadError = e.Message;
                }
                if (downloadError is not null) error = string.Join(" ", new[] { wingetError, "Download: " + downloadError }.Where(s => s is not null));
            }
        }
        catch (Exception e)
        {
            error = e.Message;
        }
        finally
        {
            Volatile.Write(ref _ffmpegInstalling, 0);
            SendFfmpeg(error);
        }
    }

    /// <summary>The window asks to show (true) or close (false) the draggable Match Note preview.</summary>
    public event Action<bool>? MatchNotePreview;

    (string? Monitor, double X, double Y)? _notePosition; // where the preview was dragged, saved by matchNoteDone

    /// <summary>The Match Note preview was dragged to <paramref name="x"/>, <paramref name="y"/> (fractions of the monitor),
    /// onto <paramref name="monitor"/> when that is another monitor than the one it was shown on, else null.</summary>
    public void MatchNoteMoved(string? monitor, double x, double y)
    {
        lock (_lock) _notePosition = (monitor, x, y);
    }

    /// <summary>A message for the window: type and payload.</summary>
    public event Action<string, JsonNode?>? Post;

    /// <summary>The window asks for a page in a window of its own (the live monitor).</summary>
    public event Action<string>? WindowRequested;

    /// <summary>Text the window wants on the clipboard (the log, see <see cref="LogTail"/>).</summary>
    public event Action<string>? CopyRequested;

    /// <summary>The last <paramref name="lines"/> lines of <c>matchpulse.log</c>, exception details included; read while the log is written.</summary>
    public string LogTail(int lines = 1000)
    {
        var path = Path.Combine(_dataFolder, "matchpulse.log");
        if (!File.Exists(path)) return "";
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        var tail = new Queue<string>(lines);
        while (reader.ReadLine() is { } line)
        {
            if (tail.Count == lines) tail.Dequeue();
            tail.Enqueue(line);
        }
        return string.Join(Environment.NewLine, tail);
    }

    /// <summary>A problem the Player should be told about outside the window: problem key and the page that shows it.</summary>
    public event Action<string, string>? Problem;

    public static string? SinkId(IEventSink sink) => sink switch
    {
        WebhookSink w => "webhook:" + w.Url,
        ScriptSink s => "script:" + s.Command,
        _ => null,
    };

    // ---------- Host side ----------

    public void SetGameRunning(bool running)
    {
        lock (_lock)
        {
            _game = running;
            if (!running) _match = null;
            else _since = DateTimeOffset.Now;
            _problems.Remove("capture_failed");
            _problems.Remove("no_picture");
            _problems.Remove("mpo_on");
        }
        Send("state", State());
        Send("hostProblems", Problems());
    }

    /// <summary>The picture source in use and its state (<c>waiting</c>, <c>ok</c>, <c>notFound</c>, <c>busy</c>, <c>noFrames</c>, <c>noPicture</c>), shown while the game runs.</summary>
    public void SetCapture(string source, string state)
    {
        lock (_lock)
        {
            if ((string?)_capture?["source"] == source && (string?)_capture?["state"] == state) return;
            _capture = new JsonObject { ["source"] = source, ["state"] = state };
        }
        Send("state", State());
    }
    JsonObject? _capture;

    /// <summary>The config file could not be read; defaults apply.</summary>
    public void ConfigInvalid()
    {
        lock (_lock) _problems.Add("config_invalid");
        Send("hostProblems", Problems());
    }

    /// <summary>As an Event Sink: records each Game Event and follows the Match.</summary>
    public Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
    {
        var node = JsonNode.Parse(gameEvent.ToJson())!;
        lock (_lock)
        {
            _events.Add(node.DeepClone());
            if (_events.Count > MaxEvents) _events.RemoveAt(0);
            if (gameEvent.Type == "match_started")
                _match = new JsonObject { ["matchId"] = gameEvent.MatchId, ["startedAt"] = gameEvent.OccurredAt };
            else if (gameEvent.Type == "match_ended")
            {
                _match = null;
                _since = gameEvent.OccurredAt;
            }
        }
        Send("gameEvent", node);
        if (gameEvent.Type is "match_started" or "match_ended") Send("state", State());
        return Task.CompletedTask;
    }

    /// <summary>Records the result of a delivery to an Event Sink (from <see cref="EventDispatcher.Delivered"/>).</summary>
    public void Delivered(IEventSink sink, Exception? error)
    {
        if (sink is ObsSink) { PluginResult("obs", error); return; }
        if (sink is WledSink wled)
        {
            // When the manager tracks this device, connection status comes from StateChanged, not from a failed send
            // (a command overtaken by a newer one also throws WledUnavailableException while connected).
            if (error is WledUnavailableException && _wled?.For(wled.Device.Host) is not null) return;
            PluginResult("wled", error, wled.Device.Id);
            return;
        }
        if (sink is HueSink hue) { PluginResult("hue", error, hue.Bridge.Id); return; }
        if (sink is SoundSink) { PluginResult("sound", error); return; }
        if (sink is MqttSink mqtt)
        {
            PluginResult("mqtt", error);
            if (_config().HomeAssistant.Enabled) PluginResult("homeassistant", error);
            return;
        }
        if (SinkId(sink) is not { } id) return;
        bool newFailure;
        lock (_lock)
        {
            var before = _health.GetValueOrDefault(id);
            var now = DateTimeOffset.Now;
            _health[id] = error is null
                ? new SinkHealth(now, before?.LastFailureAt, null, null)
                : new SinkHealth(before?.LastSuccessAt, now, ErrorCode(error), error.Message);
            newFailure = error is not null && before?.Code is null;
        }
        Send("sinks", Sinks());
        if (newFailure) Problem?.Invoke("SinkFailed", "sinks");
    }

    /// <summary>Settings changed outside the window (the hotkey); the window shows them.</summary>
    public void SettingsChanged() => Send("settings", Settings(_config()));

    /// <summary>A kill picture was saved (live monitor).</summary>
    public void KillPicture(GameEvent kill, string path) =>
        Send("killHighlight", Highlight(Path.GetFileName(path)));

    /// <summary>A log line (from <see cref="FileLog.Written"/>).</summary>
    public void Logged(DateTimeOffset at, LogLevel level, string message)
    {
        var lvl = level >= LogLevel.Error ? "ERROR" : level == LogLevel.Warning ? "WARN" : message.StartsWith("Game Event ", StringComparison.Ordinal) ? "EVENT" : "INFO";
        var line = new JsonObject { ["at"] = at, ["level"] = lvl, ["message"] = message };
        lock (_lock)
        {
            _logLines.Add(line.DeepClone());
            if (_logLines.Count > MaxLog) _logLines.RemoveAt(0);
        }
        Send("log", new JsonArray(line));

        if (message.StartsWith("Capture of ", StringComparison.Ordinal))
        {
            bool added;
            lock (_lock) added = _problems.Add("capture_failed");
            if (added)
            {
                Send("hostProblems", Problems());
                Problem?.Invoke("CaptureFailed", "log");
            }
        }
        if (message.StartsWith("No picture from monitor", StringComparison.Ordinal))
        {
            bool added;
            lock (_lock) added = _problems.Add("no_picture");
            if (added)
            {
                if (Mpo.On()) lock (_lock) _problems.Add("mpo_on");
                Send("hostProblems", Problems());
                Problem?.Invoke("NoPicture", "log");
            }
        }
        if (message.StartsWith("Diagnostic snapshot ", StringComparison.Ordinal)) Send("diagnostics", Diagnostics());
    }

    // ---------- UI side ----------

    /// <summary>A message from the window, as JSON <c>{ "type": …, "payload": … }</c>.</summary>
    public void Receive(string json)
    {
        var message = JsonNode.Parse(json)!.AsObject();
        var payload = message["payload"];
        switch ((string?)message["type"])
        {
            case "ready": // a (re)loaded window has no preview open
                MatchNotePreview?.Invoke(false);
                Send("snapshot", Snapshot());
                break;
            case "copyLog": CopyRequested?.Invoke(LogTail()); break;
            case "saveSettings": Apply(SettingsFrom(_config(), payload!.AsObject())); break;
            case "saveSinks": Apply(SinksFrom(_config(), payload!.AsArray())); break;
            case "sendTestEvent": SendTestEvent(payload!["sinkIds"]!.AsArray().Select(n => (string)n!).ToHashSet()); break;
            case "openDiagnosticsFolder":
                Directory.CreateDirectory(_diagnosticsFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_diagnosticsFolder}\"") { UseShellExecute = false });
                break;
            case "clearDiagnostics":
                foreach (var file in DiagnosticFiles()) TryDelete(file);
                Send("diagnostics", Diagnostics());
                break;
            case "savePlugin" when (string?)payload!["id"] == "obs":
                var reelWasOn = _config().Obs.HighlightReel;
                ObsSettings obsSettings;
                try { obsSettings = ObsFrom(payload!.AsObject(), _config().Obs); }
                catch (Exception e) when (e is InvalidDataException or JsonException)
                {
                    Logged(DateTimeOffset.Now, LogLevel.Error, $"Settings not saved: {e.Message}");
                    break;
                }
                Apply(_config() with { Obs = obsSettings });
                // The window keeps its own copy of the plugin: replace it with what is in force, so its next edit starts from that.
                Send("plugin", Obs(_config().Obs));
                if (!reelWasOn && _config().Obs.HighlightReel) SendFfmpeg();
                break;
            case "checkFfmpeg": SendFfmpeg(); break;
            case "installFfmpeg": _ = InstallFfmpegAsync(); break;
            case "openFfmpegDownload":
                const string ffmpegDownload = "https://ffmpeg.org/download.html";
                try { Process.Start(new ProcessStartInfo(ffmpegDownload) { UseShellExecute = true }); }
                catch (Exception e) { SendFfmpeg($"Could not open {ffmpegDownload}: {e.Message}"); }
                break;
            case "testPlugin" when (string?)payload!["id"] == "obs": _ = TestObsAsync(_config().Obs); break;
            case "savePlugin" when (string?)payload!["id"] == "mqtt": Apply(_config() with { Mqtt = MqttFrom(payload!.AsObject()) }); break;
            case "testPlugin" when (string?)payload!["id"] == "mqtt": _ = TestMqttAsync(_config().Mqtt); break;
            case "savePlugin" when (string?)payload!["id"] == "homeassistant": Apply(_config() with { HomeAssistant = HomeAssistantFrom(payload!.AsObject()) }); break;
            case "testPlugin" when (string?)payload!["id"] == "homeassistant": _ = TestHomeAssistantAsync(_config()); break;
            case "savePlugin" when (string?)payload!["id"] == "wled":
                SaveDevices(_config() with { Wled = WledFrom(payload!.AsObject()) }, () => WledPlugin(_config().Wled));
                ReconcileWledTestProtocolsAfterSave();
                break;
            case "testPlugin" when (string?)payload!["id"] == "wled": _ = TestWledAsync((string?)payload["device"]); break;
            case "savePlugin" when (string?)payload!["id"] == "hue": SaveDevices(_config() with { Hue = HueFrom(payload!.AsObject(), _config().Hue) }, () => Hue(_config().Hue)); break;
            case "testPlugin" when (string?)payload!["id"] == "hue": _ = TestHueAsync((string?)payload["device"]); break;
            case "pairHue": _ = PairHueAsync((string?)payload!["device"]); break;
            case "savePlugin" when (string?)payload!["id"] == "overlay": Apply(_config() with { Overlay = OverlayFrom(payload!.AsObject()) }); break;
            case "savePlugin" when (string?)payload!["id"] == "matchnote":
                Apply(_config() with { MatchNote = MatchNoteFrom(payload!.AsObject(), _config().MatchNote) });
                Send("pluginStatus", new JsonObject { ["id"] = "matchnote", ["status"] = _config().MatchNote.Enabled ? "ready" : "disconnected" }); // no server to report it, unlike the overlay
                break;
            case "matchNotePreview":
                lock (_lock) _notePosition = null;
                MatchNotePreview?.Invoke(true);
                break;
            case "matchNoteDone":
                (string? Monitor, double X, double Y)? position;
                lock (_lock) position = _notePosition;
                if (position is var (monitor, x, y))
                    Apply(_config() with { MatchNote = _config().MatchNote with { Monitor = monitor ?? _config().MatchNote.Monitor, X = x, Y = y } });
                MatchNotePreview?.Invoke(false);
                break;
            case "savePlugin" when (string?)payload!["id"] == "sound": Apply(_config() with { Sound = SoundFrom(payload!.AsObject()) }); break;
            case "testRule": _ = TestRuleAsync((string?)payload!["id"], (string?)payload["ruleId"]); break;
            case "testSteady": _ = TestSteadyAsync((string?)payload!["id"], (string?)payload["device"], (string?)payload["health"], (int?)payload["plates"], (bool?)payload["dead"] ?? false); break;
            case "setActive": Apply(_config() with { Active = (bool?)payload!["active"] ?? true }); break;
            case "setLiveMonitor": Apply(_config() with { LiveMonitor = (bool?)payload!["enabled"] ?? false }); break;
            case "openLiveWindow": WindowRequested?.Invoke("live"); break;
            case "askLivePreview": Preview.Ask(); break;
            case "checkUpdates" when _updates is not null: _ = _updates.CheckAsync(); break;
            // The offer the page showed (State()["offer"]): a click on an offer replaced meanwhile installs nothing.
            case "installUpdate" when _updates is not null && payload is not null && payload["offer"] is JsonValue offer && offer.TryGetValue<long>(out var offerId):
                _ = _updates.InstallAsync(offerId);
                break;
            case "disableMpo":
                _ = Task.Run(() =>
                {
                    if (!Mpo.TurnOff()) return;
                    lock (_lock)
                    {
                        _problems.Remove("mpo_on");
                        _problems.Add("mpo_restart");
                    }
                    Send("hostProblems", Problems());
                });
                break;
            case "openReleasePage" when (string?)_updates?.State()["releaseUrl"] is { } url:
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                break;
            // The audio plugin is not built yet; only OBS is listed.
        }
    }

    public JsonObject Snapshot()
    {
        var config = _config();
        lock (_lock)
            return new JsonObject
            {
                ["appState"] = AppState(),
                ["match"] = _match?.DeepClone(),
                ["capture"] = _game ? _capture?.DeepClone() : null,
                ["hostProblems"] = Problems(),
                ["events"] = new JsonArray([.. _events.Select(e => e.DeepClone())]),
                ["sinks"] = Sinks(config),
                ["plugins"] = new JsonArray(Obs(config.Obs), Mqtt(config.Mqtt), HomeAssistantPlugin(config), WledPlugin(config.Wled), Hue(config.Hue), SoundPlugin(config.Sound), OverlayPlugin(config.Overlay), MatchNotePlugin(config.MatchNote)),
                ["settings"] = Settings(config),
                ["highlights"] = Highlights(),
                ["diagnostics"] = Diagnostics(),
                ["log"] = new JsonArray([.. _logLines.Select(l => l.DeepClone())]),
                ["update"] = _updates?.State() ?? new JsonObject { ["current"] = Updater.AppVersion.ToString(), ["status"] = "idle", ["installable"] = false },
            };
    }

    /// <summary>Puts the settings in force, or logs why they were refused and returns that reason (null when saved).</summary>
    string? Apply(Config config)
    {
        string? error = null;
        try
        {
            _apply(config);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            error = e.Message;
            Logged(DateTimeOffset.Now, LogLevel.Error, $"Settings not saved: {e.Message}");
        }
        // Echo what is in force now, so the window shows a rejected change reverted.
        Send("settings", Settings(_config()));
        Send("sinks", Sinks());
        return error;
    }

    /// <summary>Saves the WLED or Hue plugin. The window keeps its own copy of it, so a refused save sends the plugin
    /// as it is still in force together with the reason; otherwise the next edit would send the refused copy again.</summary>
    void SaveDevices(Config config, Func<JsonObject> saved)
    {
        if (Apply(config) is not { } error) return;
        lock (_wledSendLock) // the WLED plugin carries connection data: a newer wledConnection must not go out before it
        {
            var plugin = saved();
            plugin["error"] = error;
            Send("plugin", plugin);
        }
    }

    void SendTestEvent(HashSet<string> ids)
    {
        var test = new GameEvent("test", null, 0, DateTimeOffset.Now, new Dictionary<string, string>());
        foreach (var sink in _sinks(_config()).Where(s => SinkId(s) is { } id && ids.Contains(id)))
            _ = Task.Run(async () =>
            {
                try
                {
                    await sink.SendAsync(test, CancellationToken.None);
                    Logged(DateTimeOffset.Now, LogLevel.Information, $"Test event delivered to {sink}");
                    Delivered(sink, null);
                }
                catch (Exception e)
                {
                    Logged(DateTimeOffset.Now, LogLevel.Warning, $"Test event to {sink} failed: {e.Message}");
                    Delivered(sink, e);
                }
            });
    }

    // ---------- OBS plugin ----------

    async Task TestObsAsync(ObsSettings settings)
    {
        try
        {
            var version = await ObsSink.TestAsync(settings, CancellationToken.None);
            Logged(DateTimeOffset.Now, LogLevel.Information, $"OBS {version} reached at {settings.Host}:{settings.Port}");
            PluginResult("obs", null);
        }
        catch (Exception e)
        {
            Logged(DateTimeOffset.Now, LogLevel.Warning, $"OBS test at {settings.Host}:{settings.Port} failed: {e.Message}");
            PluginResult("obs", e);
        }
    }

    async Task TestMqttAsync(MqttSettings settings)
    {
        try
        {
            await MqttSink.TestAsync(settings, CancellationToken.None);
            Logged(DateTimeOffset.Now, LogLevel.Information, $"MQTT broker reached at {settings.Host}:{settings.Port}");
            PluginResult("mqtt", null);
        }
        catch (Exception e)
        {
            Logged(DateTimeOffset.Now, LogLevel.Warning, $"MQTT test at {settings.Host}:{settings.Port} failed: {e.Message}");
            PluginResult("mqtt", e);
        }
    }

    async Task TestHomeAssistantAsync(Config config)
    {
        try
        {
            if (!config.Mqtt.Enabled) throw new MqttRefusedException("Home Assistant needs the MQTT plugin: turn it on and enter the broker first.");
            await MqttSink.TestAsync(config.Mqtt, CancellationToken.None, config.HomeAssistant with { Enabled = true });
            Logged(DateTimeOffset.Now, LogLevel.Information, $"Home Assistant discovery published under {config.HomeAssistant.DiscoveryPrefix}/");
            PluginResult("homeassistant", null);
        }
        catch (Exception e)
        {
            Logged(DateTimeOffset.Now, LogLevel.Warning, $"Home Assistant discovery failed: {e.Message}");
            PluginResult("homeassistant", e);
        }
    }

    JsonObject HomeAssistantPlugin(Config config)
    {
        lock (_lock)
            return new JsonObject
            {
                ["id"] = "homeassistant",
                ["enabled"] = config.HomeAssistant.Enabled,
                ["status"] = !config.HomeAssistant.Enabled ? "disconnected" : !config.Mqtt.Enabled ? "error" : _plugins["homeassistant"].Status,
                ["lastError"] = config.HomeAssistant.Enabled && !config.Mqtt.Enabled ? "Home Assistant needs the MQTT plugin: turn it on and enter the broker first." : _plugins["homeassistant"].Error,
                ["config"] = new JsonObject
                {
                    ["discoveryPrefix"] = config.HomeAssistant.DiscoveryPrefix,
                    ["topicPrefix"] = config.Mqtt.TopicPrefix,
                    ["mqttEnabled"] = config.Mqtt.Enabled,
                },
                ["rules"] = new JsonArray(),
            };
    }

    public static HomeAssistantSettings HomeAssistantFrom(JsonObject p) =>
        new((bool?)p["enabled"] ?? false, ((string?)p["config"]?["discoveryPrefix"] ?? "").Trim());

    // ---------- WLED and sound plugins ----------

    /// <summary>The Test button of one device (or of all when <paramref name="deviceId"/> is null).</summary>
    async Task TestWledAsync(string? deviceId)
    {
        foreach (var device in _config().Wled.Devices.Where(d => deviceId is null || d.Id == deviceId))
        {
            var testedAddress = NormalizeWledHost(device.Host);
            long seq;
            lock (_lock)
            {
                _wledDeviceHosts[device.Id] = testedAddress;
                seq = ++_nextWledTestSeq;
                _wledTestSeq[device.Id] = seq;
            }
            int? ledCount = null, maxSegments = null;
            try
            {
                // Any answer is a contact, also one whose name or version cannot be used and fails the test.
                var name = await WledSink.TestAsync(PluginHttp, device.Host, CancellationToken.None,
                    () => RecordWledContactIfCurrent(device.Id, testedAddress, seq, device.Host),
                    (c, m) => { ledCount = c; maxSegments = m; });
                if (!IsWledTestCurrent(device.Id, testedAddress, seq)) continue;
                var protocol = await ProbeWledProtocolAsync(device.Id, testedAddress, seq, device.Host);
                var protocolLabel = protocol == "websocket" ? "WebSocket" : "HTTP";
                CommitWledTestResult(device.Id, testedAddress, seq, protocol, null, LogLevel.Information, $"WLED {name} reached at {device.Host} ({protocolLabel})", ledCount, maxSegments);
            }
            catch (Exception e)
            {
                if (WledConnection.IsHttpResponseException(e))
                    RecordWledContactIfCurrent(device.Id, testedAddress, seq, device.Host);
                CommitWledTestResult(device.Id, testedAddress, seq, null, e, LogLevel.Warning, $"WLED test at {device.Host} failed: {e.Message}");
            }
        }
    }

    bool IsWledTestCurrent(string deviceId, string testedAddress, long seq)
    {
        lock (_lock)
            return TryGetCurrentWledTestDeviceLocked(deviceId, testedAddress, seq, out _);
    }

    bool IsWledTestCurrentEnabled(string deviceId, string testedAddress, long seq)
    {
        lock (_lock)
            return TryGetCurrentWledTestDeviceLocked(deviceId, testedAddress, seq, out _) && _config().Wled.Enabled;
    }

    void RecordWledContactIfCurrent(string deviceId, string testedAddress, long seq, string host)
    {
        if (!IsWledTestCurrentEnabled(deviceId, testedAddress, seq)) return;
        var connection = _wled?.For(host);
        if (connection is null || !IsWledTestCurrentEnabled(deviceId, testedAddress, seq)) return;
        connection.RecordContact();
    }

    bool TryGetCurrentWledTestDeviceLocked(string deviceId, string testedAddress, long seq, out WledDevice device)
    {
        device = null!;
        if (_wledTestSeq.GetValueOrDefault(deviceId) != seq) return false;
        var current = _config().Wled.Devices.FirstOrDefault(d => d.Id == deviceId);
        if (current is null) return false;
        if (!string.Equals(NormalizeWledHost(current.Host), testedAddress, StringComparison.OrdinalIgnoreCase)) return false;
        device = current;
        return true;
    }

    void CommitWledTestResult(string deviceId, string testedAddress, long seq, string? protocol, Exception? error, LogLevel logLevel, string logMessage, int? ledCount = null, int? maxSegments = null)
    {
        bool newFailure;
        lock (_wledSendLock)
        {
            lock (_lock)
            {
                if (!TryGetCurrentWledTestDeviceLocked(deviceId, testedAddress, seq, out _)) return;
            }
            Logged(DateTimeOffset.Now, logLevel, logMessage);
            (string Status, string? Error) pluginState;
            JsonObject? statusDevices;
            JsonObject wledPayload;
            lock (_lock)
            {
                if (!TryGetCurrentWledTestDeviceLocked(deviceId, testedAddress, seq, out var current)) return;
                if (protocol is null) _wledTestProtocols.Remove(deviceId);
                else _wledTestProtocols[deviceId] = (testedAddress, protocol);
                if (error is null && (ledCount is not null || maxSegments is not null))
                {
                    var prev = _wledDeviceLeds.TryGetValue(deviceId, out var existing)
                        && string.Equals(existing.Address, testedAddress, StringComparison.OrdinalIgnoreCase)
                        ? existing
                        : (Address: testedAddress, LedCount: (int?)null, MaxSegments: (int?)null);
                    _wledDeviceLeds[deviceId] = (testedAddress, ledCount ?? prev.LedCount, maxSegments ?? prev.MaxSegments);
                }
                RecordPluginResultLocked("wled", error, deviceId, out newFailure, out pluginState, out statusDevices);
                wledPayload = new JsonObject
                {
                    ["devices"] = new JsonObject
                    {
                        [current.Id] = BuildWledDeviceConnection(current, _config().Wled, includeAllFields: false, includeTestProtocol: true, explicitTestProtocol: protocol, trackPresetDiff: true),
                    },
                };
            }
            Send("pluginStatus", new JsonObject { ["id"] = "wled", ["status"] = pluginState.Status, ["lastError"] = pluginState.Error, ["devices"] = statusDevices });
            Send("wledConnection", wledPayload);
        }
        if (newFailure) Problem?.Invoke("WledFailed", "plugins");
    }

    async Task<string> ProbeWledProtocolAsync(string deviceId, string testedAddress, long seq, string host)
    {
        var connection = _wled?.For(host);
        if (connection?.State == WledConnectionState.ConnectedWebSocket)
            return "websocket";

        return await WledConnection.ProbeWebSocketAsync(host, WledTestWebSocketTimeout, () => RecordWledContactIfCurrent(deviceId, testedAddress, seq, host)).ConfigureAwait(false)
            ? "websocket"
            : "http";
    }

    void OnWledStateChanged(WledConnection connection, WledConnectionState state)
    {
        SendWledConnectionFor(connection, resetThrottle: true);
        WledStateChanged(connection, state);
    }

    void OnWledMetadataChanged(WledConnection connection, WledMetadata metadata) =>
        SendWledConnectionFor(connection, resetThrottle: true);

    void OnWledInfoChanged(WledConnection connection) =>
        SendWledConnectionFor(connection, resetThrottle: false);

    void OnWledConfigured()
    {
        SyncWledStatus();
        CleanupWledConnectionState();
        SendWledConnectionAll();
    }

    void OnWledContactChanged(WledConnection connection, DateTimeOffset at)
    {
        if (_config() is not { } config || !config.Wled.Enabled || !config.Wled.Devices.Any(d => d.Host.Trim() != "" && _wled?.For(d.Host) == connection))
            return;

        var now = DateTimeOffset.UtcNow;
        var interval = WledContactInterval;
        bool sendNow = false;
        lock (_wledThrottleLock)
        {
            if (!_wledContactThrottles.TryGetValue(connection.BaseUrl, out var throttle))
                _wledContactThrottles[connection.BaseUrl] = throttle = new WledContactThrottle();

            var elapsed = now - throttle.LastSentAt;
            if (interval <= TimeSpan.Zero || elapsed >= interval)
            {
                throttle.LastSentAt = now;
                throttle.Pending = false;
                throttle.Timer?.Dispose();
                throttle.Timer = null;
                sendNow = true;
            }
            else if (!throttle.Pending)
            {
                throttle.Pending = true;
                var remainingMs = Math.Max(1, (int)Math.Ceiling((interval - elapsed).TotalMilliseconds));
                throttle.Timer?.Dispose();
                throttle.Timer = new System.Threading.Timer(_ => FlushWledContact(connection), null, remainingMs, Timeout.Infinite);
            }
        }
        if (sendNow) SendWledConnectionFor(connection, resetThrottle: false);
    }

    void FlushWledContact(WledConnection connection)
    {
        bool shouldSend = false;
        lock (_wledThrottleLock)
        {
            if (_wledContactThrottles.TryGetValue(connection.BaseUrl, out var throttle) && throttle.Pending)
            {
                throttle.Pending = false;
                throttle.LastSentAt = DateTimeOffset.UtcNow;
                throttle.Timer?.Dispose();
                throttle.Timer = null;
                shouldSend = true;
            }
        }
        if (shouldSend) SendWledConnectionFor(connection, resetThrottle: false);
    }

    void MarkWledThrottleSent(string baseUrl)
    {
        lock (_wledThrottleLock)
        {
            if (!_wledContactThrottles.TryGetValue(baseUrl, out var throttle))
                _wledContactThrottles[baseUrl] = throttle = new WledContactThrottle();
            throttle.LastSentAt = DateTimeOffset.UtcNow;
            throttle.Pending = false;
            throttle.Timer?.Dispose();
            throttle.Timer = null;
        }
    }

    void ClearWledThrottles()
    {
        lock (_wledThrottleLock)
        {
            foreach (var throttle in _wledContactThrottles.Values)
            {
                throttle.Pending = false;
                throttle.Timer?.Dispose();
                throttle.Timer = null;
            }
            _wledContactThrottles.Clear();
        }
    }

    void CleanupWledConnectionState()
    {
        if (_config() is not { } config) return;
        var activeIds = config.Wled.Devices.Select(d => d.Id).ToHashSet();
        var activeAddresses = config.Wled.Enabled
            ? config.Wled.Devices
                .Where(d => d.Host.Trim() != "")
                .Select(d => _wled?.For(d.Host)?.BaseUrl)
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];

        lock (_wledSendLock)
        {
            foreach (var oldId in _wledSentPresets.Keys.Where(id => !activeIds.Contains(id)).ToList())
                _wledSentPresets.Remove(oldId);
            foreach (var oldId in _wledSentTestProtocols.Keys.Where(id => !activeIds.Contains(id)).ToList())
                _wledSentTestProtocols.Remove(oldId);
        }
        lock (_wledThrottleLock)
        {
            foreach (var oldAddr in _wledContactThrottles.Keys.Where(a => !activeAddresses.Contains(a)).ToList())
            {
                _wledContactThrottles[oldAddr].Pending = false;
                _wledContactThrottles[oldAddr].Timer?.Dispose();
                _wledContactThrottles.Remove(oldAddr);
            }
        }
    }

    void SendWledConnectionFor(WledConnection connection, bool resetThrottle)
    {
        if (resetThrottle) MarkWledThrottleSent(connection.BaseUrl);
        lock (_wledSendLock)
        {
            if (_config() is not { } config) return;
            var devices = new JsonObject();
            foreach (var device in config.Wled.Devices)
            {
                if (config.Wled.Enabled && device.Host.Trim() != "" && _wled?.For(device.Host) == connection)
                    devices[device.Id] = BuildWledDeviceConnection(device, config.Wled, includeAllFields: false, includeTestProtocol: false, explicitTestProtocol: null, trackPresetDiff: true);
            }
            if (devices.Count > 0)
                Send("wledConnection", new JsonObject { ["devices"] = devices });
        }
    }

    void SendWledConnectionAll()
    {
        lock (_wledSendLock)
        {
            if (_config() is not { } config || config.Wled.Devices.Count == 0) return;
            var devices = new JsonObject();
            foreach (var device in config.Wled.Devices)
            {
                if (config.Wled.Enabled && device.Host.Trim() != "" && _wled?.For(device.Host) is { } conn)
                    MarkWledThrottleSent(conn.BaseUrl);
                devices[device.Id] = BuildWledDeviceConnection(device, config.Wled, includeAllFields: false, includeTestProtocol: false, explicitTestProtocol: null, trackPresetDiff: true);
            }
            Send("wledConnection", new JsonObject { ["devices"] = devices });
        }
    }

    void ReconcileWledTestProtocolsAfterSave()
    {
        lock (_wledSendLock)
        {
            var config = _config();
            var devices = new JsonObject();
            lock (_lock)
            {
                SyncWledDeviceHostsLocked(config.Wled);
                var activeIds = config.Wled.Devices.Select(d => d.Id).ToHashSet();
                foreach (var oldId in _wledSentPresets.Keys.Where(id => !activeIds.Contains(id)).ToList())
                    _wledSentPresets.Remove(oldId);
                foreach (var oldId in _wledSentTestProtocols.Keys.Where(id => !activeIds.Contains(id)).ToList())
                    _wledSentTestProtocols.Remove(oldId);
                foreach (var device in config.Wled.Devices)
                {
                    var current = GetStoredWledTestProtocolLocked(device);
                    if (!string.Equals(_wledSentTestProtocols.GetValueOrDefault(device.Id), current, StringComparison.Ordinal))
                        devices[device.Id] = BuildWledDeviceConnection(device, config.Wled, includeAllFields: false, includeTestProtocol: false, explicitTestProtocol: null, trackPresetDiff: true);
                }
            }
            if (devices.Count > 0)
                Send("wledConnection", new JsonObject { ["devices"] = devices });
        }
    }

    static string NormalizeWledHost(string host)
    {
        var trimmed = host.Trim();
        if (trimmed == "") return "";
        try { return WledHttpClient.BaseUrl(trimmed); }
        catch (Exception e) when (e is UriFormatException or ArgumentException) { return trimmed; }
    }

    void SyncWledDeviceHostsLocked(WledSettings settings)
    {
        var ids = settings.Devices.Select(d => d.Id).ToHashSet();
        foreach (var oldId in _wledDeviceHosts.Keys.Where(id => !ids.Contains(id)).ToList()) _wledDeviceHosts.Remove(oldId);
        foreach (var oldId in _wledTestProtocols.Keys.Where(id => !ids.Contains(id)).ToList()) _wledTestProtocols.Remove(oldId);
        foreach (var oldId in _wledDeviceLeds.Keys.Where(id => !ids.Contains(id)).ToList()) _wledDeviceLeds.Remove(oldId);
        foreach (var oldId in _wledTestSeq.Keys.Where(id => !ids.Contains(id)).ToList()) _wledTestSeq.Remove(oldId);

        foreach (var device in settings.Devices)
        {
            var normalized = NormalizeWledHost(device.Host);
            var hadHost = _wledDeviceHosts.TryGetValue(device.Id, out var prevHost);
            var hostChanged = hadHost && !string.Equals(prevHost, normalized, StringComparison.OrdinalIgnoreCase);
            var protocolHostMismatch = _wledTestProtocols.TryGetValue(device.Id, out var stored)
                && !string.Equals(stored.Address, normalized, StringComparison.OrdinalIgnoreCase);
            var ledsHostMismatch = _wledDeviceLeds.TryGetValue(device.Id, out var storedLeds)
                && !string.Equals(storedLeds.Address, normalized, StringComparison.OrdinalIgnoreCase);
            if (hostChanged || protocolHostMismatch)
            {
                _wledTestProtocols.Remove(device.Id);
                _wledTestSeq[device.Id] = ++_nextWledTestSeq;
            }
            if (hostChanged || ledsHostMismatch)
                _wledDeviceLeds.Remove(device.Id);
            _wledDeviceHosts[device.Id] = normalized;
        }
    }

    string? GetStoredWledTestProtocolLocked(WledDevice device)
    {
        if (!_wledTestProtocols.TryGetValue(device.Id, out var entry)) return null;
        return string.Equals(entry.Address, NormalizeWledHost(device.Host), StringComparison.OrdinalIgnoreCase)
            ? entry.Protocol
            : null;
    }

    static (string? Connection, string? Protocol) MapWledState(WledConnectionState? state) => state switch
    {
        WledConnectionState.Connecting => ("connecting", null),
        WledConnectionState.ConnectedWebSocket => ("websocket", "websocket"),
        WledConnectionState.ConnectedHttp => ("http", "http"),
        WledConnectionState.Reconnecting => ("reconnecting", null),
        WledConnectionState.Disconnected => ("disconnected", null),
        _ => (null, null),
    };

    static JsonObject WledPresetsJson(IReadOnlyDictionary<int, string> presets)
    {
        var obj = new JsonObject();
        foreach (var (id, name) in presets.OrderBy(kv => kv.Key))
            obj[id.ToString(CultureInfo.InvariantCulture)] = name;
        return obj;
    }

    static bool PresetsEqual(IReadOnlyDictionary<int, string>? a, IReadOnlyDictionary<int, string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        foreach (var (k, v) in a)
            if (!b.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal))
                return false;
        return true;
    }

    JsonObject BuildWledDeviceConnection(WledDevice device, WledSettings settings, bool includeAllFields, bool includeTestProtocol, string? explicitTestProtocol, bool trackPresetDiff)
    {
        var conn = settings.Enabled && device.Host.Trim() != "" ? _wled?.For(device.Host) : null;
        var (connectionName, protocol) = MapWledState(conn?.State);
        string? storedTestProtocol;
        int? storedLedCount = null, storedMaxSegments = null;
        lock (_lock)
        {
            storedTestProtocol = GetStoredWledTestProtocolLocked(device);
            if (_wledDeviceLeds.TryGetValue(device.Id, out var ledsEntry)
                && string.Equals(ledsEntry.Address, NormalizeWledHost(device.Host), StringComparison.OrdinalIgnoreCase))
            {
                storedLedCount = ledsEntry.LedCount;
                storedMaxSegments = ledsEntry.MaxSegments;
            }
        }
        var obj = new JsonObject
        {
            ["connection"] = connectionName,
            ["protocol"] = protocol,
            ["lastContactAt"] = conn?.LastContactAt,
            ["ledCount"] = conn?.LedCount ?? storedLedCount,
            ["maxSegments"] = conn?.MaxSegments ?? storedMaxSegments,
        };

        var presets = settings.Enabled && device.Host.Trim() != "" ? _wled?.MetadataFor(device.Host)?.Presets : null;
        if (includeAllFields)
        {
            obj["presets"] = presets is null ? null : WledPresetsJson(presets);
            obj["testProtocol"] = storedTestProtocol;
        }
        else
        {
            if (trackPresetDiff)
            {
                var hadBefore = _wledSentPresets.TryGetValue(device.Id, out var prev);
                if (!PresetsEqual(prev, presets) && (hadBefore || presets is not null))
                {
                    _wledSentPresets[device.Id] = presets;
                    obj["presets"] = presets is null ? null : WledPresetsJson(presets);
                }
            }
            if (includeTestProtocol)
            {
                _wledSentTestProtocols[device.Id] = explicitTestProtocol;
                obj["testProtocol"] = explicitTestProtocol;
            }
            else
            {
                var prevTestProtocol = _wledSentTestProtocols.GetValueOrDefault(device.Id);
                if (!string.Equals(prevTestProtocol, storedTestProtocol, StringComparison.Ordinal))
                {
                    _wledSentTestProtocols[device.Id] = storedTestProtocol;
                    obj["testProtocol"] = storedTestProtocol;
                }
            }
        }
        return obj;
    }

    /// <summary>Every 30 s: OBS started later shows as connected, a lost connection as an error.
    /// While OBS was never reached it stays "disconnected" quietly, as OBS not running is normal.</summary>
    public async Task CheckObsAsync()
    {
        var settings = _config().Obs;
        if (!settings.Enabled) return;
        string before;
        lock (_lock) before = _plugins["obs"].Status;
        try
        {
            await ObsSink.TestAsync(settings, CancellationToken.None);
            if (before is "connected" or "ruleFailed") return; // keep a failed rule visible
            Logged(DateTimeOffset.Now, LogLevel.Information, $"OBS reached at {settings.Host}:{settings.Port}");
            PluginResult("obs", null);
        }
        catch (Exception e)
        {
            if (before is "error" or "disconnected") return;
            Logged(DateTimeOffset.Now, LogLevel.Warning, $"OBS at {settings.Host}:{settings.Port} not reachable: {e.Message}");
            PluginResult("obs", e);
        }
    }

    /// <summary>Follows the WLED connections: every device of an address takes the connection's state, and only
    /// a real change (connected &lt;-&gt; error) is reported, so the window is not toasted on every switch between
    /// WebSocket and HTTP. A failed rule stays visible while the connection is up.</summary>
    internal void WledStateChanged(WledConnection connection, WledConnectionState state)
    {
        if (_config() is not { } config || !config.Wled.Enabled) return;
        // The connection may already be further (messages can arrive out of order): take its state as it is now.
        var current = connection.State;
        var status = current switch
        {
            WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp => "connected",
            WledConnectionState.Disconnected => "error",
            _ => null, // still trying: the last report stands
        };
        if (status is null) return;
        List<(LogLevel Level, string Message)> logs = [];
        bool changed = false;
        bool newError = false;
        (string Status, string? Error) pluginState = default;
        JsonObject? devices = null;
        lock (_lock)
        {
            var map = _devices["wled"];
            foreach (var device in config.Wled.Devices.Where(d => d.Host.Trim() != "" && _wled?.For(d.Host) == connection))
            {
                _wledHosts[device.Id] = connection.BaseUrl;
                var before = map.GetValueOrDefault(device.Id).Status;
                if (status == "connected")
                {
                    if (before is "connected" or "ruleFailed") continue; // keep a failed rule visible while connected
                    map[device.Id] = ("connected", null);
                    logs.Add((LogLevel.Information, $"WLED {device.Name} reached at {device.Host}"));
                    changed = true;
                }
                else
                {
                    if (before == "error") continue;
                    var err = PluginMessage("wled", new WledUnavailableException(device.Host));
                    map[device.Id] = ("error", err);
                    logs.Add((LogLevel.Warning, $"WLED {device.Name} at {device.Host} not reachable"));
                    changed = true;
                    newError = true;
                }
            }
            if (changed)
            {
                pluginState = RecomputeWledPluginLocked(config.Wled, out devices);
            }
        }
        foreach (var (level, message) in logs) Logged(DateTimeOffset.Now, level, message);
        if (changed) Send("pluginStatus", new JsonObject { ["id"] = "wled", ["status"] = pluginState.Status, ["lastError"] = pluginState.Error, ["devices"] = devices });
        if (newError) Problem?.Invoke("WledFailed", "plugins");
    }

    /// <summary>Reconciles WLED device statuses after <see cref="WledConnections.Configure"/> so newly added,
    /// changed or removed devices match their connection's current state without waiting for the next transition.</summary>
    internal void SyncWledStatus()
    {
        if (_config() is not { } config || _wled is not { } connections) return;
        List<(LogLevel Level, string Message)> logs = [];
        bool changed = false;
        bool newError = false;
        (string Status, string? Error) pluginState = default;
        JsonObject? devices = null;
        lock (_lock)
        {
            var map = _devices["wled"];
            var beforePlugin = _plugins["wled"];
            var ids = config.Wled.Devices.Select(d => d.Id).ToHashSet();
            foreach (var oldId in map.Keys.Where(id => !ids.Contains(id)).ToList()) { map.Remove(oldId); changed = true; }
            foreach (var oldId in _wledHosts.Keys.Where(id => !ids.Contains(id)).ToList()) _wledHosts.Remove(oldId);
            SyncWledDeviceHostsLocked(config.Wled);
            if (!config.Wled.Enabled)
            {
                if (map.Count > 0) { map.Clear(); changed = true; }
                _wledHosts.Clear();
                _wledTestProtocols.Clear();
                pluginState = _plugins["wled"] = ("disconnected", null);
                devices = new JsonObject([.. config.Wled.Devices.Select(d => KeyValuePair.Create(d.Id, (JsonNode?)new JsonObject { ["status"] = "disconnected", ["lastError"] = null }))]);
                changed |= pluginState != beforePlugin;
            }
            else
            {
                foreach (var device in config.Wled.Devices)
                {
                    var connection = device.Host.Trim() != "" ? connections.For(device.Host) : null;
                    var address = connection?.BaseUrl;
                    var hostChanged = !string.Equals(_wledHosts.GetValueOrDefault(device.Id), address, StringComparison.OrdinalIgnoreCase);
                    if (hostChanged) _wledTestProtocols.Remove(device.Id);
                    if (connection is null)
                    {
                        _wledHosts.Remove(device.Id);
                        if (map.Remove(device.Id)) changed = true;
                        continue;
                    }
                    _wledHosts[device.Id] = address!;
                    var before = map.GetValueOrDefault(device.Id);
                    var status = connection.State switch
                    {
                        WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp => "connected",
                        WledConnectionState.Disconnected => "error",
                        _ => null,
                    };
                    if (status == "connected")
                    {
                        if (!hostChanged && before.Status is "connected" or "ruleFailed") continue;
                        map[device.Id] = ("connected", null);
                        logs.Add((LogLevel.Information, $"WLED {device.Name} reached at {device.Host}"));
                        changed = true;
                    }
                    else if (status == "error")
                    {
                        if (!hostChanged && before.Status == "error") continue;
                        var err = PluginMessage("wled", new WledUnavailableException(device.Host));
                        map[device.Id] = ("error", err);
                        logs.Add((LogLevel.Warning, $"WLED {device.Name} at {device.Host} not reachable"));
                        changed = true;
                        if (before.Status != "error") newError = true;
                    }
                    else if (hostChanged && map.Remove(device.Id))
                    {
                        changed = true;
                    }
                }
                pluginState = RecomputeWledPluginLocked(config.Wled, out devices);
                changed |= pluginState != beforePlugin;
            }
        }
        foreach (var (level, message) in logs) Logged(DateTimeOffset.Now, level, message);
        if (changed) Send("pluginStatus", new JsonObject { ["id"] = "wled", ["status"] = pluginState.Status, ["lastError"] = pluginState.Error, ["devices"] = devices });
        if (newError) Problem?.Invoke("WledFailed", "plugins");
    }

    (string Status, string? Error) RecomputeWledPluginLocked(WledSettings wled, out JsonObject devices)
    {
        var map = _devices["wled"];
        var all = wled.Devices.Select(d => (d.Id, d.Name, State: map.GetValueOrDefault(d.Id))).ToList();
        var bad = all.Where(d => d.State.Status is "error" or "ruleFailed").OrderBy(d => d.State.Status).FirstOrDefault(); // "error" first
        var pluginState = _plugins["wled"] = bad.Name is not null ? (bad.State.Status, $"{bad.Name}: {bad.State.Error}")
            : (all.Count > 0 && all.All(d => d.State.Status == "connected") ? "connected" : "disconnected", null);
        devices = new JsonObject([.. all.Select(d => KeyValuePair.Create(d.Id, (JsonNode?)new JsonObject
        {
            ["status"] = d.State.Status ?? "disconnected",
            ["lastError"] = d.State.Error,
        }))]);
        return pluginState;
    }

    internal TimeSpan SteadyPreviewDuration { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The plugin page's Test button: runs one rule now, whatever its event.</summary>
    async Task TestRuleAsync(string? plugin, string? ruleId)
    {
        var config = _config();
        string? deviceId = null;
        try
        {
            if (plugin == "sound" && config.Sound.Rules.FirstOrDefault(r => r.Id == ruleId) is { } sound)
                SoundSink.Play(sound.Sound, Math.Clamp(sound.Volume, 0, 100) / 100f);
            else if (plugin == "wled" && config.Wled.Devices.FirstOrDefault(d => d.Rules.Any(r => r.Id == ruleId)) is { } device)
            {
                deviceId = device.Id;
                if (string.IsNullOrWhiteSpace(device.Host))
                    throw new InvalidDataException("No WLED address configured.");
                // Over the kept connection when there is one, otherwise over plain HTTP like the Test button.
                var connection = _wled?.For(device.Host);
                void OnLater(IEventSink _, Exception? e)
                {
                    if (e is WledUnavailableException && connection is not null) return;
                    PluginResult("wled", e, device.Id);
                }
                var sink = connection is not null
                    ? new WledSink(connection, connection.BaseUrl, device, OnLater, PluginHttp)
                    : new WledSink(PluginHttp, device, OnLater);
                await sink.RunAsync(device.Rules.First(r => r.Id == ruleId), CancellationToken.None);
            }
            else if (plugin == "hue" && config.Hue.Bridges.FirstOrDefault(b => b.Rules.Any(r => r.Id == ruleId)) is { } bridge)
            {
                deviceId = bridge.Id;
                if (string.IsNullOrWhiteSpace(bridge.Host))
                    throw new InvalidDataException("No Hue Bridge address configured.");
                if (bridge.AppKey == "")
                    throw new HueException(1, "Not paired yet: press the link button on the bridge, then Pair.");
                await new HueSink(PluginHttp, bridge, (_, e) => PluginResult("hue", e, bridge.Id)).RunAsync(bridge.Rules.First(r => r.Id == ruleId), CancellationToken.None);
            }
            else
            {
                Send("testResult", new JsonObject { ["id"] = plugin, ["ruleId"] = ruleId, ["kind"] = "rule", ["ok"] = false, ["error"] = "Rule not found." });
                return;
            }
            PluginResult(plugin, null, deviceId);
            Send("testResult", new JsonObject { ["id"] = plugin, ["ruleId"] = ruleId, ["kind"] = "rule", ["ok"] = true, ["error"] = null });
        }
        catch (Exception e)
        {
            Logged(DateTimeOffset.Now, LogLevel.Warning, $"{plugin} rule test failed: {e.Message}");
            if (!(plugin == "wled" && e is WledUnavailableException && deviceId is not null
                && config.Wled.Devices.FirstOrDefault(d => d.Id == deviceId) is { } dev && _wled?.For(dev.Host) is not null))
                PluginResult(plugin, e, deviceId);
            Send("testResult", new JsonObject { ["id"] = plugin, ["ruleId"] = ruleId, ["kind"] = "rule", ["ok"] = false, ["error"] = e.Message });
        }
    }

    /// <summary>The plugin page's steady light preview button: shows one Player state briefly, then restores.</summary>
    async Task TestSteadyAsync(string? plugin, string? deviceId, string? health, int? plates, bool dead)
    {
        var config = _config();
        var level = SteadyLightSettings.HealthLevels.Contains(health) ? health : "full";
        var clampedPlates = plates is { } p ? Math.Clamp(p, 0, 2) : (int?)null;
        var state = dead ? new PlayerState("preview", null, null, true) : new PlayerState("preview", clampedPlates, level, false);
        try
        {
            if (plugin == "wled" && config.Wled.Devices.FirstOrDefault(d => d.Id == deviceId) is { } device)
            {
                if (string.IsNullOrWhiteSpace(device.Host))
                    throw new InvalidDataException("No WLED address configured.");
                if (device.Steady.Mode == "off")
                    throw new InvalidDataException("Steady light is turned off for this WLED device.");
                var connection = _wled?.For(device.Host);
                void OnLater(IEventSink _, Exception? e)
                {
                    if (e is WledUnavailableException && connection is not null) return;
                    PluginResult("wled", e, device.Id);
                }
                var sink = connection is not null
                    ? new WledSink(connection, connection.BaseUrl, device, OnLater, PluginHttp)
                    : new WledSink(PluginHttp, device, OnLater);
                var duration = device.Steady.Behavior == "brief" && SteadyPreviewDuration == TimeSpan.FromSeconds(3)
                    ? device.Steady.DisplaySeconds
                    : SteadyPreviewDuration.TotalSeconds;
                await sink.PreviewSteadyAsync(state, duration, CancellationToken.None, withChangeFlash: device.Steady.FlashOnChange);
            }
            else if (plugin == "hue" && config.Hue.Bridges.FirstOrDefault(b => b.Id == deviceId) is { } bridge)
            {
                if (string.IsNullOrWhiteSpace(bridge.Host))
                    throw new InvalidDataException("No Hue Bridge address configured.");
                if (bridge.AppKey == "")
                    throw new HueException(1, "Not paired yet: press the link button on the bridge, then Pair.");
                if (bridge.Steady.Mode == "off")
                    throw new InvalidDataException("Steady light is turned off for this Hue Bridge.");
                var duration = bridge.Steady.Behavior == "brief" && SteadyPreviewDuration == TimeSpan.FromSeconds(3)
                    ? bridge.Steady.DisplaySeconds
                    : SteadyPreviewDuration.TotalSeconds;
                await new HueSink(PluginHttp, bridge, (_, e) => PluginResult("hue", e, bridge.Id))
                    .PreviewSteadyAsync(state, duration, CancellationToken.None, withChangeFlash: bridge.Steady.FlashOnChange);
            }
            else
            {
                Send("testResult", new JsonObject { ["id"] = plugin, ["device"] = deviceId, ["kind"] = "steady", ["ok"] = false, ["error"] = "Device not found." });
                return;
            }
            PluginResult(plugin, null, deviceId);
            Send("testResult", new JsonObject { ["id"] = plugin, ["device"] = deviceId, ["kind"] = "steady", ["ok"] = true, ["error"] = null });
        }
        catch (Exception e)
        {
            Logged(DateTimeOffset.Now, LogLevel.Warning, $"{plugin} steady light preview failed: {e.Message}");
            if (!(plugin == "wled" && e is WledUnavailableException && deviceId is not null
                && config.Wled.Devices.FirstOrDefault(d => d.Id == deviceId) is { } dev && _wled?.For(dev.Host) is not null))
                PluginResult(plugin, e, deviceId);
            Send("testResult", new JsonObject { ["id"] = plugin, ["device"] = deviceId, ["kind"] = "steady", ["ok"] = false, ["error"] = e.Message });
        }
    }

    JsonObject WledPlugin(WledSettings w)
    {
        // Note: WledPlugin is called while holding _lock (from Snapshot()).
        // Read connection/metadata/testProtocol directly without taking _wledSendLock to keep lock order acyclic.
        lock (_lock)
            return new JsonObject
            {
                ["id"] = "wled",
                ["enabled"] = w.Enabled,
                ["status"] = _plugins["wled"].Status,
                ["lastError"] = _plugins["wled"].Error,
                ["config"] = new JsonObject(),
                ["devices"] = new JsonArray([.. w.Devices.Select(d =>
                {
                    var dev = BuildWledDeviceConnection(d, w, includeAllFields: true, includeTestProtocol: false, explicitTestProtocol: null, trackPresetDiff: false);
                    dev["id"] = d.Id;
                    dev["name"] = d.Name;
                    dev["host"] = d.Host;
                    dev["steady"] = Steady(d.Steady);
                    dev["status"] = _devices["wled"].GetValueOrDefault(d.Id).Status ?? "disconnected";
                    dev["lastError"] = _devices["wled"].GetValueOrDefault(d.Id).Error;
                    dev["rules"] = new JsonArray([.. d.Rules.Select(r => (JsonNode)new JsonObject
                    {
                        ["id"] = r.Id, ["event"] = r.Event, ["action"] = r.Action, ["color"] = r.Color,
                        ["effect"] = r.Effect, ["durationSeconds"] = r.DurationSeconds, ["preset"] = r.Preset, ["target"] = r.Target,
                    })]);
                    return (JsonNode)dev;
                })]),
                ["rules"] = new JsonArray(),
            };
    }

    // ---------- Hue plugin ----------

    /// <summary>The Test button of one bridge (or of all): also loads its rooms and scenes for the rule lists.</summary>
    async Task TestHueAsync(string? bridgeId)
    {
        foreach (var bridge in _config().Hue.Bridges.Where(b => bridgeId is null || b.Id == bridgeId))
            try
            {
                var name = await LoadHueAsync(bridge);
                Logged(DateTimeOffset.Now, LogLevel.Information, $"Hue {name} reached at {bridge.Host}");
                PluginResult("hue", null, bridge.Id);
            }
            catch (Exception e)
            {
                Logged(DateTimeOffset.Now, LogLevel.Warning, $"Hue test at {bridge.Host} failed: {e.Message}");
                PluginResult("hue", e, bridge.Id);
            }
    }

    async Task<string> LoadHueAsync(HueBridge bridge)
    {
        var (name, rooms, scenes, lights) = await HueSink.TestAsync(PluginHttp, bridge, CancellationToken.None);
        lock (_lock) _hueLists[bridge.Id] = (rooms, scenes, lights);
        return name;
    }

    /// <summary>The Pair button: the link button on the bridge was pressed; saves the app key the bridge hands out.</summary>
    async Task PairHueAsync(string? bridgeId)
    {
        if (_config().Hue.Bridges.FirstOrDefault(b => b.Id == bridgeId) is not { } bridge) return;
        try
        {
            var key = await HueSink.PairAsync(PluginHttp, bridge.Host, CancellationToken.None);
            var config = _config();
            Apply(config with { Hue = config.Hue with { Bridges = [.. config.Hue.Bridges.Select(b => b.Id == bridge.Id ? b with { AppKey = key } : b)] } });
            Logged(DateTimeOffset.Now, LogLevel.Information, $"Paired with the Hue Bridge at {bridge.Host}");
            await TestHueAsync(bridge.Id);
        }
        catch (Exception e)
        {
            Logged(DateTimeOffset.Now, LogLevel.Warning, $"Pairing with the Hue Bridge at {bridge.Host} failed: {e.Message}");
            PluginResult("hue", e, bridge.Id);
        }
    }

    /// <summary>Periodic reachability check of the Hue bridges. Reports only changes.</summary>
    public async Task CheckHueAsync()
    {
        var settings = _config().Hue;
        if (!settings.Enabled) return;
        foreach (var bridge in settings.Bridges.Where(b => b.Host != "" && b.AppKey != ""))
        {
            string? before;
            lock (_lock) before = _devices["hue"].GetValueOrDefault(bridge.Id).Status;
            try
            {
                await LoadHueAsync(bridge);
                if (before is "connected" or "ruleFailed") continue; // keep a failed rule visible
                Logged(DateTimeOffset.Now, LogLevel.Information, $"Hue {bridge.Name} reached at {bridge.Host}");
                PluginResult("hue", null, bridge.Id);
            }
            catch (Exception e)
            {
                if (before == "error") continue;
                Logged(DateTimeOffset.Now, LogLevel.Warning, $"Hue {bridge.Name} at {bridge.Host} not reachable: {e.Message}");
                PluginResult("hue", e, bridge.Id);
            }
        }
    }

    // What the host knows about a bridge beyond its settings. The app key stays in the host.
    JsonObject HueState(HueBridge b)
    {
        lock (_lock)
        {
            var lists = _hueLists.GetValueOrDefault(b.Id);
            return new JsonObject
            {
                ["paired"] = b.AppKey != "",
                ["status"] = _devices["hue"].GetValueOrDefault(b.Id).Status ?? "disconnected",
                ["lastError"] = _devices["hue"].GetValueOrDefault(b.Id).Error,
                ["rooms"] = lists.Rooms?.DeepClone(),
                ["scenes"] = lists.Scenes?.DeepClone(),
                ["lights"] = lists.Lights?.DeepClone(),
            };
        }
    }

    JsonObject Hue(HueSettings h)
    {
        lock (_lock)
            return new JsonObject
            {
                ["id"] = "hue",
                ["enabled"] = h.Enabled,
                ["status"] = _plugins["hue"].Status,
                ["lastError"] = _plugins["hue"].Error,
                ["config"] = new JsonObject(),
                ["devices"] = new JsonArray([.. h.Bridges.Select(b =>
                {
                    var d = HueState(b);
                    d["id"] = b.Id;
                    d["name"] = b.Name;
                    d["host"] = b.Host;
                    d["steady"] = Steady(b.Steady);
                    d["steadyGroup"] = b.SteadyGroup;
                    d["rules"] = new JsonArray([.. b.Rules.Select(r => (JsonNode)new JsonObject
                    {
                        ["id"] = r.Id, ["event"] = r.Event, ["action"] = r.Action, ["group"] = r.Group, ["color"] = r.Color,
                        ["effect"] = r.Effect, ["durationSeconds"] = r.DurationSeconds, ["scene"] = r.Scene, ["target"] = r.Target,
                    })]);
                    return (JsonNode)d;
                })]),
                ["rules"] = new JsonArray(),
            };
    }

    /// <summary>The window never sees the app key: a bridge keeps the one from <paramref name="current"/> while its address stays.</summary>
    public static HueSettings HueFrom(JsonObject p, HueSettings current) => new(
        (bool?)p["enabled"] ?? false,
        [.. (p["devices"]?.AsArray() ?? []).Select(d =>
        {
            var id = (string?)d!["id"] ?? Guid.NewGuid().ToString("N");
            var host = ((string?)d["host"] ?? "").Trim();
            return new HueBridge(id, ((string?)d["name"] ?? "").Trim(), host,
                current.Bridges.FirstOrDefault(b => b.Id == id && b.Host == host)?.AppKey ?? "",
                [.. (d["rules"]?.AsArray() ?? []).Select(r => new HueRule(
                    (string?)r!["id"] ?? Guid.NewGuid().ToString("N"), (string?)r["event"] ?? "", (string?)r["action"] ?? "",
                    (string?)r["group"] ?? "0", ((string?)r["color"] ?? "#FF0000").ToUpperInvariant(), (string?)r["effect"] ?? "blink",
                    (double?)r["durationSeconds"] ?? 1.5, (string?)r["scene"] ?? "", (string?)r["target"] ?? ""))],
                SteadyFrom(d["steady"]), (string?)d["steadyGroup"] ?? "0");
        })]);

    JsonObject SoundPlugin(SoundSettings s)
    {
        lock (_lock)
            return new JsonObject
            {
                ["id"] = "sound",
                ["enabled"] = s.Enabled,
                ["status"] = _plugins["sound"].Status,
                ["lastError"] = _plugins["sound"].Error,
                ["config"] = new JsonObject(),
                ["rules"] = new JsonArray([.. s.Rules.Select(r => (JsonNode)new JsonObject { ["id"] = r.Id, ["event"] = r.Event, ["sound"] = r.Sound, ["volume"] = r.Volume })]),
            };
    }

    /// <summary>The steady light of a device as the window shows it; every field is sent back with <see cref="WledFrom"/>
    /// and <see cref="HueFrom"/>.</summary>
    static JsonObject Steady(SteadyLightSettings s) => new()
    {
        ["mode"] = s.Mode,
        ["behavior"] = s.Behavior,
        ["displaySeconds"] = s.DisplaySeconds,
        ["flashOnChange"] = s.FlashOnChange,
        ["flashEffect"] = s.FlashEffect,
        ["flashSeconds"] = s.FlashSeconds,
        ["spectrum"] = new JsonArray([.. s.Spectrum.Select(c => (JsonNode)c)]),
        ["health"] = new JsonArray([.. s.Health.Select(c => (JsonNode)c)]),
        ["plateColor"] = s.PlateColor,
        ["deadColor"] = s.DeadColor,
        ["deadBrightness"] = s.DeadBrightness,
        ["sectors"] = new JsonArray([.. s.Sectors.Select(x => (JsonNode)new JsonObject
        {
            ["id"] = x.Id, ["role"] = x.Role, ["from"] = x.From, ["to"] = x.To,
            ["lights"] = new JsonArray([.. x.Lights.Select(l => (JsonNode)l)]),
        })]),
    };

    /// <summary>The steady light back from the window; a device that sends no object, or only part of one, keeps the
    /// default for what it leaves out (the mode off).</summary>
    public static SteadyLightSettings SteadyFrom(JsonNode? node)
    {
        if (node is not JsonObject p) return SteadyLightSettings.Default;
        var defaults = SteadyLightSettings.Default;
        static List<string> Colours(JsonNode? node, IReadOnlyList<string> fallback) =>
            node is JsonArray list && list.Count > 0 ? [.. list.Select(c => ((string?)c ?? "").ToUpperInvariant())] : [.. fallback];
        var dead = ((string?)p["deadColor"] ?? "").Trim();
        var plate = ((string?)p["plateColor"] ?? "").Trim();
        return new SteadyLightSettings
        {
            Mode = (string?)p["mode"] ?? "off",
            Behavior = (string?)p["behavior"] ?? defaults.Behavior,
            DisplaySeconds = (double?)p["displaySeconds"] ?? defaults.DisplaySeconds,
            FlashOnChange = (bool?)p["flashOnChange"] ?? defaults.FlashOnChange,
            FlashEffect = (string?)p["flashEffect"] ?? defaults.FlashEffect,
            FlashSeconds = (double?)p["flashSeconds"] ?? defaults.FlashSeconds,
            Spectrum = Colours(p["spectrum"], defaults.Spectrum),
            Health = Colours(p["health"], defaults.Health),
            PlateColor = plate == "" ? defaults.PlateColor : plate.ToUpperInvariant(),
            DeadColor = dead == "" ? defaults.DeadColor : dead.ToUpperInvariant(),
            DeadBrightness = (int?)p["deadBrightness"] ?? defaults.DeadBrightness,
            Sectors = p["sectors"] is JsonArray secs
                ? [.. secs.Where(x => x is not null).Select(x => new SteadySector(
                    (string?)x!["id"] ?? "", (string?)x["role"] ?? "", (int?)x["from"] ?? 0, (int?)x["to"] ?? 0,
                    [.. (x["lights"]?.AsArray() ?? []).Select(l => (string?)l ?? "")]))]
                : [],
        };
    }

    public static WledSettings WledFrom(JsonObject p) => new(
        (bool?)p["enabled"] ?? false,
        [.. (p["devices"]?.AsArray() ?? []).Select(d =>
        {
            var rules = (d["rules"]?.AsArray() ?? []).Select(r => new WledRule(
                (string?)r!["id"] ?? Guid.NewGuid().ToString("N"), (string?)r["event"] ?? "", (string?)r["action"] ?? "",
                ((string?)r["color"] ?? "#FF0000").ToUpperInvariant(), (string?)r["effect"] ?? "blink",
                (double?)r["durationSeconds"] ?? 1.5, (int?)r["preset"] ?? 1, (string?)r["target"] ?? "")).ToList();
            return new WledDevice((string?)d!["id"] ?? Guid.NewGuid().ToString("N"), ((string?)d["name"] ?? "").Trim(),
                ((string?)d["host"] ?? "").Trim(), rules, SteadyFrom(d["steady"]));
        })]);

    public static SoundSettings SoundFrom(JsonObject p) => new(
        (bool?)p["enabled"] ?? false,
        [.. p["rules"]!.AsArray().Select(r => new SoundRule(
            (string?)r!["id"] ?? Guid.NewGuid().ToString("N"), (string?)r["event"] ?? "", ((string?)r["sound"] ?? "ding").Trim().Trim('"'), (int?)r["volume"] ?? 80))]);

    /// <param name="device">The WLED or Hue device the result is for; the plugin's status is then the worst of its devices.</param>
    void PluginResult(string id, Exception? error, string? device = null)
    {
        bool newFailure;
        (string Status, string? Error) state;
        JsonObject? devices;
        lock (_lock) RecordPluginResultLocked(id, error, device, out newFailure, out state, out devices);
        Send("pluginStatus", new JsonObject { ["id"] = id, ["status"] = state.Status, ["lastError"] = state.Error, ["devices"] = devices });
        if (newFailure && id is not ("homeassistant" or "overlay"))
            Problem?.Invoke(id switch { "obs" => "ObsFailed", "mqtt" => "MqttFailed", "wled" => "WledFailed", "hue" => "HueFailed", _ => "SoundFailed" }, "plugins");
    }

    void RecordPluginResultLocked(string id, Exception? error, string? device, out bool newFailure, out (string Status, string? Error) state, out JsonObject? devices)
    {
        devices = null;
        newFailure = error is not null && (device is null ? _plugins[id].Status : _devices[id].GetValueOrDefault(device).Status) != "error";
        // Reached, but a rule failed (OBS answered with an error code, WLED with an HTTP status, Hue with an error other
        // than "not paired"): not a connection problem.
        // OBS: also a file that could not be moved or deleted, or ffmpeg failing.
        var ruleFailed = id switch
        {
            "obs" => error is not null && !ObsUnreachable(error),
            "wled" => error is HttpRequestException { StatusCode: not null } or InvalidDataException, // also a sector that does not fit the strip
            _ => error is HueException { Type: not (1 or 101) },
        };
        state = (error is null ? (id is "sound" or "overlay" ? "ready" : "connected") : ruleFailed ? "ruleFailed" : "error",
            error is null ? null : PluginMessage(id, error));
        if (device is null) _plugins[id] = state;
        else
        {
            var map = _devices[id];
            map[device] = state;
            var config = _config();
            if (id == "wled")
            {
                state = RecomputeWledPluginLocked(config.Wled, out devices);
            }
            else
            {
                var all = config.Hue.Bridges.Select(b => (b.Id, b.Name, State: map.GetValueOrDefault(b.Id))).ToList();
                var bad = all.Where(d => d.State.Status is "error" or "ruleFailed").OrderBy(d => d.State.Status).FirstOrDefault(); // "error" first
                state = _plugins[id] = bad.Name is not null ? (bad.State.Status, $"{bad.Name}: {bad.State.Error}")
                    : (all.Count > 0 && all.All(d => d.State.Status == "connected") ? "connected" : "disconnected", null);
                devices = new JsonObject([.. config.Hue.Bridges.Select(b => KeyValuePair.Create(b.Id, (JsonNode?)HueState(b)))]);
            }
        }
    }

    static bool ObsUnreachable(Exception e) => e switch
    {
        AggregateException all => all.InnerExceptions.Any(ObsUnreachable),
        ObsException obs => obs.Connection,
        _ => e is WebSocketException or OperationCanceledException or System.Net.Sockets.SocketException or HttpRequestException,
    };

    static string PluginMessage(string id, Exception e) => e switch
    {
        ObsException or MqttRefusedException or HueException or WledUnavailableException => e.Message,
        HttpRequestException { StatusCode: not null } => e.Message,
        WebSocketException or OperationCanceledException or System.Net.Sockets.SocketException or HttpRequestException => id switch
        {
            "obs" => "OBS is not reachable.",
            "wled" => "The WLED controller is not reachable.",
            "hue" => "The Hue Bridge is not reachable.",
            _ => "The MQTT broker is not reachable.",
        },
        _ when e.InnerException is System.Net.Sockets.SocketException => "The MQTT broker is not reachable.",
        _ => e.Message,
    };

    JsonObject Mqtt(MqttSettings m)
    {
        lock (_lock)
            return new JsonObject
            {
                ["id"] = "mqtt",
                ["enabled"] = m.Enabled,
                ["status"] = _plugins["mqtt"].Status,
                ["lastError"] = _plugins["mqtt"].Error,
                ["config"] = new JsonObject
                {
                    ["host"] = m.Host, ["port"] = m.Port, ["useTls"] = m.UseTls, ["username"] = m.Username,
                    ["password"] = m.Password, ["topicPrefix"] = m.TopicPrefix, ["qos"] = m.Qos,
                },
                ["rules"] = new JsonArray(),
            };
    }

    public static MqttSettings MqttFrom(JsonObject p)
    {
        var c = p["config"]!;
        return new MqttSettings(
            (bool?)p["enabled"] ?? false,
            ((string?)c["host"] ?? "").Trim(),
            (int?)c["port"] ?? 0,
            (bool?)c["useTls"] ?? false,
            ((string?)c["username"] ?? "").Trim(),
            (string?)c["password"] ?? "",
            ((string?)c["topicPrefix"] ?? "").Trim(),
            (int?)c["qos"] ?? 1);
    }

    JsonObject Obs(ObsSettings obs)
    {
        lock (_lock)
            return new JsonObject
            {
                ["id"] = "obs",
                ["enabled"] = obs.Enabled,
                ["status"] = _plugins["obs"].Status,
                ["lastError"] = _plugins["obs"].Error,
                ["config"] = new JsonObject { ["host"] = obs.Host, ["port"] = obs.Port, ["password"] = obs.Password, ["clipSeconds"] = obs.ClipSeconds, ["reelFolder"] = obs.ReelFolder,
                    ["killThreshold"] = obs.KillThreshold, ["killThresholdRedsec"] = obs.KillThresholdRedsec, ["killThresholdMultiplayer"] = obs.KillThresholdMultiplayer, ["victorySeconds"] = obs.VictorySeconds,
                    ["victorySecondsRedsec"] = obs.VictorySecondsRedsec, ["victorySecondsMultiplayer"] = obs.VictorySecondsMultiplayer,
                    ["recording"] = JsonSerializer.SerializeToNode(obs.Recording, ObsJson), ["replays"] = JsonSerializer.SerializeToNode(obs.Replays, ObsJson),
                    ["highlight"] = JsonSerializer.SerializeToNode(obs.Highlight, ObsJson), ["outcomes"] = JsonSerializer.SerializeToNode(obs.Outcomes, ObsJson),
                    ["modeOutcomes"] = JsonSerializer.SerializeToNode(new[] { "redsec", "multiplayer" }
                        .SelectMany(game => ObsSettings.ConditionsFor(game).Select(condition => obs.ModeOutcome(game, condition))), ObsJson),
                    ["replayTriggers"] = JsonSerializer.SerializeToNode(obs.ReplayTriggers, ObsJson), ["deleteReplaysAfterExport"] = obs.DeleteReplaysAfterExport,
                    ["deletePermanently"] = obs.DeletePermanently,
                    ["deleteReplaysAfterExportRedsec"] = obs.CleansUpExport("redsec"),
                    ["deleteReplaysAfterExportMultiplayer"] = obs.CleansUpExport("multiplayer"),
                    ["ruleOrder"] = JsonSerializer.SerializeToNode(obs.RuleOrder, ObsJson),
                    // Legacy controls still edit these values in the settings window.
                    ["highlightReel"] = obs.HighlightReel, ["deleteReplays"] = obs.DeleteReplays, ["recordMatches"] = obs.RecordMatches, ["recordGames"] = obs.RecordGames,
                    ["victory"] = Outcome(obs.Victory), ["kills"] = Outcome(obs.Kills), ["otherwise"] = Outcome(obs.Otherwise) },
                ["rules"] = JsonSerializer.SerializeToNode(obs.ActionRules, ObsJson),
                // The existing rules editor displays triggers in the same list as actions.
                ["legacyRules"] = JsonSerializer.SerializeToNode(obs.Rules, ObsJson),
            };
    }

    static readonly JsonSerializerOptions ObsJson = new(JsonSerializerDefaults.Web);

    static readonly string[] ObsKeys = ["recording", "replays", "highlight", "outcomes", "replayTriggers", "deleteReplaysAfterExport", "ruleOrder"];

    public static ObsSettings ObsFrom(JsonObject p) => ObsFrom(p, new ObsSettings());

    /// <summary>Reads either schema or a dual-schema snapshot edited against <paramref name="current"/>.
    /// With <paramref name="current"/>, the payload is a patch: a key it does not have keeps its value in <paramref name="current"/>, on every level.
    /// <c>recording</c>/<c>replays</c>/<c>highlight</c> are merged key by key; <c>outcomes</c> are merged by <c>condition</c> (an outcome the
    /// payload does not name stays), and in each outcome every medium's <c>action</c> and <c>folder</c> separately (a new action keeps the folder).
    /// A new-schema key the payload leaves out while it sends its legacy counterpart (e.g. <c>recordMatches</c> for <c>recording</c>) is read
    /// from the legacy key, as before.</summary>
    public static ObsSettings ObsFrom(JsonObject p, ObsSettings current)
    {
        var c = p["config"] as JsonObject ?? [];
        var saved = JsonSerializer.SerializeToNode(current, ObsJson)!.AsObject();
        bool Has(string key) => c.ContainsKey(key);
        var obs = new JsonObject
        {
            ["enabled"] = p.ContainsKey("enabled") ? (bool?)p["enabled"] ?? false : current.Enabled,
            ["host"] = Has("host") ? ((string?)c["host"] ?? "").Trim() : current.Host,
            ["port"] = Has("port") ? (int?)c["port"] ?? 0 : current.Port,
            ["password"] = Has("password") ? (string?)c["password"] ?? "" : current.Password,
            ["clipSeconds"] = Has("clipSeconds") ? (double?)c["clipSeconds"] ?? 10 : current.ClipSeconds,
            ["reelFolder"] = Has("reelFolder") ? ((string?)c["reelFolder"] ?? "").Trim() : current.ReelFolder,
            ["killThreshold"] = Has("killThreshold") ? (int?)c["killThreshold"] ?? 5 : current.KillThreshold,
            ["victorySeconds"] = Has("victorySeconds") ? (int?)c["victorySeconds"] ?? 15 : current.VictorySeconds,
            // Without "rules", the saved rules stay: in the legacy form (with the replay triggers as save_replay rules), next to
            // replayTriggers and ruleOrder below, so they read as unchanged.
            ["rules"] = p["rules"] is JsonArray rules
                ? JsonSerializer.SerializeToNode(rules.Select(r => new ObsRule(
                    (string?)r!["id"] ?? Guid.NewGuid().ToString("N"), (string?)r["event"] ?? "", (string?)r["action"] ?? "",
                    ((string?)r["param"] ?? "").Trim(), (string?)r["text"] ?? "", (double?)r["delaySeconds"] ?? 0, (double?)r["durationSeconds"] ?? 0)).ToList(), ObsJson)
                : JsonSerializer.SerializeToNode(current.Rules, ObsJson),
        };
        // The per-game kill thresholds: a key the payload does not have keeps its saved value, and an unset one (a config of before,
        // which only has "killThreshold") stays unset, so the fallback to "killThreshold" keeps working.
        if (Has("killThresholdRedsec")) obs["killThresholdRedsec"] = (int?)c["killThresholdRedsec"] ?? current.KillThresholdRedsec;
        else if (current.KillThresholdRedsecSet) obs["killThresholdRedsec"] = current.KillThresholdRedsec;
        if (Has("killThresholdMultiplayer")) obs["killThresholdMultiplayer"] = (int?)c["killThresholdMultiplayer"] ?? current.KillThresholdMultiplayer;
        else if (current.KillThresholdMultiplayerSet) obs["killThresholdMultiplayer"] = current.KillThresholdMultiplayer;
        if (Has("victorySecondsRedsec") && (bool?)p["editLegacyObs"] != true)
            obs["victorySecondsRedsec"] = (int?)c["victorySecondsRedsec"] ?? current.VictorySecondsRedsec;
        else if (current.VictorySecondsRedsecSet) obs["victorySecondsRedsec"] = current.VictorySecondsRedsec;
        if (Has("victorySecondsMultiplayer") && (bool?)p["editLegacyObs"] != true)
            obs["victorySecondsMultiplayer"] = (int?)c["victorySecondsMultiplayer"] ?? current.VictorySecondsMultiplayer;
        else if (current.VictorySecondsMultiplayerSet) obs["victorySecondsMultiplayer"] = current.VictorySecondsMultiplayer;
        foreach (var key in ObsKeys.Concat(ObsMigration.LegacyKeys))
            if (c[key] is { } value)
                obs[key] = (key, saved[key], value) switch
                {
                    ("recording" or "replays" or "highlight", JsonObject savedMedia, JsonObject media) => MergeObject(savedMedia, media),
                    ("outcomes", JsonArray savedOutcomes, JsonArray outcomes) => MergeOutcomes(savedOutcomes, outcomes),
                    _ => value.DeepClone(),
                };
        // A rules list from the legacy editor includes the replay triggers.
        var editLegacy = (bool?)p["editLegacyObs"] == true;
        if (!editLegacy && !Has("outcomes") && c["modeOutcomes"] is JsonArray modePatch)
        {
            var stored = current.ModeOutcomes.ToList();
            foreach (var row in modePatch.OfType<JsonObject>())
            {
                var game = (string?)row["game"];
                var condition = (string?)row["condition"];
                if (game is not ("redsec" or "multiplayer") || condition is null || !ObsSettings.ConditionsFor(game).Contains(condition))
                    throw new InvalidDataException("An OBS mode outcome has an invalid game or condition.");
                if (!stored.Any(o => o.Game == game && o.Condition == condition))
                    stored.Add(current.ModeOutcome(game, condition));
            }
            obs["modeOutcomes"] = MergeOutcomes(JsonSerializer.SerializeToNode(stored, ObsJson)!.AsArray(), modePatch, byMode: true);
        }
        else obs["modeOutcomes"] = saved["modeOutcomes"]?.DeepClone();
        // One global switch for every deletion of the plugin. The legacy editor shows a settings window of before, which does not
        // know the key, so its snapshot must not overwrite what is saved.
        obs["deletePermanently"] = Has("deletePermanently") && (bool?)p["editLegacyObs"] != true
            ? (bool?)c["deletePermanently"] ?? false
            : current.DeletePermanently;
        foreach (var key in new[] { "deleteReplaysAfterExportRedsec", "deleteReplaysAfterExportMultiplayer" })
            obs[key] = (editLegacy || Has("outcomes") ? saved[key] : c[key] ?? saved[key])?.DeepClone();
        var legacyRules = p["rules"] is JsonArray sent && (editLegacy || ObsMigration.HasReplayRules(sent)
            || !Has("replayTriggers") && ObsMigration.LegacyKeys.Any(Has));
        foreach (var key in ObsKeys.Where(k => !obs.ContainsKey(k)))
        {
            var readFromLegacy = key is "replayTriggers" or "ruleOrder" && legacyRules;
            if (!readFromLegacy && saved[key] is { } value) obs[key] = value.DeepClone();
        }
        JsonObject? shownOutcomes = null;
        if (editLegacy)
        {
            // The web controls retain their original snapshot while applying successive legacy edits.
            foreach (var key in ObsKeys)
                if (saved[key] is { } value) obs[key] = value.DeepClone();
                else obs.Remove(key);
            // legacyBase: the plugin as the window showed it before this edit. That snapshot can be older than the saved settings
            // (the window keeps its own copy), so only what differs from it is an edit; everything else keeps the saved value.
            if (p["legacyBase"] is JsonObject legacyBase && legacyBase["config"] is JsonObject baseConfig)
            {
                shownOutcomes = [];
                foreach (var key in ObsMigration.LegacyKeys.Where(k => obs.ContainsKey(k)))
                {
                    if (!JsonNode.DeepEquals(obs[key], baseConfig[key]))
                    {
                        if (key is "victory" or "kills" or "otherwise" && baseConfig[key] is { } shown) shownOutcomes[key] = shown.DeepClone();
                        continue;
                    }
                    obs[key] = key switch
                    {
                        "recordMatches" => current.RecordMatches,
                        "recordGames" => current.RecordGames,
                        "highlightReel" => current.HighlightReel,
                        "deleteReplays" => current.DeleteReplays,
                        _ => JsonSerializer.SerializeToNode(current.LegacyOutcome(key), ObsJson),
                    };
                }
                if (JsonNode.DeepEquals(p["rules"], legacyBase["rules"]))
                    obs["rules"] = JsonSerializer.SerializeToNode(current.Rules, ObsJson);
            }
        }
        return ObsMigration.Read(obs, current, shownOutcomes, editLegacy);
    }

    /// <summary><paramref name="saved"/> with every key of <paramref name="patch"/> in place of its own.</summary>
    static JsonObject MergeObject(JsonObject saved, JsonObject patch)
    {
        var merged = saved.DeepClone().AsObject();
        foreach (var (key, value) in patch) merged[key] = value?.DeepClone();
        return merged;
    }

    /// <summary>The saved outcomes with the sent ones merged in by condition (new conditions are added): scalars key by key, each medium's
    /// action and folder separately. A new action without its own <c>inheritExportCleanup</c> does not inherit the export cleanup.</summary>
    static JsonArray MergeOutcomes(JsonArray saved, JsonArray patch, bool byMode = false)
    {
        static string? Condition(JsonNode? o) => o is JsonObject obj && obj["condition"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        (string? Condition, string? Game) Key(JsonNode? o) => (Condition(o), byMode && o is JsonObject obj ? (string?)obj["game"] : null);
        if (patch.Select(Key).Where(key => key.Condition is not null).GroupBy(key => key).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidDataException($"there is more than one OBS outcome '{twice.Key.Condition}'.");
        var merged = new JsonArray([.. saved.Select(o => o?.DeepClone())]);
        var withoutPriority = new List<(JsonObject Outcome, string Condition)>();
        foreach (var outcome in patch)
        {
            if (outcome is not JsonObject sent || Condition(sent) is not { } condition
                || merged.FirstOrDefault(o => Key(o) == Key(sent)) is not JsonObject target)
            {
                var added = outcome?.DeepClone();
                // A medium patch for an outcome not saved yet (e.g. victory) has no priority: it gets a free one.
                if (added is JsonObject addedOutcome && Condition(addedOutcome) is { } addedCondition && !addedOutcome.ContainsKey("priority"))
                    withoutPriority.Add((addedOutcome, addedCondition));
                merged.Add(added);
                continue;
            }
            foreach (var (key, value) in sent)
            {
                if (key is "recording" or "replays" or "highlight" && target[key] is JsonObject savedMedia && value is JsonObject media)
                {
                    var medium = MergeObject(savedMedia, media);
                    if (media.ContainsKey("action") && !media.ContainsKey("inheritExportCleanup")) medium.Remove("inheritExportCleanup");
                    target[key] = medium;
                }
                else target[key] = value?.DeepClone();
            }
        }
        // Reserve explicitly supplied priorities across the entire patch before assigning any defaults.
        foreach (var (outcome, condition) in withoutPriority)
            outcome["priority"] = FreePriority(merged, condition);
        return merged;
    }

    /// <summary>A priority no outcome of <paramref name="outcomes"/> has, for a new outcome of <paramref name="condition"/>: its default
    /// priority if free, else the highest free one below <c>otherwise</c> and <c>no_end</c> (so it is checked before them), else one after all.</summary>
    static int FreePriority(JsonArray outcomes, string condition)
    {
        var used = outcomes.OfType<JsonObject>()
            .Select(o => o["priority"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : (int?)null).OfType<int>().ToHashSet();
        var limit = condition is "otherwise" or "no_end" ? (long)int.MaxValue + 1
            : outcomes.OfType<JsonObject>().Where(o => ConditionIsFallback(o))
                .Select(o => o["priority"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : (long)int.MaxValue + 1)
                .DefaultIfEmpty((long)int.MaxValue + 1).Min();
        var preferred = ObsOutcomeRule.DefaultPriority(condition);
        if (preferred > 0 && preferred < limit && !used.Contains(preferred)) return preferred;
        if (limit <= int.MaxValue)
            for (var n = limit - 1; n >= int.MinValue; n--)
                if (!used.Contains((int)n)) return (int)n;
        var afterLast = used.Count == 0 ? 1 : (long)used.Max() + 1;
        if (afterLast <= int.MaxValue) return (int)afterLast;
        return Enumerable.Range(1, used.Count + 1).First(n => !used.Contains(n));

        static bool ConditionIsFallback(JsonObject o) =>
            o["condition"] is JsonValue v && v.TryGetValue<string>(out var c) && c is "otherwise" or "no_end";
    }

    static JsonObject Outcome(ObsOutcome o) => new()
    {
        ["handler"] = o.Handler, ["fileAction"] = o.FileAction, ["folder"] = o.Folder, ["shortcut"] = o.Shortcut,
        ["deleteRecording"] = o.DeleteRecording, ["deleteReplays"] = o.DeleteReplays, ["deleteHighlight"] = o.DeleteHighlight,
    };

    JsonObject OverlayPlugin(OverlaySettings o)
    {
        lock (_lock)
            return new JsonObject
            {
                ["id"] = "overlay",
                ["enabled"] = o.Enabled,
                ["status"] = o.Enabled ? _plugins["overlay"].Status : "disconnected",
                ["lastError"] = _plugins["overlay"].Error,
                ["config"] = new JsonObject { ["port"] = o.Port, ["url"] = OverlayServer.Url(o.Port) },
            };
    }

    public static OverlaySettings OverlayFrom(JsonObject p) => new((bool?)p["enabled"] ?? false, (int?)p["config"]!["port"] ?? 0);

    JsonObject MatchNotePlugin(MatchNoteSettings n) => new()
    {
        ["id"] = "matchnote",
        ["enabled"] = n.Enabled,
        ["status"] = n.Enabled ? "ready" : "disconnected",
        ["lastError"] = null,
        ["config"] = new JsonObject { ["monitor"] = n.Monitor, ["width"] = n.Width, ["fontSize"] = n.FontSize, ["opacity"] = n.Opacity },
        ["monitors"] = new JsonArray([.. Monitors().Select((m, i) => (JsonNode)new JsonObject
            { ["id"] = m.Id, ["number"] = i + 1, ["width"] = m.Bounds.Width, ["height"] = m.Bounds.Height, ["primary"] = m.Primary })]),
    };

    /// <summary>The Match Note from the window; the position is set only by the preview, so it is kept from <paramref name="current"/>.</summary>
    public static MatchNoteSettings MatchNoteFrom(JsonObject p, MatchNoteSettings current)
    {
        var c = p["config"]!;
        return new((bool?)p["enabled"] ?? false, (string?)c["monitor"], current.X, current.Y,
            (int?)c["width"] ?? 280, (int?)c["fontSize"] ?? 14, (double?)c["opacity"] ?? 0.9);
    }

    /// <summary>The stream overlay (re)started: null when it listens.</summary>
    public void OverlayResult(Exception? error) => PluginResult("overlay", error);

    // ---------- JSON shapes ----------

    JsonObject State()
    {
        lock (_lock) return new JsonObject { ["appState"] = AppState(), ["match"] = _match?.DeepClone(), ["since"] = _since, ["capture"] = _game ? _capture?.DeepClone() : null };
    }

    string AppState() => _match is not null ? "match" : _game ? "game" : "off";

    JsonArray Problems()
    {
        lock (_lock) return new JsonArray([.. _problems.Order().Select(p => JsonValue.Create(p))]);
    }

    JsonArray Sinks() => Sinks(_config());

    JsonArray Sinks(Config config)
    {
        lock (_lock)
            return new JsonArray([..
                config.Webhooks.Select(u => Sink("webhook", u.ToString())).Concat(config.Scripts.Select(s => Sink("script", s)))]);

        JsonObject Sink(string kind, string target)
        {
            var health = _health.GetValueOrDefault(kind + ":" + target);
            return new JsonObject
            {
                ["id"] = kind + ":" + target,
                ["kind"] = kind,
                ["target"] = target,
                ["lastSuccessAt"] = health?.LastSuccessAt,
                ["lastFailureAt"] = health?.LastFailureAt,
                ["lastError"] = health?.Code is null ? null : new JsonObject { ["code"] = health.Code, ["message"] = health.Message },
            };
        }
    }

    static JsonObject Settings(Config config) => new()
    {
        ["gameLanguage"] = config.GameLanguage,
        ["uiLanguage"] = config.UiLanguage,
        ["theme"] = config.Theme,
        ["killMarkerColor"] = config.KillMarkerColor.ToUpperInvariant(),
        ["checksPerSecond"] = config.ChecksPerSecond,
        ["captureSource"] = config.CaptureSource,
        ["autoSwitchToObsCamera"] = config.AutoSwitchToObsCamera,
        ["matchEndWithoutHudSeconds"] = config.HudLostAfterSeconds,
        ["diagnosticMode"] = config.Diagnostics,
        ["notifyOnProblems"] = config.NotifyOnProblems,
        ["liveMonitor"] = config.LiveMonitor,
        ["active"] = config.Active,
        ["toggleHotkey"] = config.ToggleHotkey,
        ["checkForUpdates"] = config.CheckForUpdates,
        ["autoInstallUpdates"] = config.AutoInstallUpdates,
        ["matchNames"] = new JsonArray([.. config.MatchNames.Select(n => (JsonNode)n)]),
    };

    public static Config SettingsFrom(Config config, JsonObject s) => config with
    {
        GameLanguage = (string?)s["gameLanguage"] ?? config.GameLanguage,
        UiLanguage = (string?)s["uiLanguage"] ?? config.UiLanguage,
        Theme = (string?)s["theme"] ?? config.Theme,
        KillMarkerColor = (string?)s["killMarkerColor"] ?? config.KillMarkerColor,
        ChecksPerSecond = (double?)s["checksPerSecond"] ?? config.ChecksPerSecond,
        CaptureSource = (string?)s["captureSource"] ?? config.CaptureSource,
        AutoSwitchToObsCamera = (bool?)s["autoSwitchToObsCamera"] ?? config.AutoSwitchToObsCamera,
        HudLostAfterSeconds = (double?)s["matchEndWithoutHudSeconds"] ?? config.HudLostAfterSeconds,
        Diagnostics = (bool?)s["diagnosticMode"] ?? config.Diagnostics,
        NotifyOnProblems = (bool?)s["notifyOnProblems"] ?? config.NotifyOnProblems,
        LiveMonitor = (bool?)s["liveMonitor"] ?? config.LiveMonitor,
        Active = (bool?)s["active"] ?? config.Active,
        ToggleHotkey = ((string?)s["toggleHotkey"] ?? config.ToggleHotkey).Trim(),
        CheckForUpdates = (bool?)s["checkForUpdates"] ?? config.CheckForUpdates,
        AutoInstallUpdates = (bool?)s["autoInstallUpdates"] ?? config.AutoInstallUpdates,
        MatchNames = s["matchNames"] is JsonArray names ? [.. names.Select(n => ((string?)n ?? "").Trim()).Where(n => n != "").Distinct()] : config.MatchNames,
    };

    /// <summary>The config with the window's list of Event Sinks. A malformed webhook URL makes the config invalid.</summary>
    public static Config SinksFrom(Config config, JsonArray sinks)
    {
        var list = sinks.Select(s => ((string?)s!["kind"], ((string?)s["target"] ?? "").Trim())).ToList();
        return config with
        {
            Webhooks = [.. list.Where(s => s.Item1 == "webhook").Select(s => Uri.TryCreate(s.Item2, UriKind.Absolute, out var u) ? u
                : throw new InvalidDataException($"Webhook {s.Item2} is not an absolute URL."))],
            Scripts = [.. list.Where(s => s.Item1 == "script").Select(s => s.Item2)],
        };
    }

    static string ErrorCode(Exception e) => e switch
    {
        TimeoutException => "script_timeout",
        TaskCanceledException => "timeout",
        HttpRequestException => "http",
        _ => "error",
    };

    // ---------- Diagnostics ----------

    IEnumerable<string> DiagnosticFiles() =>
        Directory.Exists(_diagnosticsFolder) ? Directory.EnumerateFiles(_diagnosticsFolder, "*.jpg") : [];

    /// <summary>Snapshots from <see cref="DiagnosticSnapshots"/>, newest first. File names start with the local time of the case.</summary>
    public JsonArray Diagnostics() => new([.. DiagnosticFiles().Select(Path.GetFileName).OrderDescending().Select(name =>
    {
        var at = DateTime.TryParseExact(name![..Math.Min(23, name.Length)], "yyyy-MM-dd_HH-mm-ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t)
            ? new DateTimeOffset(t) : (DateTimeOffset)File.GetLastWriteTime(Path.Combine(_diagnosticsFolder, name));
        return (JsonNode)new JsonObject
        {
            ["id"] = name,
            ["capturedAt"] = at,
            ["kind"] = name.Contains("kill_badge_without_kill_marker") ? "skull_without_marker" : "marker_without_skull",
            ["imageUrl"] = $"https://{ImageHost}/diagnostics/{Uri.EscapeDataString(name)}",
        };
    })]);

    /// <summary>Kill pictures, oldest first.</summary>
    public JsonArray Highlights() => new([..
        (Directory.Exists(_killsFolder) ? Directory.EnumerateFiles(_killsFolder, "*.jpg") : [])
            .Select(Path.GetFileName).Order().Select(name => Highlight(name!)).OfType<JsonNode>()]);

    static JsonObject? Highlight(string name) => KillPictures.Parse(name) is { } p
        ? new JsonObject
        {
            ["matchId"] = p.MatchId,
            ["sequence"] = p.Sequence,
            ["capturedAt"] = p.At,
            ["imageUrl"] = $"https://{ImageHost}/kills/{Uri.EscapeDataString(name)}",
        }
        : null;

    static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    void Send(string type, JsonNode? payload) => Post?.Invoke(type, payload);
}
