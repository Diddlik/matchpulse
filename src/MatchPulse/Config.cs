using System.Text.Json;
using System.Text.RegularExpressions;

namespace MatchPulse;

/// <summary>
/// Local config file, for example
/// <c>{ "webhooks": ["http://localhost:8080/bf6"], "scripts": ["pwsh -File C:\obs.ps1"], "gameLanguage": "de", "uiLanguage": "en", "checksPerSecond": 10, "hudLostAfterSeconds": 120, "killMarkerColor": "#FF0000" }</c>.
/// <c>killMarkerColor</c> is the Kill Marker colour set in the game settings, as <c>#RRGGBB</c>.
/// <c>"liveMonitor": true</c> saves a full-screen picture of each kill (see <see cref="KillPictures"/>).
/// <c>"diagnostics": true</c> saves a snapshot of every unconfirmed Kill case (see <see cref="DiagnosticSnapshots"/>).
/// <c>captureSource</c>: <c>windows</c> (default) or <c>obsVirtualCamera</c>, see <see cref="CaptureSources"/>.
/// <c>matchNames</c>: the Match Names (modes and maps) known so far; a name read is replaced by a known one nearly the same (see <see cref="MatchNames"/>).
/// Each script is a command line run through <c>cmd.exe /s /c "command"</c> once per Game Event.
/// </summary>
public sealed record Config(
    IReadOnlyList<Uri> Webhooks,
    double ChecksPerSecond = 10,
    IReadOnlyList<string>? Scripts = null,
    string GameLanguage = "de",
    string UiLanguage = "en",
    double HudLostAfterSeconds = 120,
    string KillMarkerColor = "#FF0000",
    bool Diagnostics = false,
    string Theme = "system",
    bool NotifyOnProblems = true,
    bool LiveMonitor = false,
    ObsSettings? Obs = null,
    bool CheckForUpdates = true,
    bool AutoInstallUpdates = false,
    MqttSettings? Mqtt = null,
    HomeAssistantSettings? HomeAssistant = null,
    WledSettings? Wled = null,
    SoundSettings? Sound = null,
    OverlaySettings? Overlay = null,
    bool Active = true,
    string ToggleHotkey = "Ctrl+Alt+M",
    IReadOnlyList<string>? MatchNames = null,
    string CaptureSource = "windows",
    HueSettings? Hue = null,
    MatchNoteSettings? MatchNote = null)
{
    public static readonly string DefaultPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MatchPulse", "config.json");

    public static readonly string[] Languages = ["de", "en"];
    public static readonly string[] Themes = ["system", "light", "dark"];

    /// <summary>Where the live picture comes from: Windows screen capture or the OBS Virtual Camera.
    /// <c>gameCapture</c> (own game capture without OBS Studio) is not available yet.</summary>
    public static readonly string[] CaptureSources = ["windows", "obsVirtualCamera"];

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public IReadOnlyList<string> Scripts { get; init; } = Scripts ?? [];

    public IReadOnlyList<string> MatchNames { get; init; } = MatchNames ?? [];

    public ObsSettings Obs { get; init; } = Obs ?? new ObsSettings();

    public MqttSettings Mqtt { get; init; } = Mqtt ?? new MqttSettings();

    public HomeAssistantSettings HomeAssistant { get; init; } = HomeAssistant ?? new HomeAssistantSettings();

    public WledSettings Wled { get; init; } = Wled ?? new WledSettings();

    public HueSettings Hue { get; init; } = Hue ?? new HueSettings();

    public SoundSettings Sound { get; init; } = Sound ?? new SoundSettings();

    public OverlaySettings Overlay { get; init; } = Overlay ?? new OverlaySettings();

    public MatchNoteSettings MatchNote { get; init; } = MatchNote ?? new MatchNoteSettings();

    public static Config LoadOrDefault(string path) => File.Exists(path) ? Load(path) : new Config([]);

    public static Config Load(string path)
    {
        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException($"{path} is empty.");
        config.Validate(path);
        return config;
    }

    public void Save(string path)
    {
        Validate(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    void Validate(string path)
    {
        if (Webhooks is null) throw new InvalidDataException($"{path}: \"webhooks\" is missing.");
        foreach (var url in Webhooks)
            if (url is null || !url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
                throw new InvalidDataException($"{path}: webhook {url?.ToString() ?? "null"} is not an absolute http(s) URL.");
        if (ChecksPerSecond is < 5 or > 10)
            throw new InvalidDataException($"{path}: \"checksPerSecond\" must be between 5 and 10.");
        if (Scripts.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException($"{path}: a script is empty.");
        if (MatchNames.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException($"{path}: a Match Name is empty.");
        if (HudLostAfterSeconds <= 0) throw new InvalidDataException($"{path}: \"hudLostAfterSeconds\" must be positive.");
        if (!Languages.Contains(GameLanguage)) throw new InvalidDataException($"{path}: \"gameLanguage\" must be de or en.");
        if (!Themes.Contains(Theme)) throw new InvalidDataException($"{path}: \"theme\" must be system, light or dark.");
        if (!CaptureSources.Contains(CaptureSource))
            throw new InvalidDataException($"{path}: \"captureSource\" must be one of {string.Join(", ", CaptureSources)}.");
        if (!Languages.Contains(UiLanguage)) throw new InvalidDataException($"{path}: \"uiLanguage\" must be de or en.");
        if (Obs.Port is < 1 or > 65535) throw new InvalidDataException($"{path}: OBS port must be between 1 and 65535.");
        if (Obs.Rules.Any(r => r is null || !ObsSettings.Events.Contains(r.Event) || !ObsSettings.Actions.Contains(r.Action)))
            throw new InvalidDataException($"{path}: an OBS rule has an unknown event or action.");
        if (Obs.Rules.Any(r => r.DelaySeconds is < 0 or > 60 || r.DurationSeconds is < 0 or > 60))
            throw new InvalidDataException($"{path}: OBS rule delays and durations must be between 0 and 60 seconds.");
        if (Obs.ClipSeconds is < 3 or > 60) throw new InvalidDataException($"{path}: the highlight clip length must be between 3 and 60 seconds.");
        if (!ObsSettings.Games.Contains(Obs.RecordGames)) throw new InvalidDataException($"{path}: the OBS Match Recording games must be redsec, multiplayer or both.");
        if (Obs.KillThreshold is < 1 or > 99) throw new InvalidDataException($"{path}: the OBS Kills Outcome needs 1 to 99 Kills.");
        if (Obs.VictorySeconds is < 0 or > 120) throw new InvalidDataException($"{path}: the OBS recording can go on for 0 to 120 seconds after a Victory.");
        if (new[] { Obs.Victory, Obs.Kills, Obs.Otherwise }.Any(o => !ObsOutcome.Handlers.Contains(o.Handler) || !ObsOutcome.FileActions.Contains(o.FileAction)
                || o.Folder is null || o.Shortcut is null || o.Shortcut != "" && Hotkey.Parse(o.Shortcut) is null))
            throw new InvalidDataException($"{path}: an OBS Outcome has an unknown handler or file action, no folder or a shortcut not like Ctrl+Alt+F9.");
        if (Overlay.Port is < 1 or > 65535) throw new InvalidDataException($"{path}: the overlay port must be between 1 and 65535.");
        if (Mqtt.Port is < 1 or > 65535) throw new InvalidDataException($"{path}: MQTT port must be between 1 and 65535.");
        if (Mqtt.Qos is < 0 or > 2) throw new InvalidDataException($"{path}: MQTT QoS must be 0, 1 or 2.");
        if (string.IsNullOrWhiteSpace(Mqtt.TopicPrefix) || Mqtt.TopicPrefix.IndexOfAny(['#', '+']) >= 0 || Mqtt.TopicPrefix.EndsWith('/'))
            throw new InvalidDataException($"{path}: the MQTT topic prefix must not be empty, contain # or +, or end with /.");
        if (string.IsNullOrWhiteSpace(HomeAssistant.DiscoveryPrefix) || HomeAssistant.DiscoveryPrefix.IndexOfAny(['#', '+']) >= 0 || HomeAssistant.DiscoveryPrefix.EndsWith('/'))
            throw new InvalidDataException($"{path}: the Home Assistant discovery prefix must not be empty, contain # or +, or end with /.");
        if (Wled.Devices.Any(d => d is null || string.IsNullOrWhiteSpace(d.Id)) || Wled.Devices.DistinctBy(d => d.Id).Count() != Wled.Devices.Count)
            throw new InvalidDataException($"{path}: each WLED device needs its own id.");
        if (Wled.Devices.SelectMany(d => d.Rules).Any(r => r is null || !ObsSettings.Events.Contains(r.Event) || !WledSettings.Actions.Contains(r.Action) || !WledSettings.Effects.Contains(r.Effect)
                || !Regex.IsMatch(r.Color ?? "", "^#[0-9A-Fa-f]{6}$") || r.DurationSeconds is < 0.1 or > 30 || r.Preset is < 1 or > 250))
            throw new InvalidDataException($"{path}: a WLED rule has an unknown event, action or effect, a colour not like #FF0000, a flash outside 0.1-30 s or a preset outside 1-250.");
        if (Hue.Bridges.Any(b => b is null || string.IsNullOrWhiteSpace(b.Id) || b.AppKey is null) || Hue.Bridges.DistinctBy(b => b.Id).Count() != Hue.Bridges.Count)
            throw new InvalidDataException($"{path}: each Hue Bridge needs its own id.");
        if (Hue.Bridges.SelectMany(b => b.Rules).Any(r => r is null || !ObsSettings.Events.Contains(r.Event) || !HueSettings.Actions.Contains(r.Action) || !HueSettings.Effects.Contains(r.Effect)
                || !Regex.IsMatch(r.Color ?? "", "^#[0-9A-Fa-f]{6}$") || r.DurationSeconds is < 0.1 or > 30 || string.IsNullOrWhiteSpace(r.Group) || r.Scene is null))
            throw new InvalidDataException($"{path}: a Hue rule has an unknown event, action or effect, no room, a colour not like #FF0000 or a flash outside 0.1-30 s.");
        if (Sound.Rules.Any(r => r is null || !ObsSettings.Events.Contains(r.Event) || string.IsNullOrWhiteSpace(r.Sound) || r.Volume is < 0 or > 100))
            throw new InvalidDataException($"{path}: a sound rule has an unknown event, no sound or a volume outside 0-100.");
        if (ToggleHotkey is null || ToggleHotkey != "" && Hotkey.Parse(ToggleHotkey) is null)
            throw new InvalidDataException($"{path}: \"toggleHotkey\" must be like Ctrl+Alt+M (or empty for none).");
        if (KillMarkerColor is null || !Regex.IsMatch(KillMarkerColor, "^#[0-9A-Fa-f]{6}$"))
            throw new InvalidDataException($"{path}: \"killMarkerColor\" must be a colour like #FF0000.");
    }
}

/// <summary>OBS plugin: OBS WebSocket (v5) connection and the rules "when Game Event, do action".
/// The password is stored as typed, like OBS stores it in its own settings.
/// <see cref="HighlightReel"/>: after each Match, join the last <see cref="ClipSeconds"/> of every replay saved in it into one video (needs ffmpeg),
/// written to <see cref="ReelFolder"/>: a folder under the replay folder (or an absolute path), filled like a rule's text, "" for the replay folder.
/// <see cref="DeleteReplays"/>: after the video is built, its replays go to the Recycle Bin.
/// <see cref="RecordMatches"/>: a Match Recording of every Match in <see cref="RecordGames"/> (<c>redsec</c>, <c>multiplayer</c> or <c>both</c>);
/// at its end the first Outcome that fits runs: <see cref="Victory"/> (REDSEC), <see cref="Kills"/> (at least <see cref="KillThreshold"/>),
/// <see cref="Otherwise"/>.
/// <see cref="VictorySeconds"/>: how long a Victory keeps recording after the end of its Match, before its Outcome runs.</summary>
public sealed record ObsSettings(bool Enabled = false, string Host = "localhost", int Port = 4455, string Password = "", IReadOnlyList<ObsRule>? Rules = null,
    bool HighlightReel = false, double ClipSeconds = 10, string ReelFolder = "", bool DeleteReplays = false,
    bool RecordMatches = false, string RecordGames = "both", int KillThreshold = 5,
    ObsOutcome? Victory = null, ObsOutcome? Kills = null, ObsOutcome? Otherwise = null, int VictorySeconds = 15)
{
    public static readonly string[] Games = ["redsec", "multiplayer", "both"];

    public ObsOutcome Victory { get; init; } = Victory ?? new();
    public ObsOutcome Kills { get; init; } = Kills ?? new();
    public ObsOutcome Otherwise { get; init; } = Otherwise ?? new();

    /// <summary>The Outcome of the Match that <paramref name="ended"/> (a <c>match_ended</c>): the first that fits of
    /// <c>victory</c> (a won REDSEC Match, any Kills), <c>kills</c> (at least <see cref="KillThreshold"/>) and <c>otherwise</c>.</summary>
    public (string Name, ObsOutcome Outcome) OutcomeOf(GameEvent ended) =>
        Matches("redsec_victory", ended) ? ("victory", Victory)
        : int.TryParse(ended.Data.GetValueOrDefault("kills"), out var kills) && kills >= KillThreshold ? ("kills", Kills)
        : ("otherwise", Otherwise);

    /// <summary>Game Event types a rule can react to, plus <c>redsec_victory</c>: a <c>match_ended</c> of a won REDSEC Match.</summary>
    public static readonly string[] Events = ["match_started", "kill", "knockdown", "death", "match_ended", "redsec_victory"];

    /// <summary>Whether a rule for <paramref name="ruleEvent"/> runs for <paramref name="e"/>.</summary>
    public static bool Matches(string ruleEvent, GameEvent e) => ruleEvent == e.Type
        || ruleEvent == "redsec_victory" && e.Type == "match_ended" && e.Data.GetValueOrDefault("result") == "victory" && e.Data.GetValueOrDefault("game") == "redsec";
    public static readonly string[] Actions =
    [
        "start_recording", "stop_recording", "pause_recording", "resume_recording", "split_recording", "record_chapter",
        "start_replay_buffer", "stop_replay_buffer", "save_replay", "switch_scene", "set_text", "show_source", "start_streaming", "stop_streaming",
    ];

    public IReadOnlyList<ObsRule> Rules { get; init; } = Rules ?? [];
}

/// <summary>What happens with a Match Recording at the end of its Match. <see cref="Handler"/> <c>matchpulse</c>: stop the recording,
/// then <see cref="FileAction"/> <c>keep</c>, <c>move</c> (to <see cref="Folder"/>: relative to the recording's folder or absolute,
/// <see cref="ObsTemplate"/> placeholders, "" for a folder named after the Outcome) or <c>delete</c> for the selected media.
/// <c>obs</c>: press <see cref="Shortcut"/> (like <c>Ctrl+Alt+F9</c>) while OBS records; OBS does the rest.</summary>
public sealed record ObsOutcome(string Handler = "matchpulse", string FileAction = "keep", string Folder = "", string Shortcut = "",
    bool DeleteRecording = true, bool DeleteReplays = false, bool DeleteHighlight = false)
{
    internal bool DeletesMedia => Handler == "matchpulse" && FileAction == "delete";

    public static readonly string[] Handlers = ["matchpulse", "obs"];
    public static readonly string[] FileActions = ["keep", "move", "delete"];
}

/// <summary>When <see cref="Event"/> happens, run <see cref="Action"/> after <see cref="DelaySeconds"/>.
/// <see cref="Param"/>: scene (<c>switch_scene</c>), source (<c>set_text</c>, <c>show_source</c>), chapter name (<c>record_chapter</c>)
/// or replay file name (<c>save_replay</c>, empty keeps the OBS name). <see cref="Text"/>: the text of <c>set_text</c>.
/// <see cref="DurationSeconds"/>: how long <c>show_source</c> shows the source (0 keeps it shown). Texts take <see cref="ObsTemplate"/> placeholders.</summary>
public sealed record ObsRule(string Id, string Event, string Action, string Param = "", string Text = "", double DelaySeconds = 0, double DurationSeconds = 0);

/// <summary>MQTT plugin: broker connection and topics. Events go to <c>&lt;TopicPrefix&gt;/events/&lt;type&gt;</c>, availability to
/// <c>&lt;TopicPrefix&gt;/status</c>. The password is stored as typed.</summary>
public sealed record MqttSettings(bool Enabled = false, string Host = "localhost", int Port = 1883, bool UseTls = false,
    string Username = "", string Password = "", string TopicPrefix = "matchpulse", int Qos = 1);

/// <summary>Stream overlay: a local page for an OBS browser source (see <see cref="OverlayServer"/>).</summary>
public sealed record OverlaySettings(bool Enabled = false, int Port = 4466);

/// <summary>Match Note: the note about the running Match on one of the Player's monitors (see <see cref="MatchNote"/>).
/// <see cref="Monitor"/>: <c>auto</c> or a monitor's device name. <see cref="X"/>, <see cref="Y"/>: position as a fraction
/// (0-1) of the free space on the monitor, so it survives resolution changes. Values out of range are clamped.</summary>
public sealed record MatchNoteSettings(bool Enabled = false, string? Monitor = "auto", double X = 0.98, double Y = 0.03,
    int Width = 280, int FontSize = 14, double Opacity = 0.9)
{
    public string Monitor { get; init; } = string.IsNullOrWhiteSpace(Monitor) ? "auto" : Monitor;
    public double X { get; init; } = Math.Clamp(X, 0, 1);
    public double Y { get; init; } = Math.Clamp(Y, 0, 1);
    public int Width { get; init; } = Math.Clamp(Width, 200, 600);
    public int FontSize { get; init; } = Math.Clamp(FontSize, 10, 32);
    public double Opacity { get; init; } = Math.Clamp(Opacity, 0.3, 1);
}
