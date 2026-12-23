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

/// <summary>One WLED controller and its own rules.</summary>
public sealed record WledDevice(string Id, string Name, string Host, IReadOnlyList<WledRule>? Rules = null)
{
    public IReadOnlyList<WledRule> Rules { get; init; } = Rules ?? [];
}

/// <summary>When <see cref="Event"/> happens: <c>flash</c> shows <see cref="Color"/> with <see cref="Effect"/> for
/// <see cref="DurationSeconds"/> and then restores the lights; <c>preset</c> loads <see cref="Preset"/>; <c>color</c> sets
/// <see cref="Color"/> for good; <c>on</c> / <c>off</c> switch the lights.</summary>
public sealed record WledRule(string Id, string Event, string Action, string Color = "#FF0000", string Effect = "blink",
    double DurationSeconds = 1.5, int Preset = 1);

/// <summary>
/// Sends the matching WLED rules for each Game Event. A flash saves the current state first and restores it afterwards,
/// in the background, so the next Game Event is not held up; a newer flash takes over the restore of the one before.
/// </summary>
public sealed class WledSink : IEventSink
{
    static readonly Dictionary<string, int> EffectIds = new() { ["solid"] = 0, ["blink"] = 1, ["strobe"] = 23 };

    // Per controller, not per sink: sinks are rebuilt on every settings change and the ▶ button makes its own, and a
    // flash that saved another flash's colours as "before" would leave the lights blinking.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Flashing> Controllers = new(StringComparer.OrdinalIgnoreCase);

    sealed class Flashing
    {
        public WledState? Restore; // the state before the running flash
        public int Latest;         // which flash may restore
        public int Sent;           // commands sent successfully since the flash; a restore that fails is only
                                   // retried while no newer command went through
        public bool RetryPending;  // a failed restore waits for the connection and then retries once
    }

    readonly IWledTransport transport;
    readonly WledDevice device;
    readonly Action<IEventSink, Exception?>? later;
    readonly string slotKey; // the normalized address, so sinks of the same controller share a slot
    readonly HttpClient? http; // the app's client, for the direct HTTP send after a failed retry; null over the HTTP transport

    public WledSink(HttpClient http, WledDevice device, Action<IEventSink, Exception?>? later = null)
        : this(new WledHttpClient(http, device.Host), WledHttpClient.BaseUrl(device.Host), device, later, http) { }

    internal WledSink(IWledTransport transport, string slotKey, WledDevice device, Action<IEventSink, Exception?>? later = null, HttpClient? http = null)
    {
        this.transport = transport;
        this.slotKey = slotKey;
        this.device = device;
        this.later = later;
        this.http = http;
    }

    public WledDevice Device => device;

    public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
    {
        foreach (var rule in device.Rules.Where(r => ObsSettings.Matches(r.Event, gameEvent)))
            await RunAsync(rule, cancellationToken);
    }

    /// <summary>Asks the controller for its name and version; throws when it cannot be reached.</summary>
    public static async Task<string> TestAsync(HttpClient http, string host, CancellationToken cancellationToken)
    {
        var info = await new WledHttpClient(http, host).ReadInfoAsync(cancellationToken);
        return $"{(string?)info?["name"] ?? "WLED"} {(string?)info?["ver"]}".Trim();
    }

    /// <summary>Runs one rule now (the plugin page's play button).</summary>
    public Task RunAsync(WledRule rule, CancellationToken cancellationToken) => rule.Action switch
    {
        "flash" => FlashAsync(rule, cancellationToken),
        "preset" => CommandAsync(new JsonObject { ["on"] = true, ["ps"] = rule.Preset }, cancellationToken),
        "color" => CommandAsync(Solid(rule.Color, "solid"), cancellationToken),
        "on" => CommandAsync(new JsonObject { ["on"] = true }, cancellationToken),
        "off" => CommandAsync(new JsonObject { ["on"] = false }, cancellationToken),
        _ => throw new InvalidDataException($"Unknown WLED action {rule.Action}."),
    };

    /// <summary>A command that is not a flash: once it went through, a failed restore is no longer retried.</summary>
    async Task CommandAsync(JsonObject state, CancellationToken cancellationToken)
    {
        await transport.SendAsync(state, cancellationToken);
        lock (Controllers.GetOrAdd(slotKey, _ => new()))
        {
            var slot = Controllers[slotKey];
            slot.Sent++;
        }
    }

