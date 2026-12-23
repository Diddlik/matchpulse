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
        public WledState? Restore;            // the state before the running flash
        public int Latest;                    // which flash may restore
        public int Sent;                      // commands sent successfully; a failed restore is only retried while this stands still
        public int InFlight;                  // flashes currently reading state or sending their command
        public TaskCompletionSource? Settled; // completed when InFlight drops to zero
    }

    readonly IWledTransport transport;
    readonly WledDevice device;
    readonly Action<IEventSink, Exception?>? later;
    readonly string slotKey; // the normalized address, so sinks of the same controller share a slot
    readonly HttpClient? http; // the app's client, for the direct HTTP fallback when Configure closes a connection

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
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        void RecordSent()
        {
            lock (slot)
            {
                slot.Sent++;
                slot.Restore = null;
            }
        }
        if (transport is WledConnection connection)
            await connection.SendAsync(state, RecordSent, cancellationToken).ConfigureAwait(false);
        else
        {
            await transport.SendAsync(state, cancellationToken).ConfigureAwait(false);
            RecordSent();
        }
    }

    static bool IsRestoreValid(Flashing slot, int flash, int sentBefore)
    {
        lock (slot) return flash == slot.Latest && slot.Sent == sentBefore;
    }

    async Task FlashAsync(WledRule rule, CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        bool save;
        lock (slot)
        {
            save = slot.Restore is null;
            slot.InFlight++;
            slot.Settled ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        int flash = 0;
        int sentAfterFlash = 0;
        int lossAtFlash;
        try
        {
            // Save the state only when no flash is running, so back-to-back kills restore what was there before the first.
            WledState? savedState = null;
            if (save)
                savedState = await transport.ReadStateAsync(cancellationToken).ConfigureAwait(false);
            lossAtFlash = transport is WledConnection c ? c.ConnectionLossGeneration : 0;
            // Claim ownership only after the flash actually went out: a failed send must never replace a running
            // flash's restore or schedule an unchecked restore of its own.
            void ClaimOwnership()
            {
                lock (slot)
                {
                    if (savedState is not null) slot.Restore ??= savedState;
                    flash = ++slot.Latest;
                    sentAfterFlash = ++slot.Sent;
                }
            }
            if (transport is WledConnection connection)
                await connection.SendAsync(Solid(rule.Color, rule.Effect), ClaimOwnership, cancellationToken).ConfigureAwait(false);
            else
            {
                await transport.SendAsync(Solid(rule.Color, rule.Effect), cancellationToken).ConfigureAwait(false);
                ClaimOwnership();
            }
        }
        finally
        {
            TaskCompletionSource? settled = null;
            lock (slot)
            {
                if (--slot.InFlight == 0)
                {
                    settled = slot.Settled;
                    slot.Settled = null;
                }
            }
            settled?.TrySetResult();
        }
        _ = Task.Run(() => RestoreAfterDelayAsync(slot, flash, rule, sentAfterFlash, lossAtFlash));
    }

    async Task RestoreAfterDelayAsync(Flashing slot, int flash, WledRule rule, int sentBefore, int lossAtFlash)
    {
        await Task.Delay(TimeSpan.FromSeconds(rule.DurationSeconds)).ConfigureAwait(false);
        await WaitForInFlightFlashesAsync(slot).ConfigureAwait(false);
        WledState? restore;
        lock (slot)
        {
            if (flash != slot.Latest) return; // a newer flash restores
            if (slot.Sent != sentBefore) { slot.Restore = null; return; }
            restore = slot.Restore;
        }
        if (restore is null) return;
        var body = Restorable(restore);
        // A connection loss (including a WebSocket drop with direct HTTP fallback) happened before the timer ran
        // out: check that the device still shows this flash instead of restoring blindly.
        if (transport is WledConnection conn && conn.ConnectionLossGeneration != lossAtFlash
            && conn.State != WledConnectionState.Disconnected)
        {
            await RetryRestoreAsync(conn, slot, flash, rule, body, sentBefore).ConfigureAwait(false);
            return;
        }
        try
        {
            bool sent;
            if (transport is WledConnection connection)
                sent = await connection.SendWithDeliveryCheckAsync(body, lossAtFlash, () => IsRestoreValid(slot, flash, sentBefore), CancellationToken.None).ConfigureAwait(false);
            else
            {
                await transport.SendAsync(body, CancellationToken.None).ConfigureAwait(false);
                sent = true;
            }
            lock (slot) if (flash == slot.Latest && slot.Sent == sentBefore) slot.Restore = null;
            if (sent) later?.Invoke(this, null);
        }
        catch (WledUnavailableException e) when (transport is WledConnection connection)
        {
            if (connection.ClosedByConfigure)
            {
                await FallbackHttpRestoreAsync(slot, flash, body, sentBefore).ConfigureAwait(false);
                lock (slot) if (flash == slot.Latest && slot.Sent == sentBefore) slot.Restore = null;
                return;
            }
            bool shouldRetry;
            lock (slot)
            {
                shouldRetry = flash == slot.Latest && slot.Sent == sentBefore;
            }
            later?.Invoke(this, e);
            if (shouldRetry) _ = RetryRestoreAsync(connection, slot, flash, rule, body, sentBefore);
        }
        catch (Exception e)
        {
            // Plain HTTP transport or an HTTP error status from the controller: no retry.
            lock (slot) if (flash == slot.Latest && slot.Sent == sentBefore) slot.Restore = null;
            later?.Invoke(this, e);
        }
    }

    static async Task WaitForInFlightFlashesAsync(Flashing slot)
    {
        while (true)
        {
            Task? wait;
            lock (slot)
            {
                if (slot.InFlight == 0) return;
                wait = slot.Settled?.Task;
            }
            if (wait is null) return;
            await wait.ConfigureAwait(false);
        }
    }

    /// <summary>A restore that failed at the connection: after the connection is up again, the saved state goes
    /// once more, but only while it is still the one to restore, no newer command went through and the device
    /// still shows the flash. If the connection was removed by Configure, falls back once to direct HTTP.</summary>
    async Task RetryRestoreAsync(WledConnection connection, Flashing slot, int flash, WledRule rule, JsonObject body, int sentBefore)
    {
        try
        {
            if (connection.ClosedByConfigure)
            {
                await FallbackHttpRestoreAsync(slot, flash, body, sentBefore).ConfigureAwait(false);
                return;
            }
            try
            {
                await connection.WaitUntilUpAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (WledUnavailableException)
            {
                if (connection.ClosedByConfigure)
                    await FallbackHttpRestoreAsync(slot, flash, body, sentBefore).ConfigureAwait(false);
                return;
            }
            await WaitForInFlightFlashesAsync(slot).ConfigureAwait(false);
            lock (slot)
            {
                if (flash != slot.Latest || slot.Sent != sentBefore) return;
            }
            WledState? current;
            try
            {
                current = await connection.ReadStateAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (WledUnavailableException)
            {
                if (connection.ClosedByConfigure)
                    await FallbackHttpRestoreAsync(slot, flash, body, sentBefore).ConfigureAwait(false);
                return;
            }
            catch (Exception)
            {
                return;
            }
            await WaitForInFlightFlashesAsync(slot).ConfigureAwait(false);
            lock (slot)
            {
                if (flash != slot.Latest || slot.Sent != sentBefore) return;
            }
            if (!MatchesFlash(current, rule)) return;
            try
            {
                if (await connection.SendIfAsync(body, () => IsRestoreValid(slot, flash, sentBefore), CancellationToken.None).ConfigureAwait(false))
                    later?.Invoke(this, null);
            }
            catch (WledUnavailableException e)
            {
                if (connection.ClosedByConfigure)
                    await FallbackHttpRestoreAsync(slot, flash, body, sentBefore).ConfigureAwait(false);
                else
                    later?.Invoke(this, e);
            }
            catch (Exception e)
            {
                later?.Invoke(this, e);
            }
        }
        finally
        {
            lock (slot) if (flash == slot.Latest && slot.Sent == sentBefore) slot.Restore = null;
        }
    }

    async Task FallbackHttpRestoreAsync(Flashing slot, int flash, JsonObject body, int sentBefore)
    {
        if (http is null) return;
        lock (slot)
        {
            if (flash != slot.Latest || slot.Sent != sentBefore) return;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await new WledHttpClient(http, device.Host).SendAsync(body, timeout.Token).ConfigureAwait(false);
            later?.Invoke(this, null);
        }
        catch (Exception e)
        {
            later?.Invoke(this, e);
        }
    }

    static bool MatchesFlash(WledState? current, WledRule rule)
    {
        if (current is null || current.On != true || current.Brightness != 255 || current.Segments.Count == 0)
            return false;
        var first = current.Segments[0];
        if (first.Fx != EffectIds.GetValueOrDefault(rule.Effect))
            return false;
        if (first.Colors.Count == 0 || first.Colors[0] is not { Count: >= 3 } color)
            return false;
        var expected = Convert.FromHexString(rule.Color.TrimStart('#'));
        return color[0] == expected[0] && color[1] == expected[1] && color[2] == expected[2];
    }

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
