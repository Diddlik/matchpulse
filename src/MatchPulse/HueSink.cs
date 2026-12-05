using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace MatchPulse;

/// <summary>Philips Hue plugin: lights behind a Hue Bridge react to Game Events through its local API (v1, <c>/api</c>).</summary>
public sealed record HueSettings(bool Enabled = false, IReadOnlyList<HueBridge>? Bridges = null)
{
    public static readonly string[] Actions = ["flash", "scene", "color", "on", "off"];
    public static readonly string[] Effects = ["solid", "blink"];

    public IReadOnlyList<HueBridge> Bridges { get; init; } = Bridges ?? [];
}

/// <summary>One Hue Bridge, the app key from pairing (empty until paired) and its own rules.</summary>
public sealed record HueBridge(string Id, string Name, string Host, string AppKey = "", IReadOnlyList<HueRule>? Rules = null)
{
    public IReadOnlyList<HueRule> Rules { get; init; } = Rules ?? [];
}

/// <summary>When <see cref="Event"/> happens, for the lights of room or zone <see cref="Group"/> ("0" = all lights):
/// <c>flash</c> shows <see cref="Color"/> with <see cref="Effect"/> for <see cref="DurationSeconds"/> and then restores the
/// lights; <c>scene</c> recalls <see cref="Scene"/>; <c>color</c> sets <see cref="Color"/> for good; <c>on</c> / <c>off</c>.</summary>
public sealed record HueRule(string Id, string Event, string Action, string Group = "0", string Color = "#FF0000", string Effect = "blink",
    double DurationSeconds = 1.5, string Scene = "");

/// <summary>The bridge refused a request (<paramref name="Type"/> 1 = not paired, 101 = link button not pressed).</summary>
public sealed class HueException(int? type, string message) : Exception(message)
{
    public int? Type => type;
}

/// <summary>
/// Sends the matching Hue rules for each Game Event. A flash saves the state of each light first and restores it
/// afterwards in the background; a newer flash takes over the restore of the one before.
/// </summary>
public sealed class HueSink(HttpClient http, HueBridge bridge, Action<IEventSink, Exception?>? later = null) : IEventSink
{
    // Per bridge, not per sink: sinks are rebuilt on every settings change and the ▶ button makes its own, and a
    // flash that saved another flash's colours as "before" would leave the lights blinking.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Flashing> Bridges = new(StringComparer.OrdinalIgnoreCase);

    sealed class Flashing
    {
        public readonly Dictionary<string, JsonObject> Restore = []; // light id → its state before the running flash
        public int Latest;                                           // which flash may restore
    }

    public HueBridge Bridge => bridge;

