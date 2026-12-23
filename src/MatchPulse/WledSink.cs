using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MatchPulse;

/// <summary>WLED plugin: lights from WLED controllers react to Game Events through their JSON API (<c>/json/state</c>).</summary>
public sealed record WledSettings(bool Enabled = false, IReadOnlyList<WledDevice>? Devices = null)
{
    public static readonly string[] Actions = ["flash", "preset", "color", "on", "off"];
    public static readonly string[] Effects = ["solid", "blink", "strobe"];

    public IReadOnlyList<WledDevice> Devices { get; init; } = Devices ?? [];

    // Up to 0.4.1 there was one controller ("host" and "rules"); an old config loads it as the first device.
    WledDevice First => Devices.FirstOrDefault() ?? new WledDevice("wled", "WLED", "");

    [JsonPropertyName("host"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyHost { get => null; init { if (value is not null) Devices = [First with { Host = value }, .. Devices.Skip(1)]; } }

    [JsonPropertyName("rules"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WledRule>? LegacyRules { get => null; init { if (value is { Count: > 0 }) Devices = [First with { Rules = value }, .. Devices.Skip(1)]; } }
}

/// <summary>One WLED controller, its own rules and the steady light that shows the Player's status during a REDSEC
/// Match (<see cref="SteadyLightSettings"/>, off unless set).</summary>
public sealed record WledDevice(string Id, string Name, string Host, IReadOnlyList<WledRule>? Rules = null, SteadyLightSettings? Steady = null)
{
    public IReadOnlyList<WledRule> Rules { get; init; } = Rules ?? [];

    public SteadyLightSettings Steady { get; init; } = Steady ?? SteadyLightSettings.Default;
}

/// <summary>When <see cref="Event"/> happens: <c>flash</c> shows <see cref="Color"/> with <see cref="Effect"/> for
/// <see cref="DurationSeconds"/> and then restores the lights; <c>preset</c> loads <see cref="Preset"/>; <c>color</c> sets
/// <see cref="Color"/> for good; <c>on</c> / <c>off</c> switch the lights.</summary>
public sealed record WledRule(string Id, string Event, string Action, string Color = "#FF0000", string Effect = "blink",
    double DurationSeconds = 1.5, int Preset = 1);

/// <summary>
/// Sends the matching WLED rules for each Game Event. A flash saves the current state first and restores it afterwards,
/// in the background, so the next Game Event is not held up; a newer flash takes over the restore of the one before.
/// With a steady light (<see cref="SteadyLightSettings"/>) the controller shows the Player's own status from the start
/// of a REDSEC Match until its end: the flashes still run on top of it and then bring that colour back, and at the end
/// the lights go back to what they were before the Match. Every read and write of one controller runs after the one
/// before, so a steady colour is never overtaken by a flash that is still working.
/// </summary>
public sealed class WledSink(HttpClient http, WledDevice device, Action<IEventSink, Exception?>? later = null) : IEventSink, IPlayerStateSink
{
    static readonly Dictionary<string, int> EffectIds = new() { ["solid"] = 0, ["blink"] = 1, ["strobe"] = 23 };

    // Per controller, not per sink: sinks are rebuilt on every settings change and the ▶ button makes its own, and a
    // flash that saved another flash's colours as "before" would leave the lights blinking. The same holds for the
    // lights of a running Match, which have to survive the sink they started in.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ControllerState> Controllers = new(StringComparer.OrdinalIgnoreCase);

    sealed class ControllerState
    {
        public readonly SemaphoreSlim Gate = new(1, 1); // one read or write of the controller at a time
        public JsonNode? Saved;                         // the lights before the Match
        public JsonNode? FlashRestore;                 // the lights before the running flash
        public bool MatchActive;                       // a REDSEC Match with a steady light is running
        public bool FlashRunning;                      // a flash is on screen; a Player state is only remembered then
        public (string Color, int Brightness)? Steady; // the colour the steady light showed last
        public int Flash;                              // which flash may still restore
    }

    public WledDevice Device => device;

    string Url => BaseUrl(device.Host);

    /// <summary>"192.168.1.50", "http://192.168.1.50/" or "wled.local" all become "http://host/json".</summary>
    static string BaseUrl(string host)
    {
        var h = host.Trim();
        if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h[7..];
        else if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];
        return $"http://{h.Split('/')[0]}/json";
    }

    public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
    {
        // The Match ends before its own rules run, so they find the lights back to what they were before it.
        if (gameEvent.Type == "match_ended") await RestoreAsync(cancellationToken);
        if (gameEvent.Type == "match_started" && gameEvent.Data.GetValueOrDefault("game") == "redsec") await StartMatchAsync(cancellationToken);
        foreach (var rule in device.Rules.Where(r => ObsSettings.Matches(r.Event, gameEvent)))
            await RunAsync(rule, cancellationToken);
    }

    /// <summary>As an Event Sink that shows the Player's state: the colour of it, once the lights from before the Match
    /// are saved. A Match without a <c>match_started</c> this sink saw (one that was running when the sink was built,
    /// for example) starts here. A state that shows no colour keeps the one from before, and nothing is painted while
    /// the save is missing or could not be read: the lights have to be able to come back.</summary>
    Task IPlayerStateSink.SendStateAsync(PlayerState player, CancellationToken cancellationToken) => ShowAsync(player, cancellationToken);

    async Task ShowAsync(PlayerState player, CancellationToken cancellationToken)
    {
        var steady = device.Steady.Show(player);
        if (steady is not { } colour) return;
        var (color, brightness) = colour;
        var slot = Controllers.GetOrAdd(Url, _ => new());
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (device.Steady.Mode == "off") return;
            await SaveAsync(slot, cancellationToken);
            slot.MatchActive = true;
            slot.Steady = steady;
            // A flash on screen must not be cut short: the colour is remembered and sent when the flash ends.
            if (slot.FlashRunning) return;
            await PostAsync(Solid(color, "solid", brightness), cancellationToken);
        });
    }

    /// <summary>The steady light begins with the Match and saves the lights as they are for its end. A flash that is
    /// still running has saved exactly these lights already, and its save is the one the Match starts from.</summary>
    async Task StartMatchAsync(CancellationToken cancellationToken)
    {
        if (device.Steady.Mode == "off") return;
        var slot = Controllers.GetOrAdd(Url, _ => new());
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            await SaveAsync(slot, cancellationToken);
            slot.MatchActive = true;
            slot.Steady = null; // nothing is known yet: the lights stay as they are until the first colour
        });
    }

    /// <summary>Saves the lights before the Match, once. A save that failed is read again with the next state, before
    /// any colour is painted.</summary>
    async Task SaveAsync(ControllerState slot, CancellationToken cancellationToken)
    {
        if (slot.Saved is not null) return;
        if (slot.FlashRestore is not null) slot.Saved = slot.FlashRestore.DeepClone();
        else slot.Saved = Restorable(await http.GetFromJsonAsync<JsonObject>($"{Url}/state", cancellationToken));
    }

    /// <summary>Ends the steady light: the controller goes back to the lights it had before the Match, and no flash
    /// that started during it may send anything more. A save that cannot be sent stays, so the next Match does not
    /// start from the steady colour.</summary>
    async Task RestoreAsync(CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(Url, _ => new());
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (!slot.MatchActive) return; // no steady light: a running flash still restores its own lights
            slot.Flash++;
            slot.MatchActive = false;
            slot.Steady = null;
            if (slot.Saved is not { } saved) return;
            await PostAsync(saved, cancellationToken);
            slot.Saved = null;
            slot.FlashRestore = null;
        });
    }

    /// <summary>Called by the Event Dispatcher once this sink's queue is empty and before the sinks that take over
    /// deliver: a controller no new sink serves with a steady light gets its lights back, so turning the plugin, the
    /// device or the steady light off during a Match does not leave the last colour on. Every other settings change
    /// keeps the light as it is.</summary>
    internal Task ReplacedAsync(IReadOnlyList<IEventSink> successors) =>
        successors.OfType<WledSink>().Any(s => s.Url == Url && s.Device.Steady.Mode != "off")
            ? Task.CompletedTask
            : RestoreAsync(CancellationToken.None);

    /// <summary>Asks the controller for its name and version; throws when it cannot be reached.</summary>
    public static async Task<string> TestAsync(HttpClient http, string host, CancellationToken cancellationToken)
    {
        var info = await http.GetFromJsonAsync<JsonObject>($"{BaseUrl(host)}/info", cancellationToken);
        return $"{(string?)info?["name"] ?? "WLED"} {(string?)info?["ver"]}".Trim();
    }

    /// <summary>Runs one rule now (the plugin page's play button).</summary>
    public async Task RunAsync(WledRule rule, CancellationToken cancellationToken)
    {
        // The steady light owns the lights of a running Match: a preset, a colour, on or off would end it for good.
        if (rule.Action != "flash" && await ShowingAsync(cancellationToken)) return;
        switch (rule.Action)
        {
            case "flash": await FlashAsync(rule, cancellationToken); break;
            case "preset": await PostAsync(new JsonObject { ["on"] = true, ["ps"] = rule.Preset }, cancellationToken); break;
            case "color": await PostAsync(Solid(rule.Color, "solid"), cancellationToken); break;
            case "on": await PostAsync(new JsonObject { ["on"] = true }, cancellationToken); break;
            case "off": await PostAsync(new JsonObject { ["on"] = false }, cancellationToken); break;
            default: throw new InvalidDataException($"Unknown WLED action {rule.Action}.");
        }
    }

    /// <summary>Whether this controller shows the steady light of a running Match right now.</summary>
    async Task<bool> ShowingAsync(CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(Url, _ => new());
        await WithGateAsync(slot, cancellationToken, () => Task.CompletedTask);
        return slot.MatchActive && device.Steady.Mode != "off";
    }

    async Task FlashAsync(WledRule rule, CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(Url, _ => new());
        var arrived = DateTime.UtcNow; // from when the flash arrived: a slow answer must not let the restore overtake it
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            slot.Flash++;
            slot.FlashRunning = true;
            // Scheduled first: this flash replaced the restore of the one before, even if reading or sending fails.
            _ = AfterFlashAsync(slot, arrived, rule.DurationSeconds, slot.Flash);
            // Save the state only when no flash is running, so back-to-back kills restore what was there before the first.
            if (slot.FlashRestore is null)
                slot.FlashRestore = Restorable(await http.GetFromJsonAsync<JsonObject>($"{Url}/state", cancellationToken));
            await PostAsync(Solid(rule.Color, rule.Effect), cancellationToken);
        });
    }

    /// <summary>When the flash is over: the steady colour that is valid by now (a Player state that arrived during the
    /// flash was only remembered), and without one the lights from before the flash.</summary>
    async Task AfterFlashAsync(ControllerState slot, DateTime arrived, double seconds, int flash)
    {
        var remaining = arrived.AddSeconds(seconds) - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        await WithGateAsync(slot, CancellationToken.None, async () =>
        {
            if (flash != slot.Flash) return; // a newer flash, or the end of the Match, takes over
            var steady = slot.Steady;
            var restore = slot.MatchActive ? slot.Saved ?? slot.FlashRestore : slot.FlashRestore;
            slot.FlashRestore = null;
            slot.FlashRunning = false;
            JsonNode? body = steady is { } s ? Solid(s.Color, "solid", s.Brightness) : restore;
            if (body is null) return;
            try
            {
                await PostAsync(body, CancellationToken.None);
                later?.Invoke(this, null);
            }
            catch (Exception e)
            {
                later?.Invoke(this, e);
            }
        });
    }

    /// <summary>Runs one read and write sequence of the controller after the one before.</summary>
    static async Task WithGateAsync(ControllerState slot, CancellationToken cancellationToken, Func<Task> action)
    {
        await slot.Gate.WaitAsync(cancellationToken);
        try { await action(); }
        finally { slot.Gate.Release(); }
    }

    // The parts of a state that a flash changes: power, brightness, preset and each segment's colours and effect.
    static JsonNode? Restorable(JsonObject? state) => state is null ? null : new JsonObject
    {
        ["on"] = state["on"]?.DeepClone(),
        ["bri"] = state["bri"]?.DeepClone(),
        ["seg"] = new JsonArray([.. (state["seg"]?.AsArray() ?? []).Select(s => (JsonNode)new JsonObject
        {
            ["id"] = s?["id"]?.DeepClone(),
            ["col"] = s?["col"]?.DeepClone(),
            ["fx"] = s?["fx"]?.DeepClone(),
            ["sx"] = s?["sx"]?.DeepClone(),
            ["pal"] = s?["pal"]?.DeepClone(),
        })]),
    };

    static JsonObject Solid(string color, string effect, int brightness = 255)
    {
        var c = Convert.FromHexString(color.TrimStart('#'));
        return new JsonObject
        {
            ["on"] = true,
            ["bri"] = brightness,
            ["seg"] = new JsonArray(new JsonObject
            {
                ["col"] = new JsonArray(new JsonArray(c[0], c[1], c[2])),
                ["fx"] = EffectIds.GetValueOrDefault(effect),
                ["sx"] = 200,
            }),
        };
    }

    async Task PostAsync(JsonNode state, CancellationToken cancellationToken)
    {
        // With a fixed length: WLED's web server (ESP8266/ESP32) answers 400 to a chunked request body.
        using var body = new StringContent(state.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"{Url}/state", body, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"WLED answered {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
    }

    public override string ToString() => $"WLED {device.Name} ({device.Host})";
}