    async Task FlashAsync(WledRule rule, CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        int flash;
        bool save;
        lock (slot) { flash = ++slot.Latest; save = slot.Restore is null; slot.RetryPending = false; }
        // Scheduled first: this flash replaced the restore of the one before, even if reading or sending fails.
        var sent = new TaskCompletionSource();
        _ = Task.Run(async () =>
        {
            // From when the flash arrived: a slow answer must not let the restore overtake it.
            await sent.Task;
            await Task.Delay(TimeSpan.FromSeconds(rule.DurationSeconds));
            WledState? restore;
            int sentBefore;
            lock (slot)
            {
                if (flash != slot.Latest) return; // a newer flash restores
                restore = slot.Restore;
                sentBefore = slot.Sent;
            }
            if (restore is null) return;
            try
            {
                await transport.SendAsync(Restorable(restore), CancellationToken.None);
                lock (slot) if (flash == slot.Latest) slot.Restore = null; // a flash that started meanwhile keeps its saved state
                later?.Invoke(this, null);
            }
            catch (Exception e)
            {
                // A connection that went down keeps the saved state for one retry after the reconnect;
                // a controller that answered with an error keeps nothing (it would answer the same again).
                lock (slot)
                {
                    if (flash == slot.Latest && e is WledUnavailableException) slot.RetryPending = true;
                    else if (flash == slot.Latest) slot.Restore = null;
                }
                later?.Invoke(this, e);
                if (e is WledUnavailableException) _ = RetryRestoreAsync(slot, flash, restore, sentBefore);
            }
        });
        try
        {
            // Save the state only when no flash is running, so back-to-back kills restore what was there before the first.
            if (save)
            {
                var state = await transport.ReadStateAsync(cancellationToken);
                lock (slot) slot.Restore ??= state;
            }
            await transport.SendAsync(Solid(rule.Color, rule.Effect), cancellationToken);
            lock (slot) slot.Sent++; // the flash itself: from now on a failed restore is only retried when nothing newer went through
        }
        finally
        {
            sent.SetResult();
        }
    }

    /// <summary>A restore that failed at the connection: after the connection is up again, the saved state goes
    /// once more, but only while it is still the one to restore, no newer command went through and the device
    /// still shows the flash. With no connection to wait for (the HTTP transport, or one being disposed) the
    /// restore goes once directly over HTTP, so the lights do not stay in the flash.</summary>
    async Task RetryRestoreAsync(Flashing slot, int flash, WledState restore, int sentBefore)
    {
        var connection = transport as WledConnection;
        var body = Restorable(restore);
        try
        {
            if (connection is not null) await connection.WaitUntilUpAsync(RetryToken);
            else await Task.Delay(RetryWait);
        }
        catch (Exception) { return; } // canceled (shutdown): the saved state stays as it is
        lock (slot)
        {
            if (!slot.RetryPending || flash != slot.Latest || slot.Restore is null || slot.Sent > sentBefore) { slot.RetryPending = false; return; }
        }
        try
        {
            await transport.SendAsync(body, CancellationToken.None);
            lock (slot) if (flash == slot.Latest) slot.Restore = null;
            later?.Invoke(this, null);
        }
        catch (Exception e)
        {
            // The connection went down again (or closed the connection): the last chance is a direct HTTP send,
            // but only right away, while the device is still showing the flash.
            if (connection is not null && http is not null && e is WledUnavailableException)
                try { await new WledHttpClient(http, device.Host).SendAsync(body, CancellationToken.None); }
                catch (Exception) { return; } // the device is gone anyway; nothing more can be done
            lock (slot) if (flash == slot.Latest) slot.Restore = null;
            later?.Invoke(this, e);
        }
    }

    // The retry waits for the connection, but never forever: after this the device counts as gone.
    static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(30);
    static readonly CancellationTokenSource RetryCancellation = new();
    static CancellationToken RetryToken => RetryCancellation.Token;

    // The parts of a state that a flash changes: power, brightness and each segment's id, colours and effect.
    // Fields the state does not have are left out of the body.
    static JsonObject Restorable(WledState state)
    {
        var body = new JsonObject();
        if (state.On is { } on) body["on"] = on;
        if (state.Brightness is { } bri) body["bri"] = bri;
        body["seg"] = new JsonArray([.. state.Segments.Select(s => (JsonNode)RestorableSegment(s))]);
        return body;
    }

    static JsonObject RestorableSegment(WledSegment segment)
    {
        var o = new JsonObject();
        if (segment.Id is { } id) o["id"] = id;
        if (segment.Colors.Count > 0) o["col"] = Colors(segment.Colors);
        if (segment.Fx is { } fx) o["fx"] = fx;
        if (segment.Sx is { } sx) o["sx"] = sx;
        if (segment.Pal is { } pal) o["pal"] = pal;
        return o;
    }

    // Keeps the slot of every colour: a colour saved as missing stays a JSON null, so the valid colours
    // do not move into another slot on the controller.
    static JsonArray Colors(IReadOnlyList<IReadOnlyList<int>?> colors)
    {
        var array = new JsonArray();
        foreach (var color in colors)
        {
            if (color is null) { array.Add(null); continue; }
            var c = new JsonArray();
            foreach (var channel in color) c.Add(JsonValue.Create(channel));
            array.Add(c);
        }
        return array;
    }

    static JsonObject Solid(string color, string effect)
    {
        var c = Convert.FromHexString(color.TrimStart('#'));
        return new JsonObject
        {
            ["on"] = true,
            ["bri"] = 255,
            ["seg"] = new JsonArray(new JsonObject
            {
                ["col"] = new JsonArray(new JsonArray(c[0], c[1], c[2])),
                ["fx"] = EffectIds.GetValueOrDefault(effect),
                ["sx"] = 200,
            }),
        };
    }

    public override string ToString() => $"WLED {device.Name} ({device.Host})";
}