    /// <summary>"192.168.1.60", "http://192.168.1.60/" or "hue.local" all become "http://host/api".</summary>
    static string BaseUrl(string host)
    {
        var h = host.Trim();
        if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h[7..];
        else if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];
        return $"http://{h.Split('/')[0]}/api";
    }

    string Url(string path) => $"{BaseUrl(bridge.Host)}/{bridge.AppKey}/{path}";

    public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
    {
        foreach (var rule in bridge.Rules.Where(r => ObsSettings.Matches(r.Event, gameEvent)))
            await RunAsync(rule, cancellationToken);
    }

    /// <summary>Asks the bridge for an app key; the link button on the bridge must have been pressed just before.</summary>
    public static async Task<string> PairAsync(HttpClient http, string host, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync(BaseUrl(host), Body(new JsonObject { ["devicetype"] = "matchpulse#windows" }), cancellationToken);
        var answer = Checked(await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken), false);
        return (string?)answer?[0]?["success"]?["username"] ?? throw new HueException(null, "The bridge sent no app key.");
    }

    /// <summary>The bridge's name, rooms and zones (with "0" for all lights) and scenes; throws when it cannot be reached
    /// or MatchPulse is not paired.</summary>
    public static async Task<(string Name, JsonArray Rooms, JsonArray Scenes)> TestAsync(HttpClient http, HueBridge bridge, CancellationToken cancellationToken)
    {
        var config = await http.GetFromJsonAsync<JsonObject>($"{BaseUrl(bridge.Host)}/config", cancellationToken);
        if (bridge.AppKey == "") throw new HueException(1, "Not paired yet: press the link button on the bridge, then Pair.");
        var sink = new HueSink(http, bridge);
        var groups = (await sink.GetAsync("groups", cancellationToken)).AsObject();
        var scenes = (await sink.GetAsync("scenes", cancellationToken)).AsObject();
        var rooms = groups.Where(g => (string?)g.Value?["type"] is "Room" or "Zone").ToDictionary(g => g.Key, g => (string?)g.Value?["name"] ?? g.Key);
        return ($"{(string?)config?["name"] ?? "Hue Bridge"} {(string?)config?["apiversion"]}".Trim(),
            new JsonArray([new JsonObject { ["id"] = "0", ["name"] = "*" }, .. rooms.OrderBy(r => r.Value).Select(r => (JsonNode)new JsonObject { ["id"] = r.Key, ["name"] = r.Value })]),
            new JsonArray([.. scenes.Where(s => (string?)s.Value?["group"] is { } g && rooms.ContainsKey(g))
                .Select(s => (Id: s.Key, Name: $"{rooms[(string)s.Value!["group"]!]} · {(string?)s.Value["name"]}"))
                .OrderBy(s => s.Name).Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["name"] = s.Name })]));
    }

    /// <summary>Runs one rule now (the plugin page's play button).</summary>
    public Task RunAsync(HueRule rule, CancellationToken cancellationToken) => rule.Action switch
    {
        "flash" => FlashAsync(rule, cancellationToken),
        "scene" when rule.Scene == "" => throw new HueException(null, "The rule has no scene."),
        "scene" => PutAsync("groups/0/action", new JsonObject { ["scene"] = rule.Scene }, cancellationToken),
        "color" => PutAsync($"groups/{rule.Group}/action", Colour(rule.Color, "solid"), cancellationToken),
        "on" => PutAsync($"groups/{rule.Group}/action", new JsonObject { ["on"] = true }, cancellationToken),
        "off" => PutAsync($"groups/{rule.Group}/action", new JsonObject { ["on"] = false }, cancellationToken),
        _ => throw new InvalidDataException($"Unknown Hue action {rule.Action}."),
    };

    async Task FlashAsync(HueRule rule, CancellationToken cancellationToken)
    {
        var slot = Bridges.GetOrAdd(BaseUrl(bridge.Host), _ => new());
        int flash;
        lock (slot) flash = ++slot.Latest;
        // Scheduled first: this flash replaced the restore of the one before, even if reading or sending fails.
        var sent = new TaskCompletionSource();
        _ = Task.Run(async () =>
        {
            // From when the flash arrived: a slow answer must not let the restore overtake it.
            await sent.Task;
            await Task.Delay(TimeSpan.FromSeconds(rule.DurationSeconds));
            KeyValuePair<string, JsonObject>[] restore;
            lock (slot)
            {
                if (flash != slot.Latest) return; // a newer flash restores
                restore = [.. slot.Restore];
            }
            try
            {
                foreach (var (id, state) in restore) await PutAsync($"lights/{id}/state", state, CancellationToken.None);
                later?.Invoke(this, null);
            }
            catch (Exception e)
            {
                later?.Invoke(this, e);
            }
            finally
            {
                // A flash that started meanwhile still needs the saved states.
                lock (slot) if (flash == slot.Latest) slot.Restore.Clear();
            }
        });
        try
        {
            var ids = (await GetAsync($"groups/{rule.Group}", cancellationToken))["lights"]?.AsArray().Select(l => (string)l!).ToHashSet() ?? [];
            var lights = (await GetAsync("lights", cancellationToken)).AsObject();
            // Keep the state from before the first of back-to-back flashes.
            lock (slot)
                foreach (var (id, light) in lights.Where(l => ids.Contains(l.Key)))
                    slot.Restore.TryAdd(id, Restorable(light?["state"]));
            await PutAsync($"groups/{rule.Group}/action", Colour(rule.Color, rule.Effect), cancellationToken);
        }
        finally
        {
            sent.SetResult();
        }
    }

    // Power, brightness and colour in the light's own colour mode; on and off in the same command, so an off light
    // keeps its colour for the next time it is switched on.
    static JsonObject Restorable(JsonNode? state)
    {
        var r = new JsonObject { ["transitiontime"] = 0, ["alert"] = "none" };
        string[] keys = (string?)state?["colormode"] switch { "xy" => ["on", "bri", "xy"], "ct" => ["on", "bri", "ct"], "hs" => ["on", "bri", "hue", "sat"], _ => ["on", "bri"] };
        foreach (var key in keys)
            if (state?[key] is { } value) r[key] = value.DeepClone();
        return r;
    }

    static JsonObject Colour(string color, string effect)
    {
        var c = Convert.FromHexString(color.TrimStart('#'));
        static double Linear(byte v)
        {
            var x = v / 255.0;
            return x > 0.04045 ? Math.Pow((x + 0.055) / 1.055, 2.4) : x / 12.92;
        }
        double r = Linear(c[0]), g = Linear(c[1]), b = Linear(c[2]);
        double x = r * 0.664511 + g * 0.154324 + b * 0.162028, y = r * 0.283881 + g * 0.668433 + b * 0.047685, z = r * 0.000088 + g * 0.072310 + b * 0.986039;
        var sum = x + y + z;
        return new JsonObject
        {
            ["on"] = true,
            ["bri"] = 254,
            ["xy"] = sum == 0 ? new JsonArray(0.3127, 0.329) : new JsonArray(Math.Round(x / sum, 4), Math.Round(y / sum, 4)),
            ["transitiontime"] = 0,
            ["alert"] = effect == "blink" ? "lselect" : "none",
        };
    }

    async Task<JsonNode> GetAsync(string path, CancellationToken cancellationToken) =>
        Checked(await http.GetFromJsonAsync<JsonNode>(Url(path), cancellationToken), false) ?? new JsonObject();

    async Task PutAsync(string path, JsonObject body, CancellationToken cancellationToken)
    {
        using var response = await http.PutAsync(Url(path), Body(body), cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The Hue Bridge answered {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
        Checked(await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken), true);
    }

    // With a fixed length, as for WLED: small embedded web servers may refuse chunked bodies.
    static StringContent Body(JsonObject body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    /// <summary>The bridge answers 200 with an array of errors; error 201 (light is off) is not one when restoring.</summary>
    static JsonNode? Checked(JsonNode? answer, bool offIsFine)
    {
        if (answer is JsonArray list && list.Select(a => a?["error"]).FirstOrDefault(e => e is not null && !(offIsFine && (int?)e["type"] == 201)) is { } error)
            throw new HueException((int?)error["type"], (int?)error["type"] switch
            {
                1 => "MatchPulse is not paired with the bridge (any more): press the link button on the bridge, then Pair.",
                101 => "Press the link button on the bridge first, then Pair within 30 seconds.",
                _ => $"The Hue Bridge refused: {(string?)error["description"]}",
            });
        return answer;
    }

    public override string ToString() => $"Hue {bridge.Name} ({bridge.Host})";
}
