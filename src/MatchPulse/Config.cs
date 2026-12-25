using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MatchPulse;

/// <summary>
/// Local config file, for example
/// <c>{ "webhooks": ["http://localhost:8080/bf6"], "scripts": ["pwsh -File C:\obs.ps1"], "gameLanguage": "de", "uiLanguage": "en", "checksPerSecond": 10, "hudLostAfterSeconds": 120, "killMarkerColor": "#FF0000" }</c>.
/// <c>killMarkerColor</c> is the Kill Marker colour set in the game settings, as <c>#RRGGBB</c>.
/// <c>"liveMonitor": true</c> saves a full-screen picture of each kill (see <see cref="KillPictures"/>).
/// <c>"diagnostics": true</c> saves a snapshot of every unconfirmed Kill case (see <see cref="DiagnosticSnapshots"/>).
/// <c>captureSource</c>: <c>windows</c> (default) or <c>obsVirtualCamera</c>, see <see cref="CaptureSources"/>.
/// <c>autoSwitchToObsCamera</c> (default off): switches <c>captureSource</c> to <c>obsVirtualCamera</c> on its own while BF6 runs
/// and the Windows capture brings no picture (see <see cref="GameWatcher"/>).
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
    MatchNoteSettings? MatchNote = null,
    bool AutoSwitchToObsCamera = false)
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
        var node = JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException($"{path} is empty.");
        // OBS settings of before are read in the new schema, and saved in it by the next Save.
        if (node is JsonObject root && root["obs"] is JsonObject obs)
            try { ObsMigration.Migrate(obs); }
            catch (InvalidDataException e) { throw new InvalidDataException($"{path}: {e.Message}", e); }
        var config = node.Deserialize<Config>(Json)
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
        ValidateObs(path, Obs);
        if (Overlay.Port is < 1 or > 65535) throw new InvalidDataException($"{path}: the overlay port must be between 1 and 65535.");
        if (Mqtt.Port is < 1 or > 65535) throw new InvalidDataException($"{path}: MQTT port must be between 1 and 65535.");
        if (Mqtt.Qos is < 0 or > 2) throw new InvalidDataException($"{path}: MQTT QoS must be 0, 1 or 2.");
        if (string.IsNullOrWhiteSpace(Mqtt.TopicPrefix) || Mqtt.TopicPrefix.IndexOfAny(['#', '+']) >= 0 || Mqtt.TopicPrefix.EndsWith('/'))
            throw new InvalidDataException($"{path}: the MQTT topic prefix must not be empty, contain # or +, or end with /.");
        if (string.IsNullOrWhiteSpace(HomeAssistant.DiscoveryPrefix) || HomeAssistant.DiscoveryPrefix.IndexOfAny(['#', '+']) >= 0 || HomeAssistant.DiscoveryPrefix.EndsWith('/'))
            throw new InvalidDataException($"{path}: the Home Assistant discovery prefix must not be empty, contain # or +, or end with /.");
        if (Wled.Devices.Any(d => d is null || string.IsNullOrWhiteSpace(d.Id)) || Wled.Devices.DistinctBy(d => d.Id).Count() != Wled.Devices.Count)
            throw new InvalidDataException($"{path}: each WLED device needs its own id.");
        foreach (var device in Wled.Devices)
        {
            if (device is null) continue;
            if (SteadyProblem(device.Steady, wled: true) is { } problem)
                throw new InvalidDataException($"{path}: a WLED steady light needs {problem}.");
            if (SectorProblem(device.Steady, wled: true) is { } sectors)
                throw new InvalidDataException($"{path}: the WLED device '{device.Name}' has steady light sectors that need {sectors}.");
            foreach (var rule in device.Rules)
                if (rule is not null && rule.Target != "" && device.Steady.Sectors?.Any(s => s.Id == rule.Target) != true)
                    throw new InvalidDataException($"{path}: the WLED rule '{rule.Id}' targets the steady light sector '{rule.Target}', which the device does not have.");
        }
        foreach (var bridge in Hue.Bridges)
        {
            if (bridge is null) continue;
            if (string.IsNullOrWhiteSpace(bridge.SteadyGroup))
                throw new InvalidDataException($"{path}: a Hue Bridge's steady light needs a group, \"0\" for all lights.");
            if (SteadyProblem(bridge.Steady, wled: false) is { } problem)
                throw new InvalidDataException($"{path}: a Hue Bridge's steady light needs {problem}.");
            if (SectorProblem(bridge.Steady, wled: false) is { } sectors)
                throw new InvalidDataException($"{path}: the Hue Bridge '{bridge.Name}' has steady light sectors that need {sectors}.");
            foreach (var rule in bridge.Rules)
                if (rule is not null && rule.Target != "" && bridge.Steady.Sectors?.Any(s => s.Id == rule.Target) != true)
                    throw new InvalidDataException($"{path}: the Hue rule '{rule.Id}' targets the steady light sector '{rule.Target}', which the bridge does not have.");
        }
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

    /// <summary>What a steady light of a WLED device or a Hue Bridge has to hold to be usable, or null when it does.</summary>
    static string? SteadyProblem(SteadyLightSettings steady, bool wled) =>
        !SteadyLightSettings.Modes.Contains(steady.Mode ?? "")
        || !SteadyLightSettings.Behaviors.Contains(steady.Behavior ?? "")
        || steady.DisplaySeconds is < 0.5 or > 30
        || steady.FlashSeconds is < 0.1 or > 10
        || !(wled ? SteadyLightSettings.WledFlashEffects : SteadyLightSettings.HueFlashEffects).Contains(steady.FlashEffect ?? "")
        || steady.Spectrum is null || steady.Spectrum.Count != 9
        || steady.Health is null || steady.Health.Count != 3
        || steady.DeadColor is null || steady.PlateColor is null
        || steady.DeadBrightness is < 1 or > 255
        || steady.Spectrum.Concat(steady.Health).Append(steady.DeadColor).Append(steady.PlateColor).Any(c => !Regex.IsMatch(c ?? "", "^#[0-9A-Fa-f]{6}$"))
            ? $"one of the modes {string.Join(", ", SteadyLightSettings.Modes)}, behavior continuous or brief (0.5-30 s), flash effect {string.Join("/", wled ? SteadyLightSettings.WledFlashEffects : SteadyLightSettings.HueFlashEffects)} (0.1-10 s), nine spectrum colours, three health colours and a plate colour like #FF0000, and a brightness between 1 and 255"
            : null;

    /// <summary>What the sectors of a steady light in the <c>sectors</c> mode have to hold to be usable, or null when
    /// they do: at least one sector with its own id, a known role, and — on WLED — an LED range that starts at LED 1
    /// or later, ends behind it and does not overlap another range; on Hue — at least one lamp, and no lamp in two
    /// sectors. The message names the sectors it is about. Directly adjacent ranges are fine.</summary>
    static string? SectorProblem(SteadyLightSettings steady, bool wled)
    {
        if (steady.Mode != "sectors") return null;
        if (steady.Sectors is null || steady.Sectors.Any(s => s is null)) return "every sector needs its id, role and range";
        var sectors = steady.Sectors;
        if (sectors.Count == 0) return "the sectors mode needs at least one sector";
        var unnamed = sectors.Select((s, i) => string.IsNullOrWhiteSpace(s.Id) ? $"#{i + 1}" : null).Where(x => x is not null).Select(x => x!);
        if (unnamed.Any()) return $"the sectors {string.Join(", ", unnamed)} by their place in the list have no id, and every sector needs its own";
        var duplicates = sectors.GroupBy(s => s.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => $"'{g.Key}'").ToList();
        if (duplicates.Count > 0) return $"the sectors {string.Join(", ", duplicates)} share an id; every sector needs its own";
        var unknown = sectors.Where(s => !SteadyLightSettings.SectorRoles.Contains(s.Role ?? "")).Select(s => $"'{s.Id}'").ToList();
        if (unknown.Count > 0) return $"the sectors {string.Join(", ", unknown)} have an unknown role; the roles are {string.Join(", ", SteadyLightSettings.SectorRoles)}";
        if (wled)
        {
            var badRange = sectors.Where(s => s.From < 1 || s.To < s.From).Select(s => $"'{s.Id}'").ToList();
            if (badRange.Count > 0) return $"the sectors {string.Join(", ", badRange)} need a range that starts at LED 1 or later and ends behind where it starts";
            var overlaps = Overlapping(sectors.Select(s => (s.Id, s.From, s.To)).OrderBy(r => r.From).ToList());
            if (overlaps.Count > 0) return $"the sectors {string.Join(", ", overlaps)} overlap; ranges that only touch are fine";
        }
        else
        {
            var empty = sectors.Where(s => s.Lights.Count == 0).Select(s => $"'{s.Id}'").ToList();
            if (empty.Count > 0) return $"the sectors {string.Join(", ", empty)} need at least one lamp";
            var blankLamp = sectors.Where(s => s.Lights.Any(string.IsNullOrWhiteSpace)).Select(s => $"'{s.Id}'").ToList();
            if (blankLamp.Count > 0) return $"the sectors {string.Join(", ", blankLamp)} have a lamp without an id";
            var twice = sectors.SelectMany(s => s.Lights).GroupBy(l => l, StringComparer.Ordinal)
                .Where(g => g.Count() > 1).Select(g => $"'{g.Key}'").ToList();
            if (twice.Count > 0) return $"the lamps {string.Join(", ", twice)} are in more than one sector";
        }
        return null;
    }

    /// <summary>The ids of the ranges that overlap another one, in the order they were given; <paramref name="ranges"/>
    /// is sorted by their start.</summary>
    static List<string> Overlapping(List<(string Id, int From, int To)> ranges)
    {
        var bad = new List<string>();
        var longest = ranges.Count > 0 ? ranges[0] : default;
        for (var i = 1; i < ranges.Count; i++)
        {
            if (ranges[i].From <= longest.To) bad.AddRange([longest.Id, ranges[i].Id]);
            if (ranges[i].To > longest.To) longest = ranges[i];
        }
        return [.. bad.Distinct(StringComparer.Ordinal)];
    }

    static void ValidateObs(string path, ObsSettings obs)
    {
        if (obs.Port is < 1 or > 65535) throw new InvalidDataException($"{path}: OBS port must be between 1 and 65535.");
        if (obs.ReplayTriggers.Any(t => t is null || t.Id is null || !ObsSettings.Events.Contains(t.Event) || t.DelaySeconds is < 0 or > 60 || t.FileName is null))
            throw new InvalidDataException($"{path}: an OBS replay trigger has an unknown event, no file name or a delay outside 0-60 seconds.");
        if (obs.ActionRules.Any(r => r is null || !ObsSettings.Events.Contains(r.Event) || !ObsSettings.Actions.Contains(r.Action)))
            throw new InvalidDataException($"{path}: an OBS rule has an unknown event or action.");
        if (obs.ActionRules.Any(r => r.DelaySeconds is < 0 or > 60 || r.DurationSeconds is < 0 or > 60))
            throw new InvalidDataException($"{path}: OBS rule delays and durations must be between 0 and 60 seconds.");
        if (obs.ClipSeconds is < 3 or > 60) throw new InvalidDataException($"{path}: the highlight clip length must be between 3 and 60 seconds.");
        foreach (var (name, media) in new[] { ("recording", obs.Recording), ("replays", obs.Replays), ("highlight", obs.Highlight) })
            if (!ObsSettings.Games.Contains(media.Games))
                throw new InvalidDataException($"{path}: the OBS {name} games must be redsec, multiplayer or both.");
        if (obs.OutcomeRule("kills") is not null && obs.KillThreshold is (< 1 or > 99))
            throw new InvalidDataException($"{path}: the OBS Kills Outcome needs 1 to 99 Kills.");
        if (obs.KillThresholdRedsecSet && obs.KillThresholdRedsec is (< 1 or > 99))
            throw new InvalidDataException($"{path}: the OBS redsec Kills Outcome needs 1 to 99 Kills.");
        if (obs.KillThresholdMultiplayerSet && obs.KillThresholdMultiplayer is (< 1 or > 99))
            throw new InvalidDataException($"{path}: the OBS multiplayer Kills Outcome needs 1 to 99 Kills.");
        if (obs.VictorySeconds is < 0 or > 120) throw new InvalidDataException($"{path}: the OBS recording can go on for 0 to 120 seconds after a Victory.");
        if (obs.VictorySecondsRedsecSet && obs.VictorySecondsRedsec is < 0 or > 120)
            throw new InvalidDataException($"{path}: the OBS redsec recording can go on for 0 to 120 seconds after a Victory.");
        if (obs.VictorySecondsMultiplayerSet && obs.VictorySecondsMultiplayer is < 0 or > 120)
            throw new InvalidDataException($"{path}: the OBS multiplayer recording can go on for 0 to 120 seconds after a Victory.");

        if (obs.Outcomes.Concat(obs.ModeOutcomes).Any(o => o is null)) throw new InvalidDataException($"{path}: an OBS outcome is empty.");
        foreach (var outcome in obs.Outcomes.Concat(obs.ModeOutcomes))
        {
            var condition = outcome.Condition;
            if (!ObsOutcomeRule.Conditions.Contains(condition))
                throw new InvalidDataException($"{path}: the OBS outcome '{condition}' is unknown; conditions are {string.Join(", ", ObsOutcomeRule.Conditions)}.");
            if (!ObsSettings.Games.Contains(outcome.Game))
                throw new InvalidDataException($"{path}: the OBS outcome '{condition}' games must be redsec, multiplayer or both.");
            foreach (var (medium, action) in outcome.Media)
            {
                if (action is null || !ObsOutcomeRule.MediaActions.Contains(action.Action))
                    throw new InvalidDataException($"{path}: OBS outcome '{condition}': the {medium} action '{action?.Action}' is unknown; actions are {string.Join(", ", ObsOutcomeRule.MediaActions)}.");
                if (action.Folder is null || action.Action == "move" && !IsMoveFolder(action.Folder))
                    throw new InvalidDataException($"{path}: OBS outcome '{condition}': moving the {medium} needs a folder that is a full path or relative.");
            }
            if (outcome.Shortcut is null || outcome.Shortcut != "" && Hotkey.Parse(outcome.Shortcut) is null)
                throw new InvalidDataException($"{path}: OBS outcome '{condition}': the shortcut must be like Ctrl+Alt+F9 (or empty for none).");
            // OBS ends such a recording itself, so MatchPulse does not know its file: the recording is kept. Replays and the
            // highlight video are MatchPulse's and may still be moved or deleted.
            if (outcome.HandledByObs && outcome.Recording.Action != "keep")
                throw new InvalidDataException($"{path}: OBS outcome '{condition}': OBS ends the recording (shortcut), so the recording must be kept, not set to {outcome.Recording.Action}.");
        }
        if (obs.Outcomes.Where(o => o.Game == "both").GroupBy(o => o.Priority).FirstOrDefault(g => g.Count() > 1) is { } samePriority)
            throw new InvalidDataException($"{path}: the OBS outcomes {string.Join(" and ", samePriority.Select(o => $"'{o.Condition}'"))} have the same priority {samePriority.Key}.");
        if (obs.Outcomes.GroupBy(o => (o.Condition, o.Game)).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidDataException($"{path}: there is more than one OBS outcome '{twice.Key.Condition}' for {twice.Key.Game}.");
        if (obs.ModeOutcomes.Any(o => o.Game is not ("redsec" or "multiplayer") || !ObsSettings.ConditionsFor(o.Game).Contains(o.Condition)))
            throw new InvalidDataException($"{path}: an OBS mode outcome has an invalid game or condition.");
        if (obs.ModeOutcomes.GroupBy(o => (o.Game, o.Condition)).Any(g => g.Count() > 1))
            throw new InvalidDataException($"{path}: an OBS mode has more than one outcome matching the same condition.");
        foreach (var required in new[] { "otherwise", "no_end" })
            if (obs.OutcomeRule(required) is null) throw new InvalidDataException($"{path}: the OBS outcome '{required}' is missing.");

        if (obs.RuleOrder.Any(id => id is null)) throw new InvalidDataException($"{path}: the OBS rule order has an empty id.");
    }

    /// <summary>A move's folder: not empty, and a full path or a relative one (not <c>C:x</c> or <c>\x</c>, which depend on the current folder),
    /// like <see cref="ObsSink"/> moves.</summary>
    static bool IsMoveFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        var root = Path.GetPathRoot(folder) ?? "";
        return (root == "" || Path.IsPathFullyQualified(folder))
            && folder[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .All(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }
}

/// <summary>OBS plugin: OBS WebSocket (v5) connection and the rules "when Game Event, do action".
/// The password is stored as typed, like OBS stores it in its own settings.
/// Three media: <see cref="Recording"/> (a Match Recording of every Match in its games: <c>redsec</c>, <c>multiplayer</c> or <c>both</c>),
/// <see cref="Replays"/> (replays saved by the <see cref="ReplayTriggers"/>) and <see cref="Highlight"/>: after each Match, join the last
/// <see cref="ClipSeconds"/> of every replay saved in it into one video (needs ffmpeg), written to <see cref="ReelFolder"/>: a folder under the
/// replay folder (or an absolute path), filled like a rule's text, "" for the replay folder.
/// <see cref="DeleteReplaysAfterExport"/>: after the video is built, its replays go to the Recycle Bin.
/// <see cref="Outcomes"/>: what happens with each medium at the end of a Match, by condition (<see cref="ObsOutcomeRule.Conditions"/>);
/// <see cref="KillThresholdMultiplayer"/> is the least Kills of the <c>kills</c> condition for multiplayer
/// (unset: <see cref="KillThreshold"/>).
/// <see cref="VictorySeconds"/>: how long a Victory keeps recording after the end of its Match, before its Outcome runs.
/// The members marked "legacy" are the settings of before (one Outcome object per condition, <c>save_replay</c> rules),
/// computed from the new ones and written into them for legacy callers.</summary>
public sealed record ObsSettings
{
    /// <summary>Default settings; also used by System.Text.Json, which fills the properties.</summary>
    public ObsSettings() { }

    /// <summary>Legacy constructor: the settings of before, written into the new model.</summary>
    public ObsSettings(bool Enabled = false, string Host = "localhost", int Port = 4455, string Password = "", IReadOnlyList<ObsRule>? Rules = null,
        bool HighlightReel = false, double ClipSeconds = 10, string ReelFolder = "", bool DeleteReplays = false,
        bool RecordMatches = false, string RecordGames = "both", int KillThreshold = 5,
        ObsOutcome? Victory = null, ObsOutcome? Kills = null, ObsOutcome? Otherwise = null, int VictorySeconds = 15)
    {
        this.Enabled = Enabled;
        this.Host = Host;
        this.Port = Port;
        this.Password = Password;
        this.Rules = Rules ?? [];
        this.HighlightReel = HighlightReel;
        this.ClipSeconds = ClipSeconds;
        this.ReelFolder = ReelFolder;
        this.RecordMatches = RecordMatches;
        this.RecordGames = RecordGames;
        this.KillThreshold = KillThreshold;
        if (Victory is not null) this.Victory = Victory;
        if (Kills is not null) this.Kills = Kills;
        if (Otherwise is not null) this.Otherwise = Otherwise;
        this.DeleteReplays = DeleteReplays;
        this.VictorySeconds = VictorySeconds;
    }

    public static readonly string[] Games = ["redsec", "multiplayer", "both"];

    public bool Enabled { get; init; }
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 4455;
    public string Password { get; init; } = "";

    /// <summary>The rules "when Game Event, do action", without <c>save_replay</c> (those are <see cref="ReplayTriggers"/>).</summary>
    [JsonPropertyName("rules")]
    public IReadOnlyList<ObsRule> ActionRules { get; init => field = value ?? []; } = [];

    public double ClipSeconds { get; init; } = 10;
    public string ReelFolder { get; init; } = "";

    /// <summary>The fallback for <see cref="KillThresholdMultiplayer"/> and part of the legacy default folder name.</summary>
    public int KillThreshold { get; init; } = 5;

    int? killThresholdRedsec;
    int? killThresholdMultiplayer;

    /// <summary>Legacy REDSEC kill threshold, retained for settings compatibility.</summary>
    public int KillThresholdRedsec
    {
        get => killThresholdRedsec ?? KillThreshold;
        init => killThresholdRedsec = value;
    }

    /// <summary>The least Kills of the <c>kills</c> condition in a multiplayer Match. Unset: <see cref="KillThreshold"/>.</summary>
    public int KillThresholdMultiplayer
    {
        get => killThresholdMultiplayer ?? KillThreshold;
        init => killThresholdMultiplayer = value;
    }

    internal bool KillThresholdRedsecSet => killThresholdRedsec is not null;
    internal bool KillThresholdMultiplayerSet => killThresholdMultiplayer is not null;

    public int VictorySeconds { get; init; } = 15;

    int? victorySecondsRedsec;
    int? victorySecondsMultiplayer;

    /// <summary>How long a Victory keeps recording in a REDSEC Match after the end of its Match. Unset (a config of before, which
    /// only has <see cref="VictorySeconds"/>): <see cref="VictorySeconds"/>.</summary>
    public int VictorySecondsRedsec
    {
        get => victorySecondsRedsec ?? VictorySeconds;
        init => victorySecondsRedsec = value;
    }

    /// <summary>How long a Victory keeps recording in a multiplayer Match after the end of its Match. Unset: <see cref="VictorySeconds"/>.</summary>
    public int VictorySecondsMultiplayer
    {
        get => victorySecondsMultiplayer ?? VictorySeconds;
        init => victorySecondsMultiplayer = value;
    }

    internal bool VictorySecondsRedsecSet => victorySecondsRedsec is not null;
    internal bool VictorySecondsMultiplayerSet => victorySecondsMultiplayer is not null;

    public ObsMedia Recording { get; init => field = value ?? new(); } = new();
    public ObsMedia Replays { get; init => field = value ?? new(); } = new();
    public ObsMedia Highlight { get; init => field = value ?? new(); } = new();

    /// <summary>What happens with each medium at the end of a Match: the rule of the first condition that fits, by <see cref="ObsOutcomeRule.Priority"/>.</summary>
    public IReadOnlyList<ObsOutcomeRule> Outcomes { get; init => field = value ?? []; } = ObsOutcomeRule.Defaults;

    /// <summary>Explicit outcomes in the mode-specific editor. Older outcomes supply defaults for missing rows.</summary>
    public IReadOnlyList<ObsOutcomeRule> ModeOutcomes { get; init => field = value ?? []; } = [];

    /// <summary>When to save a replay (the <c>save_replay</c> rules of before).</summary>
    public IReadOnlyList<ReplayTrigger> ReplayTriggers { get; init => field = value ?? []; } = [];

    /// <summary>After the highlight video is built, its replays go to the Recycle Bin.</summary>
    public bool DeleteReplaysAfterExport { get; init; }

    /// <summary>Every deletion of the OBS plugin (a recording or replay deleted by its Outcome, and the replays deleted after the
    /// highlight export) removes the file for good instead of sending it to the Recycle Bin. Off by default, in both games.</summary>
    public bool DeletePermanently { get; init; }

    public bool? DeleteReplaysAfterExportRedsec { get; init; }
    public bool? DeleteReplaysAfterExportMultiplayer { get; init; }

    internal bool CleansUpExport(string? game) => game switch
    {
        "redsec" => DeleteReplaysAfterExportRedsec ?? LegacyCleanup("redsec"),
        "multiplayer" => DeleteReplaysAfterExportMultiplayer ?? LegacyCleanup("multiplayer"),
        _ => false,
    };

    bool LegacyCleanup(string game) => DeleteReplaysAfterExport && Replays.Enabled && (Replays.Games == "both" || Replays.Games == game);

    /// <summary>Legacy: <see cref="Recording"/> is on.</summary>
    [JsonIgnore]
    public bool RecordMatches { get => Recording.Enabled; init => Recording = Recording with { Enabled = value }; }

    /// <summary>Legacy: the games of <see cref="Recording"/>.</summary>
    [JsonIgnore]
    public string RecordGames { get => Recording.Games; init => Recording = Recording with { Games = value }; }

    /// <summary>Legacy: <see cref="Highlight"/> is on.</summary>
    [JsonIgnore]
    public bool HighlightReel { get => Highlight.Enabled; init => Highlight = Highlight with { Enabled = value }; }

    /// <summary>Legacy: <see cref="DeleteReplaysAfterExport"/>.</summary>
    [JsonIgnore]
    public bool DeleteReplays
    {
        get => DeleteReplaysAfterExport;
        init
        {
            DeleteReplaysAfterExport = value;
            Outcomes = [.. Outcomes.Select(o => o?.Replays is { Action: "keep" } replays && replays.InheritExportCleanup != value
                ? o with { Replays = replays with { InheritExportCleanup = value } }
                : o!)];
        }
    }

    /// <summary>Legacy: the <c>victory</c> rule of <see cref="Outcomes"/>.</summary>
    [JsonIgnore]
    public ObsOutcome Victory { get => LegacyOutcome("victory"); init => Outcomes = WithLegacy("victory", value); }

    /// <summary>Legacy: the <c>kills</c> rule of <see cref="Outcomes"/>.</summary>
    [JsonIgnore]
    public ObsOutcome Kills { get => LegacyOutcome("kills"); init => Outcomes = WithLegacy("kills", value); }

    /// <summary>Legacy: the <c>otherwise</c> rule of <see cref="Outcomes"/>.</summary>
    [JsonIgnore]
    public ObsOutcome Otherwise { get => LegacyOutcome("otherwise"); init => Outcomes = WithLegacy("otherwise", value); }

    /// <summary>The ids of <see cref="ReplayTriggers"/> and <see cref="ActionRules"/> in the order they run for one Game Event
    /// (a <c>start_replay_buffer</c> before the <c>save_replay</c> that needs it). Empty, or for an id not in it: the replay triggers first
    /// (so a replay is saved as close to its Game Event as it can), then the action rules. Set by <see cref="Rules"/> when the rules of
    /// before ran in another order.</summary>
    public IReadOnlyList<string> RuleOrder { get; init => field = value ?? []; } = [];

    /// <summary>Legacy: the <see cref="ReplayTriggers"/> as <c>save_replay</c> rules and the <see cref="ActionRules"/>, in <see cref="RuleOrder"/>.
    /// Setting it splits the <c>save_replay</c> rules off into <see cref="ReplayTriggers"/> (without duplicates: same event, delay and file name)
    /// and keeps their order in <see cref="RuleOrder"/>.</summary>
    [JsonIgnore]
    public IReadOnlyList<ObsRule> Rules
    {
        get
        {
            List<ObsRule> rules = [.. ReplayTriggers.Select(t => t?.ToRule()!), .. ActionRules];
            if (RuleOrder.Count == 0) return rules;
            var position = new Dictionary<string, int>();
            for (var i = 0; i < RuleOrder.Count; i++)
                if (RuleOrder[i] is { } id) position.TryAdd(id, i);
            return [.. rules.OrderBy(r => r?.Id is { } id && position.TryGetValue(id, out var i) ? i : int.MaxValue)]; // stable
        }
        init
        {
            List<ObsRule> rules = [.. value ?? []];
            List<ReplayTrigger> triggers = [];
            List<string> order = [];
            var ids = new HashSet<string>();
            for (var i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                if (rule is null) continue;
                // Legacy files could omit or reuse ids. Each entry needs its own id to preserve its position across the two lists.
                if (string.IsNullOrEmpty(rule.Id) || !ids.Add(rule.Id))
                {
                    rule = rule with { Id = Guid.NewGuid().ToString("N") };
                    rules[i] = rule;
                    ids.Add(rule.Id);
                }
                if (rule.Action == "save_replay")
                {
                    var trigger = ReplayTrigger.FromRule(rule);
                    if (triggers.Any(t => (t.Event, t.DelaySeconds, t.FileName) == (trigger.Event, trigger.DelaySeconds, trigger.FileName)))
                        continue;
                    triggers.Add(trigger);
                }
                order.Add(rule.Id);
            }
            ActionRules = [.. rules.Where(r => r?.Action != "save_replay")];
            ReplayTriggers = triggers;
            // Deduplication retains the first trigger at its original position.
            RuleOrder = order.SequenceEqual(triggers.Select(t => t.Id).Concat(ActionRules.Select(r => r?.Id))) ? [] : order;
        }
    }

    /// <summary>The rule of <paramref name="condition"/> in <see cref="Outcomes"/>, if any.</summary>
    public ObsOutcomeRule? OutcomeRule(string condition) =>
        Outcomes.FirstOrDefault(o => o?.Condition == condition && o.Game == "both")
        ?? Outcomes.FirstOrDefault(o => o?.Condition == condition);

    /// <summary>Legacy: the Outcome of <paramref name="condition"/> (<c>victory</c>, <c>kills</c>, <c>otherwise</c>) as before.</summary>
    public ObsOutcome LegacyOutcome(string condition) => OutcomeRule(condition)?.ToLegacy() ?? new();

    internal IReadOnlyList<ObsOutcomeRule> WithLegacy(string condition, ObsOutcome? outcome, bool resolveDefaultFolder = false,
        bool preserveUneditedMedia = false, ObsOutcome? shownOutcome = null, bool recordingFolderPatched = false)
    {
        var existing = OutcomeRule(condition);
        var priority = existing?.Priority ?? ObsOutcomeRule.DefaultPriority(condition);
        // The legacy UI can add an optional outcome to a configuration that uses custom priorities.
        if (existing is null && Outcomes.Any(o => o?.Priority == priority))
            priority = Enumerable.Range(1, Outcomes.Count + 1).First(n => Outcomes.All(o => o?.Priority != n));
        var rule = ObsOutcomeRule.FromLegacy(condition, priority, outcome ?? new()) with { Game = existing?.Game ?? "both" };
        var legacyReplays = rule.Replays;
        // The outcome checkbox controls deletion by the outcome. An unchecked box still allows export cleanup.
        if (legacyReplays.Action == "keep" && DeleteReplaysAfterExport)
            rule = rule with { Replays = legacyReplays with { InheritExportCleanup = true } };
        if (preserveUneditedMedia && existing is not null)
        {
            // The old UI can only show one file action. Apply changes to that view (as the window showed it, which can be older than
            // the saved rule) without replacing media it cannot represent or the edit did not touch.
            var shownLegacy = shownOutcome ?? existing.ToLegacy();
            var shown = ObsOutcomeRule.FromLegacy(condition, priority, shownLegacy);
            // The old UI shows a folder for the recording only (kept in its copy whatever the file action), none for replays and the
            // highlight video. A medium whose action alone changed keeps its saved folder, so switching back to move finds it again.
            var recordingFolderEdited = recordingFolderPatched || (outcome?.Folder ?? "") != (shownLegacy.Folder ?? "");
            static ObsMediaAction Edited(ObsMediaAction edited, ObsMediaAction shownMedia, ObsMediaAction saved, ObsMediaAction result, bool folderEdited) =>
                edited == shownMedia ? saved : folderEdited ? result : result with { Folder = saved.Folder };
            // Switching to OBS makes all media keep (with their folders). An inherited replay keep still allows export cleanup.
            var switchingToObs = !existing.HandledByObs && rule.HandledByObs;
            rule = rule with
            {
                Recording = new(
                    switchingToObs || rule.Recording.Action != shown.Recording.Action ? rule.Recording.Action : existing.Recording.Action,
                    recordingFolderEdited ? outcome?.Folder ?? "" : existing.Recording.Folder),
                Replays = switchingToObs
                    ? rule.Replays with { Folder = existing.Replays.Folder, InheritExportCleanup = rule.Replays.InheritExportCleanup || existing.Replays.InheritExportCleanup }
                    : Edited(legacyReplays, shown.Replays, existing.Replays, rule.Replays, false),
                Highlight = switchingToObs ? rule.Highlight with { Folder = existing.Highlight.Folder }
                    : Edited(rule.Highlight, shown.Highlight, existing.Highlight, rule.Highlight, false),
            };
        }
        // JSON migration freezes the old folder name. Legacy with-expressions can still set KillThreshold after Kills.
        if (resolveDefaultFolder && !recordingFolderPatched && rule.Recording.Action == "move" && string.IsNullOrWhiteSpace(rule.Recording.Folder))
            rule = rule with
            {
                Recording = new("move", condition switch { "victory" => "Victory", "kills" => $"{KillThreshold}+ Kills", _ => "Other" }),
            };
        return WithOutcome(rule);
    }

    /// <summary><see cref="Outcomes"/> with <paramref name="rule"/> in place of the rule of its condition (or added).</summary>
    public IReadOnlyList<ObsOutcomeRule> WithOutcome(ObsOutcomeRule rule) =>
        Outcomes.Any(o => o?.Condition == rule.Condition && o.Game == rule.Game)
            ? [.. Outcomes.Select(o => o?.Condition == rule.Condition && o.Game == rule.Game ? rule : o)]
            : [.. Outcomes, rule];

    internal const string SupersededMatchReason = "next_match_started";

    internal static IReadOnlyList<string> ConditionsFor(string game) => game == "redsec"
        ? ["victory", "kills", "otherwise", "no_end"] : ["kills", "otherwise", "no_end"];

    internal ObsOutcomeRule ModeOutcome(string game, string condition)
    {
        var exact = ModeOutcomes.FirstOrDefault(o => o?.Condition == condition && o.Game == game);
        if (exact is not null) return exact;
        var legacy = Outcomes.FirstOrDefault(o => o?.Condition == condition && o.Game == game)
            ?? Outcomes.FirstOrDefault(o => o?.Condition == condition && o.Game == "both");
        if (legacy is null) return new(condition, ObsOutcomeRule.DefaultPriority(condition)) { Game = game };

        var scoped = legacy with { Game = game };
        if (condition == "no_end") return scoped;

        var full = Outcomes.FirstOrDefault(o => o?.Condition == "full_match" && (o.Game == game || o.Game == "both"));
        var fullWasFirst = full is not null && (condition == "otherwise" || full.Priority < legacy.Priority);
        var oldDefeat = condition is "otherwise" or "kills"
            ? Outcomes.FirstOrDefault(o => o?.Condition == "defeat" && (o.Game == game || o.Game == "both") && HasMediaActions(o)) : null;
        var defeatWasFirst = oldDefeat is not null && (condition == "otherwise" || oldDefeat.Priority < legacy.Priority);
        var oldVictory = game == "multiplayer" && condition is "otherwise" or "kills"
            ? Outcomes.FirstOrDefault(o => o?.Condition == "victory" && (o.Game == game || o.Game == "both") && HasMediaActions(o)) : null;
        var victoryWasFirst = oldVictory is not null && (condition == "otherwise" || oldVictory.Priority < legacy.Priority);
        var newlyMatchesRedsecKills = game == "redsec" && condition == "kills";

        // A legacy catch-all, defeat rule or disabled REDSEC kill rule could have masked this deletion.
        // Surface Keep for that medium until the player explicitly chooses an action for this mode.
        ObsMediaAction Safe(ObsMediaAction action, ObsMediaAction? fullAction, ObsMediaAction? defeatAction, ObsMediaAction? victoryAction) =>
            action.Action == "delete" && (newlyMatchesRedsecKills
                || fullWasFirst && fullAction?.Action != "delete" || defeatWasFirst && defeatAction?.Action != "delete"
                || victoryWasFirst && victoryAction?.Action != "delete")
                ? action with { Action = "keep" } : action;

        return scoped with
        {
            Recording = Safe(scoped.Recording, full?.Recording, oldDefeat?.Recording, oldVictory?.Recording),
            Replays = Safe(scoped.Replays, full?.Replays, oldDefeat?.Replays, oldVictory?.Replays),
            Highlight = Safe(scoped.Highlight, full?.Highlight, oldDefeat?.Highlight, oldVictory?.Highlight),
        };
    }

    static bool HasMediaActions(ObsOutcomeRule outcome) =>
        outcome.HandledByObs || outcome.Media.Any(m => m.Action.Action != "keep");

    /// <summary>One outcome for a match, in fixed order independently of legacy priorities.</summary>
    public ObsOutcomeRule OutcomeOf(GameEvent ended)
    {
        var game = ended.Data.GetValueOrDefault("game");
        if (game is not ("redsec" or "multiplayer"))
            return new("otherwise", ObsOutcomeRule.DefaultPriority("otherwise"));

        var result = ended.Data.GetValueOrDefault("result");
        var reason = ended.Data.GetValueOrDefault("reason");
        if (reason is "game_exited" or "stopped" or SupersededMatchReason || reason == "hud_lost" && result is null or "unknown")
            return ModeOutcome(game, "no_end");
        if (game == "redsec" && result == "victory")
            return ModeOutcome(game, "victory");

        var threshold = game == "redsec" ? KillThresholdRedsec : KillThresholdMultiplayer;
        var enoughKills = int.TryParse(ended.Data.GetValueOrDefault("kills"), out var kills) && kills >= threshold;
        return ModeOutcome(game, enoughKills ? "kills" : "otherwise");
    }

    // The highlight is generated at match end, so the delete outcome skips its creation.
    internal bool BuildsHighlight(ObsOutcomeRule outcome) => Highlight.Enabled && outcome.Highlight.Action != "delete";

    /// <summary>Game Event types a rule can react to, plus <c>redsec_victory</c>: a <c>match_ended</c> of a won REDSEC Match.</summary>
    public static readonly string[] Events = ["match_started", "kill", "knockdown", "death", "plates_zero", "plates_one", "plates_two", "health_full", "health_middle", "health_critical", "match_ended", "redsec_victory"];

    /// <summary>Whether a rule for <paramref name="ruleEvent"/> runs for <paramref name="e"/>.</summary>
    public static bool Matches(string ruleEvent, GameEvent e) => ruleEvent == e.Type
        || ruleEvent == "redsec_victory" && e.Type == "match_ended" && e.Data.GetValueOrDefault("result") == "victory" && e.Data.GetValueOrDefault("game") == "redsec";
    public static readonly string[] Actions =
    [
        "start_recording", "stop_recording", "pause_recording", "resume_recording", "split_recording", "record_chapter",
        "start_replay_buffer", "stop_replay_buffer", "save_replay", "switch_scene", "set_text", "show_source", "start_streaming", "stop_streaming",
    ];
}

/// <summary>A medium of the OBS plugin (Match Recording, replays, highlight video): whether it is on and for which games
/// (<see cref="ObsSettings.Games"/>).</summary>
public sealed record ObsMedia(bool Enabled = false, string Games = "both");

/// <summary>What an Outcome does with one medium: <see cref="Action"/> <c>keep</c>, <c>move</c> (to <see cref="Folder"/>: relative to the
/// medium's folder or absolute, <see cref="ObsTemplate"/> placeholders) or <c>delete</c>.
/// A replay keep inherited from the legacy export checkbox still allows post-export cleanup.</summary>
public sealed record ObsMediaAction(string Action = "keep", string Folder = "",
    bool InheritExportCleanup = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InheritExportCleanup { get => Action == "keep" && field; init; } = InheritExportCleanup;
}

/// <summary>What happens at the end of a Match that fits <see cref="Condition"/> (<see cref="Conditions"/>); of the conditions that fit,
/// the one with the lowest <see cref="Priority"/> runs. Without <see cref="Shortcut"/>, MatchPulse stops the recording and applies the media actions.
/// With a <see cref="Shortcut"/> (like <c>Ctrl+Alt+F9</c>), OBS ends the recording itself: MatchPulse presses the shortcut and keeps the
/// recording; replays and the highlight video still get their actions.
/// <see cref="ObsEndsRecording"/>: OBS ends the recording also without a shortcut (an Outcome of before with handler <c>obs</c> and no shortcut);
/// only written when set. <c>no_end</c> takes precedence when the Match is interrupted or a new Match starts before an end arrives.
/// <see cref="Game"/>: the games (REDSEC, multiplayer or both) this rule runs for. <c>full_match</c> fits every recognized end of its games.</summary>
public sealed record ObsOutcomeRule(string Condition, int Priority, ObsMediaAction? Recording = null, ObsMediaAction? Replays = null,
    ObsMediaAction? Highlight = null, string Shortcut = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ObsEndsRecording = false)
{
    public static readonly string[] Conditions = ["victory", "kills", "full_match", "defeat", "otherwise", "no_end"];
    public static readonly string[] MediaActions = ["keep", "move", "delete"];

    /// <summary>The games this rule runs for: <c>redsec</c>, <c>multiplayer</c> or <c>both</c> (the default, also for a rule of before
    /// without this key). A rule of one game never runs for the other.</summary>
    public string Game { get; init => field = string.IsNullOrWhiteSpace(value) ? "both" : value; } = "both";

    /// <summary>All conditions in their default order, keeping every medium.</summary>
    public static readonly IReadOnlyList<ObsOutcomeRule> Defaults = [.. Conditions.Select(c => new ObsOutcomeRule(c, DefaultPriority(c)))];

    public static int DefaultPriority(string condition) => Array.IndexOf(Conditions, condition) + 1;

    public ObsMediaAction Recording { get; init; } = Recording ?? new();
    public ObsMediaAction Replays { get; init; } = Replays ?? new();
    public ObsMediaAction Highlight { get; init; } = Highlight ?? new();

    /// <summary>The media by their name in settings and messages.</summary>
    [JsonIgnore]
    public IEnumerable<(string Name, ObsMediaAction Action)> Media => [("recording", Recording), ("replays", Replays), ("highlight", Highlight)];

    /// <summary>OBS ends the recording: there is a <see cref="Shortcut"/>, or <see cref="ObsEndsRecording"/>.</summary>
    [JsonIgnore]
    public bool HandledByObs => !string.IsNullOrEmpty(Shortcut) || ObsEndsRecording;

    /// <summary>The rule for a legacy Outcome: <c>obs</c> keeps its <see cref="Shortcut"/> and every medium (with <see cref="ObsEndsRecording"/>
    /// when it has no shortcut, so OBS still ends the recording); <c>move</c> moves the recording; <c>delete</c> deletes each medium selected by its Delete flag.</summary>
    public static ObsOutcomeRule FromLegacy(string condition, int priority, ObsOutcome outcome)
    {
        if (outcome.Handler == "obs")
        {
            var shortcut = outcome.Shortcut ?? "";
            return new(condition, priority, Shortcut: shortcut, ObsEndsRecording: shortcut == "");
        }
        static ObsMediaAction Delete(bool delete) => new(delete ? "delete" : "keep");
        return outcome.FileAction switch
        {
            "move" => new(condition, priority, new("move", outcome.Folder ?? "")),
            "delete" => new(condition, priority, Delete(outcome.DeleteRecording), Delete(outcome.DeleteReplays), Delete(outcome.DeleteHighlight)),
            _ => new(condition, priority),
        };
    }

    /// <summary>The legacy Outcome has one file action. Any explicit deletion takes precedence over a recording move.</summary>
    public ObsOutcome ToLegacy() =>
        HandledByObs ? new("obs", Shortcut: Shortcut ?? "")
        : Media.Any(m => m.Action?.Action == "delete")
            ? new("matchpulse", "delete", DeleteRecording: Recording?.Action == "delete", DeleteReplays: Replays?.Action == "delete", DeleteHighlight: Highlight?.Action == "delete")
        : Recording?.Action == "move" ? new("matchpulse", "move", Recording.Folder ?? "")
        : new();
}

/// <summary>When <see cref="Event"/> happens, save a replay after <see cref="DelaySeconds"/>, named <see cref="FileName"/>
/// (<see cref="ObsTemplate"/> placeholders, empty keeps the OBS name).</summary>
public sealed record ReplayTrigger(string Id, string Event, double DelaySeconds = 0, string FileName = "")
{
    public ObsRule ToRule() => new(Id, Event, "save_replay", FileName, "", DelaySeconds);

    public static ReplayTrigger FromRule(ObsRule rule) => new(rule.Id, rule.Event, rule.DelaySeconds, rule.Param ?? "");
}

/// <summary>Turns the OBS settings of before (<c>recordMatches</c>, <c>highlightReel</c>, <c>victory</c>/<c>kills</c>/<c>otherwise</c>,
/// <c>save_replay</c> rules, ...) into the new model, as JSON of a config file or of the settings window.</summary>
public static class ObsMigration
{
    public static readonly string[] LegacyKeys = ["recordMatches", "recordGames", "highlightReel", "deleteReplays", "victory", "kills", "otherwise"];

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Rewrites <paramref name="obs"/> (the <c>obs</c> object of a config file) in the new schema, if it has legacy keys or
    /// <c>save_replay</c> rules. Throws <see cref="InvalidDataException"/> for a legacy Outcome that cannot be migrated.</summary>
    public static void Migrate(JsonObject obs)
    {
        if (obs.ContainsKey("outcomes") || !LegacyKeys.Any(obs.ContainsKey) && !HasReplayRules(obs)) return;
        var migrated = JsonSerializer.SerializeToNode(Read(obs), Json)!.AsObject();
        obs.Clear();
        foreach (var key in migrated.Select(p => p.Key).ToList())
        {
            var value = migrated[key];
            migrated.Remove(key);
            obs[key] = value;
        }
    }

    /// <summary>Reads either schema. For a dual-schema snapshot, a legacy edit applies when the equivalent new value still matches
    /// <paramref name="current"/>. A client sending the new schema alone can supply its action rules and replay triggers independently.</summary>
    /// <param name="shownOutcomes">For a legacy Outcome edited in a window whose copy may be older than <paramref name="current"/>:
    /// the Outcome as that window showed it before the edit, so only the media changed in it are replaced.</param>
    public static ObsSettings Read(JsonObject obs, ObsSettings? current = null, JsonObject? shownOutcomes = null, bool editLegacyRules = false)
    {
        var legacy = LegacyKeys.Where(obs.ContainsKey).ToList();
        var clean = obs.DeepClone().AsObject();
        foreach (var key in LegacyKeys) clean.Remove(key);
        var settings = clean.Deserialize<ObsSettings>(Json) ?? new();
        var hasOutcomes = obs.ContainsKey("outcomes");
        bool UseLegacy<T>(bool hasNewValue, T received, T legacyValue, T currentValue) =>
            !hasOutcomes || !hasNewValue || current is not null
                && EqualityComparer<T>.Default.Equals(received, currentValue)
                && !EqualityComparer<T>.Default.Equals(legacyValue, currentValue);

        if (obs.ContainsKey("recordMatches") && Get<bool>(obs, "recordMatches") is var record
            && UseLegacy(obs.ContainsKey("recording"), settings.RecordMatches, record, current?.RecordMatches ?? false))
            settings = settings with { RecordMatches = record };
        if (obs.ContainsKey("recordGames") && Get<string>(obs, "recordGames") is var games
            && UseLegacy(obs.ContainsKey("recording"), settings.RecordGames, games, current?.RecordGames))
            settings = settings with { RecordGames = games! };
        if (obs.ContainsKey("highlightReel") && Get<bool>(obs, "highlightReel") is var reel
            && UseLegacy(obs.ContainsKey("highlight"), settings.HighlightReel, reel, current?.HighlightReel ?? false))
            settings = settings with { HighlightReel = reel };
        foreach (var condition in new[] { "victory", "kills", "otherwise" }.Where(obs.ContainsKey))
        {
            var node = obs[condition];
            // Legacy outcomes share a single fileAction. A partial edit of the recording folder
            // still applies when that view reports "delete" for a different medium.
            var recordingFolderPatched = node is JsonObject patch && patch.ContainsKey("folder") && !patch.ContainsKey("fileAction");
            var outcome = LegacyOutcome(condition, node, current?.LegacyOutcome(condition));
            var shown = shownOutcomes?[condition] is { } shownNode ? LegacyOutcome(condition, shownNode) : current?.LegacyOutcome(condition);
            if (!hasOutcomes || current is not null && (outcome != shown || recordingFolderPatched)
                && settings.OutcomeRule(condition) == current.OutcomeRule(condition))
                settings = settings with { Outcomes = settings.WithLegacy(condition, outcome, resolveDefaultFolder: true,
                    preserveUneditedMedia: hasOutcomes, shownOutcome: shown, recordingFolderPatched: current is not null && recordingFolderPatched) };
        }
        if (obs.ContainsKey("deleteReplays") && Get<bool>(obs, "deleteReplays") is var deleteReplays
            && UseLegacy(obs.ContainsKey("deleteReplaysAfterExport"), settings.DeleteReplays, deleteReplays, current?.DeleteReplays ?? false))
            // A legacy file inherits the old global cleanup behavior. A live patch of either key
            // changes only the switch, leaving explicitly configured replay actions in force.
            settings = current is null
                ? settings with { DeleteReplays = deleteReplays }
                : settings with { DeleteReplaysAfterExport = deleteReplays };

        // "rules" as read: the action rules, and in the legacy schema the save_replay rules among them.
        var rules = settings.ActionRules;
        var legacyRuleList = editLegacyRules || rules.Any(r => r?.Action == "save_replay") || legacy.Count > 0 && !obs.ContainsKey("replayTriggers");
        var editedLegacyRules = legacyRuleList && current is not null && !rules.SequenceEqual(current.Rules)
            && settings.ReplayTriggers.SequenceEqual(current.ReplayTriggers) && settings.RuleOrder.SequenceEqual(current.RuleOrder);
        if (!hasOutcomes || !obs.ContainsKey("replayTriggers") || editedLegacyRules)
        {
            if (rules.Any(r => r?.Action == "save_replay") || editedLegacyRules)
            {
                settings = settings with { Rules = rules };
                if (settings.ReplayTriggers.Count > 0 && (!hasOutcomes
                    || current is { ReplayTriggers.Count: 0 } && current.Replays.Enabled == settings.Replays.Enabled))
                    settings = settings with { Replays = settings.Replays with { Enabled = true } };
            }
        }
        else
            settings = settings with { ActionRules = [.. rules.Where(r => r?.Action != "save_replay")] };
        return settings;
    }

    static bool HasReplayRules(JsonObject obs) => obs["rules"] is JsonArray rules && HasReplayRules(rules);

    internal static bool HasReplayRules(JsonArray rules) => rules.Any(r => r is JsonObject o && o["action"] is JsonValue a && a.TryGetValue<string>(out var action) && action == "save_replay");

    static T? Get<T>(JsonObject obs, string key) => obs[key] is { } node ? node.Deserialize<T>(Json) : default;

    static ObsOutcome LegacyOutcome(string condition, JsonNode? node, ObsOutcome? saved = null)
    {
        if (saved is not null && node is JsonObject patch)
        {
            var merged = JsonSerializer.SerializeToNode(saved, Json)!.AsObject();
            foreach (var (key, value) in patch) merged[key] = value?.DeepClone();
            node = merged;
        }
        var outcome = node?.Deserialize<ObsOutcome>(Json) ?? new();
        if (!ObsOutcome.Handlers.Contains(outcome.Handler) || !ObsOutcome.FileActions.Contains(outcome.FileAction) || outcome.Folder is null || outcome.Shortcut is null)
            throw new InvalidDataException($"the OBS Outcome '{condition}' has an unknown handler or file action, no folder or no shortcut.");
        var shortcut = outcome.Shortcut.Trim();
        if (shortcut != "" && Hotkey.Parse(shortcut) is null)
            throw new InvalidDataException($"the OBS Outcome '{condition}' has an invalid shortcut.");
        return outcome with { Folder = outcome.Folder.Trim(), Shortcut = shortcut };
    }
}

/// <summary>Legacy: what happens with a Match Recording at the end of its Match. <see cref="Handler"/> <c>matchpulse</c>: stop the recording,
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
