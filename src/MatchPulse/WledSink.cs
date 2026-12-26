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
/// <see cref="Color"/> for good; <c>on</c> / <c>off</c> switch the lights. <see cref="Target"/> (a steady light sector's
/// id) narrows a flash to that sector while the steady light runs in its <c>sectors</c> mode; empty flashes the whole device.</summary>
public sealed record WledRule(string Id, string Event, string Action, string Color = "#FF0000", string Effect = "blink",
    double DurationSeconds = 1.5, int Preset = 1, string Target = "");

/// <summary>
/// Sends the matching WLED rules for each Game Event. A flash saves the current state first and restores it afterwards,
/// in the background, so the next Game Event is not held up; a newer flash takes over the restore of the one before.
/// With a steady light (<see cref="SteadyLightSettings"/>) the controller shows the Player's own status from the start
/// of a REDSEC Match until its end: the flashes still run on top of it and then bring that colour back, and at the end
/// the lights go back to what they were before the Match. Every read and write of one controller runs after the one
/// before, so a steady colour is never overtaken by a flash that is still working.
/// </summary>
public sealed class WledSink : IEventSink, IPlayerStateSink
{
    static readonly Dictionary<string, int> EffectIds = new() { ["solid"] = 0, ["blink"] = 1, ["strobe"] = 23 };

    // Per controller, not per sink: sinks are rebuilt on every settings change and the ▶ button makes its own, and a
    // flash that saved another flash's colours as "before" would leave the lights blinking. The same holds for the
    // lights of a running Match, which have to survive the sink they started in.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ControllerState> Controllers = new(StringComparer.OrdinalIgnoreCase);

    sealed class ControllerState
    {
        public readonly SemaphoreSlim Gate = new(1, 1); // one read or write of the controller at a time
        public JsonObject? Saved;                       // the lights before the Match
        public JsonObject? FlashRestore;               // the lights before the running flash
        public bool MatchActive;                       // a REDSEC Match with a steady light is running
        public bool FlashRunning;                      // a flash is on screen; a Player state is only remembered then
        public bool SteadyFlash;                       // true when the running whole-light flash was started by the steady light
        public string? BriefSectorsOwner;              // TempSegs owner key of an active brief sectors steady display
        public (string Color, int Brightness)? Steady; // the colour the steady light showed last
        public int Flash;                              // which flash may still restore
        public int Sent;                               // whole-light commands that went through; an older flash only restores while this stands still
        // The sectors mode: the sector layout written on the controller and the Player state it shows.
        public AreaClaims Claims = new();                          // which segments a running sector flash holds
        public string Layout = "";                                 // the signature of the layout written
        public List<(int Id, SteadySector? Sector)> LayoutSegs = []; // the segments of that layout
        public readonly HashSet<int> MatchSegs = [];               // every segment id a layout of this Match may have left on the
                                                                   // controller, also one whose POST failed; the Match's end removes them all
        public PlayerState? Player;                                // the state the layout shows
        public SteadyLightSettings? Settings;                      // the steady settings that are current now, so a flash
                                                                   // still running ends with the colours set by then, not those of the sink it started in
        // The temporary segments of the sector flashes outside a Match, with the owning flash key and the LEDs each
        // covers (0-based, stop exclusive). Single source of truth for preview ownership: the owner is a counter, not
        // the segment's id, so a later flash may reuse an id an earlier one gave up without being deleted by it.
        public readonly Dictionary<int, (string Owner, int From, int Stop)> TempSegs = [];
        public int TempSeq;
        public int? TempRestoreSent; // slot.Sent when an outside-match sector preview saved slot.FlashRestore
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
        // The Match ends before its own rules run, so they find the lights back to what they were before it.
        if (gameEvent.Type == "match_ended") await RestoreAsync(cancellationToken);
        if (gameEvent.Type == "match_started" && gameEvent.Data.GetValueOrDefault("game") == "redsec") await StartMatchAsync(cancellationToken);
        foreach (var rule in device.Rules.Where(r => ObsSettings.Matches(r.Event, gameEvent)))
            await RunAsync(rule, cancellationToken);
    }

    /// <summary>As an Event Sink that shows the Player's state: the colour of it, once the lights from before the Match
    /// are saved. A Match without a <c>match_started</c> this sink saw (one that was running when the sink was built,
    /// for example) starts here. A partial state with no health level keeps the colour from before, while a completely
    /// unknown state (<see cref="PlayerState.IsUnknown"/>) clears the steady colour and restores the lights from before
    /// the Match (or cancels an active brief steady display). Nothing is painted while the save is missing or could not
    /// be read: the lights have to be able to come back.</summary>
    Task IPlayerStateSink.SendStateAsync(PlayerState player, CancellationToken cancellationToken) => ShowAsync(player, cancellationToken);

    async Task ShowAsync(PlayerState player, CancellationToken cancellationToken)
    {
        if (device.Steady.Mode == "off") return;
        if (device.Steady.Behavior == "brief")
        {
            if (player.IsUnknown) { await CancelBriefSteadyAsync(cancellationToken); return; }
            await PreviewSteadyAsync(player, device.Steady.DisplaySeconds, cancellationToken, withChangeFlash: device.Steady.FlashOnChange, steadyOwned: true);
            return;
        }
        if (device.Steady.Mode == "sectors") { await ShowSectorsAsync(player, cancellationToken); return; }
        if (player.IsUnknown) { await ClearSteadyAsync(cancellationToken); return; }
        var steady = device.Steady.Show(player);
        if (steady is not { } colour) return;
        var (color, brightness) = colour;
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        var flash = 0;
        var sent = 0;
        var loss = 0;
        var ended = DateTime.UtcNow;
        var effect = device.Steady.FlashEffect;
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                if (device.Steady.Mode == "off" || device.Steady.Behavior == "brief") return;
                await SaveAsync(slot, cancellationToken);
                var changed = slot.Steady != steady;
                slot.MatchActive = true;
                slot.Steady = steady;
                // A flash on screen must not be cut short: the colour is remembered and sent when the flash ends.
                if (slot.FlashRunning) return;
                if (device.Steady.FlashOnChange && changed)
                {
                    loss = transport is WledConnection connection ? connection.ConnectionLossGeneration : 0;
                    void Claim()
                    {
                        slot.FlashRunning = true;
                        slot.SteadyFlash = true;
                        slot.TempRestoreSent = null;
                        flash = ++slot.Flash;
                        sent = ++slot.Sent;
                    }
                    try { await SendLightsAsync(Solid(color, effect, brightness), Claim, cancellationToken); }
                    finally { ended = DateTime.UtcNow; }
                }
                else await SendLightsAsync(Solid(color, "solid", brightness), () => TakeOver(slot), cancellationToken);
            });
        }
        finally
        {
            if (flash > 0)
                _ = Task.Run(() => AfterFlashAsync(slot, ended, device.Steady.FlashSeconds, (color, effect, brightness), flash, sent, loss));
        }
    }

    async Task ClearSteadyAsync(CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (device.Steady.Mode is not ("spectrum" or "health") || device.Steady.Behavior == "brief") return;
            if (!slot.MatchActive || slot.Steady is null) return;
            slot.Steady = null;
            // A non-steady rule flash on screen must not be cut short: it restores slot.Saved when it ends.
            if (slot.FlashRunning && !slot.SteadyFlash) return;
            if (slot.Saved is not { } saved)
            {
                if (slot.FlashRunning && slot.SteadyFlash) TakeOver(slot);
                return;
            }
            // Keep slot.MatchActive = true and slot.Saved intact for later confirmed states and match_ended.
            await SendLightsAsync(saved, () => TakeOver(slot), cancellationToken);
        });
    }

    async Task CancelBriefSteadyAsync(CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (device.Steady.Mode == "off" || device.Steady.Behavior != "brief") return;
            if (device.Steady.Mode == "sectors")
            {
                if (slot.BriefSectorsOwner is not { } owner) return;
                var ids = slot.TempSegs.Where(p => p.Value.Owner == owner).Select(p => p.Key).OrderBy(id => id).ToList();
                foreach (var id in ids)
                {
                    await SendBackAsync(WithSeg(new JsonObject { ["id"] = id, ["stop"] = 0 }), cancellationToken);
                    slot.TempSegs.Remove(id);
                }
                if (!slot.MatchActive && slot.TempSegs.Count == 0 && slot.TempRestoreSent == slot.Sent && slot.FlashRestore is { } back)
                {
                    await SendBackAsync(back, cancellationToken);
                    slot.FlashRestore = null;
                    slot.TempRestoreSent = null;
                }
                slot.BriefSectorsOwner = null;
                return;
            }
            if (!slot.FlashRunning || !slot.SteadyFlash) return;
            if (slot.FlashRestore is { } saved)
                await SendLightsAsync(saved, () => TakeOver(slot), cancellationToken);
            else
                TakeOver(slot);
        });
    }

    /// <summary>The steady light begins with the Match and saves the lights as they are for its end. A flash that is
    /// still running has saved exactly these lights already, and its save is the one the Match starts from. The light is
    /// on from the start of the Match even when the save fails: no colour is sent and no other rule changes the lights
    /// until the save could be read, which happens again with the next Player state.</summary>
    async Task StartMatchAsync(CancellationToken cancellationToken)
    {
        if (device.Steady.Mode == "off" || device.Steady.Behavior == "brief") return;
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            slot.MatchActive = true;
            slot.Steady = null; // nothing is known yet: the lights stay as they are until the first colour
            if (device.Steady.Mode == "sectors")
            {
                // The whole state is saved, the sector layout is written over it; without this save the lights of
                // before the Match cannot come back. A temporary segment of a flash still running is not part of it.
                slot.Settings = device.Steady;
                await SaveFullAsync(slot, cancellationToken);
                await EnsureLayoutAsync(slot, cancellationToken); // throws when the range or the segment count does not fit
            }
            else await SaveAsync(slot, cancellationToken); // throws when the lights cannot be read; the Match runs on
        });
    }

    /// <summary>The sector steady light: every segment shows the colour of its sector for the Player's state, the LEDs
    /// outside a sector stay dark, and the segments a sector flash still holds are left to it — they get this state when
    /// the flash ends. A state that changes the sectors rebuilds the layout without saving again.</summary>
    async Task ShowSectorsAsync(PlayerState player, CancellationToken cancellationToken)
    {
        if (device.Steady.Behavior == "brief")
        {
            await PreviewSteadySectorsAsync(player, device.Steady.DisplaySeconds, cancellationToken, withChangeFlash: device.Steady.FlashOnChange, steadyOwned: true);
            return;
        }
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        var flash = -1;
        var ended = DateTime.UtcNow;
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                var previousPlayer = slot.Player;
                await SaveFullAsync(slot, cancellationToken);
                slot.MatchActive = true;
                slot.Player = player;
                slot.Settings = device.Steady;
                await EnsureLayoutAsync(slot, cancellationToken);
                if (device.Steady.FlashOnChange)
                {
                    var changed = slot.LayoutSegs
                        .Where(s => !Holds(slot, s.Id.ToString()) && s.Sector is not null)
                        .Select(s => (s.Id, Next: device.Steady.ShowSector(s.Sector!, player), Prev: previousPlayer is { } p ? device.Steady.ShowSector(s.Sector!, p) : null))
                        .Where(x => x.Next is not null && x.Next != x.Prev)
                        .ToList();
                    if (changed.Count > 0)
                    {
                        flash = ++slot.Flash;
                        slot.Claims.Claim($"s{flash}", changed.Select(c => c.Id.ToString()));
                        try
                        {
                            foreach (var (id, next, _) in changed)
                            {
                                var seg = SegmentFlash(id, next!.Value.Color, device.Steady.FlashEffect);
                                seg["bri"] = next.Value.Brightness;
                                await transport.SendAsync(WithSeg(seg), cancellationToken);
                            }
                        }
                        finally { ended = DateTime.UtcNow; }
                    }
                }
                await SendSteadyAsync(slot, cancellationToken);
            });
        }
        finally
        {
            if (flash >= 0)
                _ = AfterSectorFlashAsync(slot, ended, device.Steady.FlashSeconds, $"s{flash}", temp: false);
        }
    }

    /// <summary>Saves the whole state before the Match for the sector layout, once; a save that failed is read again
    /// with the next state or the start of the Match, before anything is written. The temporary segments of a flash
    /// that runs outside the Match are not part of the save.</summary>
    async Task SaveFullAsync(ControllerState slot, CancellationToken cancellationToken)
    {
        if (slot.Saved is not null) return;
        var state = await transport.ReadRawStateAsync(cancellationToken) as JsonObject
            ?? throw new InvalidDataException("The WLED controller sent no state.");
        if (state["seg"] is JsonArray segs)
            state["seg"] = new JsonArray([.. segs.Where(s => (int?)s?["id"] is not { } id || !slot.TempSegs.ContainsKey(id)).Select(s => s!.DeepClone())]);
        // A sector preview outside a Match may have changed power/brightness; keep its pre-preview values.
        if (slot.TempRestoreSent is not null && slot.FlashRestore is { } flashSaved)
        {
            if (flashSaved["on"] is { } on) state["on"] = on.DeepClone();
            if (flashSaved["bri"] is { } bri) state["bri"] = bri.DeepClone();
            slot.TempRestoreSent = null;
        }
        slot.Saved = state;
    }

    /// <summary>Whether a running flash holds this segment.</summary>
    static bool Holds(ControllerState slot, string area) => slot.Claims.Holds(area);

    /// <summary>Writes the sector layout: the sectors as segments with neutral values and the LEDs between and around
    /// them as dark segments, every old segment removed — all in one POST that also powers the strip on, so a strip
    /// that was off shows the steady light from the Match on and the Match's save puts it back off at its end. The
    /// layout is written once per signature; a sector that changed during the Match rebuilds it without saving again.
    /// Throws when a sector reaches beyond the LEDs or the segments would exceed the controller's segment limit — then
    /// nothing is changed.</summary>
    async Task EnsureLayoutAsync(ControllerState slot, CancellationToken cancellationToken)
    {
        var signature = string.Join("|", device.Steady.Sectors.OrderBy(s => s.Id, StringComparer.Ordinal)
            .Select(s => $"{s.Id}:{s.Role}:{s.From}:{s.To}"));
        if (slot.Layout == signature) return;
        var info = await transport.ReadInfoAsync(cancellationToken)
            ?? throw new InvalidDataException("The WLED controller sent no LED information.");
        var count = (int?)info["leds"]?["count"] ?? throw new InvalidDataException("The WLED controller sent no LED count.");
        var maxseg = (int?)info["leds"]?["maxseg"] ?? 8;
        var sectors = device.Steady.Sectors.OrderBy(s => s.From).ToList();
        foreach (var sector in sectors)
            if (sector.To > count)
                throw new InvalidDataException($"The WLED sector '{sector.Id}' reaches LED {sector.To}, but the controller has {count}.");
        var layout = new List<(int Start, int Stop, SteadySector? Sector)>();
        var cursor = 0; // the LED index the next segment starts at
        foreach (var sector in sectors)
        {
            if (sector.From - 1 > cursor) layout.Add((cursor, sector.From - 1, null)); // the gap before it
            layout.Add((sector.From - 1, sector.To, sector));
            cursor = sector.To;
        }
        if (cursor < count) layout.Add((cursor, count, null)); // the gap after the last sector
        if (layout.Count > maxseg)
            throw new InvalidDataException($"The steady light needs {layout.Count} segments, but the WLED controller allows {maxseg}.");
        var state = await transport.ReadRawStateAsync(cancellationToken) as JsonObject;
        var existing = (state?["seg"]?.AsArray() ?? []).Select(s => (int?)s?["id"] ?? 0).Distinct().OrderBy(id => id).ToList();
        var next = existing.Count > 0 ? existing.Max() + 1 : 1; // the layout's ids stay clear of the ones from before
        // Until the POST is answered with success either layout may be on the controller: LayoutSegs keeps the one
        // before, the ids of both are remembered for the Match's end, and the next state writes the layout again.
        slot.MatchSegs.UnionWith(layout.Select((_, i) => next + i));
        slot.Layout = "";
        // One POST: the segments of before go out (stop 0) and the layout comes in with it, the strip powered on.
        await transport.SendAsync(new JsonObject
        {
            ["on"] = true,
            ["seg"] = new JsonArray([
                .. existing.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["stop"] = 0 }),
                .. layout.Select((s, i) => (JsonNode)Segment(next + i, s.Start, s.Stop)),
            ]),
        }, cancellationToken);
        slot.TempSegs.Clear(); // the layout replaced every segment of before, the temporary ones of a preview with them
        slot.LayoutSegs = [.. layout.Select((s, i) => (next + i, s.Sector))];
        slot.MatchSegs.Clear();
        slot.MatchSegs.UnionWith(slot.LayoutSegs.Select(s => s.Id));
        slot.Layout = signature;
        await SendSteadyAsync(slot, cancellationToken); // the rebuilt layout shows the state that is valid by now
    }

    /// <summary>Sends every segment it may touch — the ones no running sector flash holds — the colour its sector shows
    /// for the state, or dark when the sector shows nothing.</summary>
    async Task SendSteadyAsync(ControllerState slot, CancellationToken cancellationToken)
    {
        if (slot.Player is not { } player) return;
        var steady = slot.Settings ?? device.Steady;
        foreach (var (id, sector) in slot.LayoutSegs)
        {
            if (Holds(slot, id.ToString())) continue; // the flash on it brings this segment back when it ends
            var shown = sector is null ? null : steady.ShowSector(sector, player);
            await transport.SendAsync(WithSeg(shown is { } colour
                ? SegmentColour(id, colour.Color, colour.Brightness)
                : SegmentColour(id, "#000000", 255)), cancellationToken);
        }
    }

    /// <summary>Saves the lights before the Match, once. A save that failed is read again with the next state, before
    /// any colour is painted.</summary>
    async Task SaveAsync(ControllerState slot, CancellationToken cancellationToken)
    {
        if (slot.Saved is not null) return;
        if (slot.FlashRestore is not null) slot.Saved = (JsonObject)slot.FlashRestore.DeepClone();
        else slot.Saved = Restorable(await transport.ReadStateAsync(cancellationToken)
            ?? throw new InvalidDataException("The WLED controller sent no state."));
    }

    /// <summary>Ends the steady light: the controller goes back to the lights it had before the Match, and a flash that
    /// is still running is reset completely, so nothing it scheduled sends anything more and the next Match is not held
    /// back by it. When the Match's own save is missing, a flash's save is the only record of the lights from before the
    /// Match and restores them. A save that cannot be sent stays, so the next Match does not start from the steady colour.</summary>
    async Task RestoreAsync(CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (!slot.MatchActive) return; // no steady light: a running flash still restores its own lights
            slot.Flash++;
            slot.MatchActive = false;
            slot.Steady = null;
            slot.FlashRunning = false;
            slot.SteadyFlash = false;
            slot.BriefSectorsOwner = null;
            slot.Player = null;
            slot.Claims.Clear(); // the flashes of this Match restore nothing more; the layout goes back with them
            var saved = slot.Saved ?? slot.FlashRestore;
            if (saved is null) { slot.Layout = ""; slot.LayoutSegs = []; slot.MatchSegs.Clear(); slot.Settings = null; return; }
            await SendBackAsync(saved, cancellationToken);
            // The sector segments are not part of the saved state; they are removed, and the layout of before is whole.
            // That includes the ones of a layout a failed rebuild was meant to replace.
            foreach (var id in slot.MatchSegs.Order())
                await SendBackAsync(WithSeg(new JsonObject { ["id"] = id, ["stop"] = 0 }), cancellationToken);
            slot.Layout = "";
            slot.LayoutSegs = [];
            slot.MatchSegs.Clear();
            slot.Settings = null;
            slot.Saved = null;
            slot.FlashRestore = null;
        });
    }

    /// <summary>Called by the Event Dispatcher once this sink's queue is empty and before the sinks that take over
    /// deliver: a controller no new sink serves with a steady light gets its lights back, so turning the plugin, the
    /// device or the steady light off during a Match does not leave the last colour on, whether the address is written
    /// the same way or not. Every other settings change keeps the light as it is.</summary>
    internal Task ReplacedAsync(IReadOnlyList<IEventSink> successors)
    {
        var keeps = successors.OfType<WledSink>()
            .Where(s => s.slotKey.Equals(slotKey, StringComparison.OrdinalIgnoreCase) && s.Device.Steady.Mode != "off" && s.Device.Steady.Behavior == "continuous").ToList();
        if (keeps.Count == 0) return RestoreAsync(CancellationToken.None);
        // A mode change away from or to the sectors rebuilds the way the light shows: the sector layout goes back to
        // what it was before the Match first, so the new mode starts from the lights of before.
        if (keeps.Any(s => (s.Device.Steady.Mode == "sectors") != (device.Steady.Mode == "sectors")))
            return RestoreAsync(CancellationToken.None);
        if (keeps[0].Device.Steady.Mode != "sectors") return Task.CompletedTask;
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        return WithGateAsync(slot, CancellationToken.None, () =>
        {
            slot.Settings = keeps[0].Device.Steady; // a flash still running ends with the settings that are current now
            return Task.CompletedTask;
        });
    }

    /// <summary>Asks the controller for its name and version; throws when it cannot be reached.
    /// <paramref name="onAnswer"/> runs once its answer is read, before the name and version in it are evaluated.
    /// <paramref name="onLeds"/> receives the positive <c>leds.count</c> and <c>leds.maxseg</c> values if present.</summary>
    public static async Task<string> TestAsync(HttpClient http, string host, CancellationToken cancellationToken, Action? onAnswer = null, Action<int?, int?>? onLeds = null)
    {
        var info = await new WledHttpClient(http, host).ReadInfoAsync(cancellationToken);
        onAnswer?.Invoke();
        if (onLeds is not null && info?["leds"] is JsonObject leds)
        {
            int? count = leds["count"] is JsonValue cv && cv.TryGetValue<int>(out var c) && c > 0 ? c : null;
            int? maxSeg = leds["maxseg"] is JsonValue mv && mv.TryGetValue<int>(out var m) && m > 0 ? m : null;
            onLeds(count, maxSeg);
        }
        return $"{(string?)info?["name"] ?? "WLED"} {(string?)info?["ver"]}".Trim();
    }

    /// <summary>Runs one rule now (the plugin page's play button).</summary>
    public async Task RunAsync(WledRule rule, CancellationToken cancellationToken)
    {
        switch (rule.Action)
        {
            case "flash": await FlashAsync(rule, cancellationToken).ConfigureAwait(false); break;
            case "preset": await CommandAsync(new JsonObject { ["on"] = true, ["ps"] = rule.Preset }, cancellationToken).ConfigureAwait(false); break;
            case "color": await CommandAsync(Solid(rule.Color, "solid"), cancellationToken).ConfigureAwait(false); break;
            case "on": await CommandAsync(new JsonObject { ["on"] = true }, cancellationToken).ConfigureAwait(false); break;
            case "off": await CommandAsync(new JsonObject { ["on"] = false }, cancellationToken).ConfigureAwait(false); break;
            default: throw new InvalidDataException($"Unknown WLED action {rule.Action}.");
        }
    }

    /// <summary>Sends a preset, a colour, on or off after the one before of this controller, but only while the steady
    /// light does not own the lights of a running Match: the check and the send run together under the controller's
    /// gate, so a Player state that arrives at the same time is never painted over. Once it went through, a flash from
    /// before it restores nothing any more.</summary>
    Task CommandAsync(JsonObject state, CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        return WithGateAsync(slot, cancellationToken, async () =>
        {
            if (slot.MatchActive && device.Steady.Mode != "off" && device.Steady.Behavior == "continuous") return; // a preset, a colour, on or off would end the Match light for good
            await SendLightsAsync(state, () => TakeOver(slot), cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>A whole-light command went through: the flash before it is over and restores nothing.</summary>
    static void TakeOver(ControllerState slot)
    {
        slot.Sent++;
        slot.FlashRestore = null;
        slot.FlashRunning = false;
        slot.SteadyFlash = false;
        slot.TempRestoreSent = null;
    }

    /// <summary>Sends a command for the whole light and runs <paramref name="sent"/> once it went through.</summary>
    async Task SendLightsAsync(JsonObject state, Action sent, CancellationToken cancellationToken)
    {
        if (transport is WledConnection connection)
            await connection.SendAsync(state, sent, cancellationToken).ConfigureAwait(false);
        else
        {
            await transport.SendAsync(state, cancellationToken).ConfigureAwait(false);
            sent();
        }
    }

    /// <summary>Sends what gives the lights back. When the settings closed the kept connection (the device was removed,
    /// moved or switched off), it goes over direct HTTP: the lights must not stay as MatchPulse left them.</summary>
    async Task SendBackAsync(JsonObject state, CancellationToken cancellationToken)
    {
        if (!ClosedWithHttp)
            try
            {
                await transport.SendAsync(state, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (WledUnavailableException) when (ClosedWithHttp) { } // closed while it was sending
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DirectTimeout);
        await new WledHttpClient(http!, device.Host).SendAsync(state, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>The limit of one direct request; the kept connection has its own.</summary>
    static readonly TimeSpan DirectTimeout = TimeSpan.FromSeconds(5);

    bool ClosedWithHttp => transport is WledConnection { ClosedByConfigure: true } && http is not null;

    /// <summary>Whether this flash is still the one to restore: no newer flash, no newer command and no end of the Match.</summary>
    static bool IsRestoreValid(ControllerState slot, int flash, int sent) => flash == slot.Flash && slot.Sent == sent;

    /// <summary>Previews the steady light for <paramref name="player"/> for <paramref name="durationSeconds"/>,
    /// restoring the previous lights (or live Match steady light) afterwards. When <paramref name="withChangeFlash"/>
    /// is true, flashes briefly with <see cref="SteadyLightSettings.FlashEffect"/> before settling to solid for the
    /// remainder of <paramref name="durationSeconds"/>.</summary>
    internal Task PreviewSteadyAsync(PlayerState player, double durationSeconds, CancellationToken cancellationToken, bool withChangeFlash = false, bool steadyOwned = false)
    {
        if (device.Steady.Mode == "off")
            throw new InvalidDataException("Steady light is turned off for this WLED device.");
        if (device.Steady.Mode == "sectors")
            return PreviewSteadySectorsAsync(player, durationSeconds, cancellationToken, withChangeFlash, steadyOwned);
        var shown = device.Steady.Show(player);
        if (shown is not { } colour) return Task.CompletedTask;
        if (withChangeFlash && device.Steady.FlashSeconds > 0)
        {
            var flashSec = Math.Min(device.Steady.FlashSeconds, durationSeconds);
            var solidSec = Math.Max(0, durationSeconds - flashSec);
            return FlashSolidAsync(colour.Color, device.Steady.FlashEffect, colour.Brightness, flashSec, cancellationToken, solidSec, steadyOwned);
        }
        return FlashSolidAsync(colour.Color, "solid", colour.Brightness, durationSeconds, cancellationToken, steadyOwned: steadyOwned);
    }

    async Task FlashAsync(WledRule rule, CancellationToken cancellationToken)
    {
        if (device.Steady.Mode == "sectors") { await FlashSectorsAsync(rule, cancellationToken); return; }
        await FlashSolidAsync(rule.Color, rule.Effect, 255, rule.DurationSeconds, cancellationToken).ConfigureAwait(false);
    }

    async Task FlashSolidAsync(string color, string effect, int brightness, double durationSeconds, CancellationToken cancellationToken, double solidTailSeconds = 0, bool steadyOwned = false)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        var flash = 0; // stays 0 when the flash did not become the one to restore
        var sent = 0;
        var loss = 0;
        var ended = DateTime.UtcNow;
        var expected = (Color: color, Effect: effect, Brightness: brightness);
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                // Save the state only when no flash is running, so back-to-back kills restore what was there before the first.
                JsonObject? saved = null;
                if (slot.FlashRestore is null)
                    saved = await transport.ReadStateAsync(cancellationToken).ConfigureAwait(false) is { } state ? Restorable(state) : null;
                loss = transport is WledConnection connection ? connection.ConnectionLossGeneration : 0;
                void Claim()
                {
                    slot.FlashRestore ??= saved;
                    slot.FlashRunning = true;
                    slot.SteadyFlash = steadyOwned;
                    slot.TempRestoreSent = null;
                    flash = ++slot.Flash; // this flash replaces the restore of the one before
                    sent = ++slot.Sent;
                }
                try { await SendLightsAsync(Solid(color, effect, brightness), Claim, cancellationToken).ConfigureAwait(false); }
                catch
                {
                    // A failed send never replaces the restore of a running flash. During a Match its end is scheduled all
                    // the same: the flash may have arrived without an answer, and the steady light owns the lights anyway.
                    if (slot.MatchActive) Claim();
                    throw;
                }
                // The flash counts from the end of the send attempt, so a slow controller does not shorten it.
                finally { ended = DateTime.UtcNow; }
            }).ConfigureAwait(false);
        }
        finally { if (flash > 0) _ = Task.Run(() => AfterFlashAsync(slot, ended, durationSeconds, expected, flash, sent, loss, solidTailSeconds)); }
    }

    async Task PreviewSteadySectorsAsync(PlayerState player, double durationSeconds, CancellationToken cancellationToken, bool withChangeFlash = false, bool steadyOwned = false)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        var flash = -1;
        var temp = false;
        var owner = "";
        var ended = DateTime.UtcNow;
        var flashSec = withChangeFlash && device.Steady.FlashSeconds > 0 ? Math.Min(device.Steady.FlashSeconds, durationSeconds) : 0;
        var solidSec = Math.Max(0, durationSeconds - flashSec);
        var phase1Effect = flashSec > 0 ? device.Steady.FlashEffect : "solid";
        var solidTail = new List<(int Id, string Color, int Brightness)>();
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                var sectors = device.Steady.Sectors.OrderBy(s => s.From).ToList();
                if (sectors.Count == 0)
                    throw new InvalidDataException("Steady light sectors mode needs at least one sector.");
                if (slot.MatchActive && slot.LayoutSegs.Count > 0)
                {
                    var areas = slot.LayoutSegs.Select(s => s.Id).ToList();
                    flash = ++slot.Flash;
                    slot.Claims.Claim($"s{flash}", areas.Select(id => id.ToString()));
                    try
                    {
                        foreach (var (id, sector) in slot.LayoutSegs)
                        {
                            var shown = sector is null ? null : device.Steady.ShowSector(sector, player);
                            if (shown is { } colour)
                            {
                                var seg = SegmentFlash(id, colour.Color, phase1Effect);
                                seg["bri"] = colour.Brightness;
                                if (flashSec > 0 && solidSec > 0) solidTail.Add((id, colour.Color, colour.Brightness));
                                await transport.SendAsync(WithSeg(seg), cancellationToken);
                            }
                            else await transport.SendAsync(WithSeg(SegmentColour(id, "#000000", 255)), cancellationToken);
                        }
                    }
                    finally { ended = DateTime.UtcNow; }
                }
                else
                {
                    var info = await transport.ReadInfoAsync(cancellationToken)
                        ?? throw new InvalidDataException("The WLED controller sent no LED information.");
                    var count = (int?)info["leds"]?["count"] ?? throw new InvalidDataException("The WLED controller sent no LED count.");
                    var maxseg = (int?)info["leds"]?["maxseg"] ?? 8;
                    foreach (var sector in sectors)
                        if (sector.To > count)
                            throw new InvalidDataException($"The WLED sector '{sector.Id}' reaches LED {sector.To}, but the controller has {count}.");
                    var layout = new List<(int Start, int Stop, SteadySector? Sector)>();
                    var cursor = 0;
                    foreach (var sector in sectors)
                    {
                        if (sector.From - 1 > cursor) layout.Add((cursor, sector.From - 1, null));
                        layout.Add((sector.From - 1, sector.To, sector));
                        cursor = sector.To;
                    }
                    if (cursor < count) layout.Add((cursor, count, null));
                    var state = await transport.ReadRawStateAsync(cancellationToken) as JsonObject;
                    var existing = (state?["seg"]?.AsArray() ?? []).Select(s => (int?)s?["id"] ?? 0).Distinct().ToList();
                    var giveUp = slot.TempSegs.Keys.OrderBy(id => id).ToList();
                    var needs = existing.Count - giveUp.Count + layout.Count;
                    if (needs > maxseg)
                        throw new InvalidDataException($"The steady light preview needs {needs} segments, but the WLED controller allows {maxseg} in total.");
                    if (slot.FlashRestore is null)
                    {
                        var before = new JsonObject();
                        if (state?["on"] is { } on) before["on"] = on.DeepClone();
                        if (state?["bri"] is { } bri) before["bri"] = bri.DeepClone();
                        slot.FlashRestore = before;
                    }
                    var next = existing.Count > 0 ? existing.Max() + 1 : 1;
                    owner = $"t{++slot.TempSeq}";
                    temp = true;
                    slot.TempRestoreSent = ++slot.Sent;
                    slot.BriefSectorsOwner = steadyOwned ? owner : null;
                    try
                    {
                        var segs = new JsonArray();
                        foreach (var id in giveUp)
                        {
                            segs.Add(new JsonObject { ["id"] = id, ["stop"] = 0 });
                            slot.TempSegs.Remove(id);
                        }
                        for (var i = 0; i < layout.Count; i++)
                        {
                            var id = next + i;
                            var (start, stop, sector) = layout[i];
                            var seg = Segment(id, start, stop);
                            var shown = sector is null ? null : device.Steady.ShowSector(sector, player);
                            if (shown is { } colour)
                            {
                                var c = Convert.FromHexString(colour.Color.TrimStart('#'));
                                seg["col"] = new JsonArray(new JsonArray(c[0], c[1], c[2]));
                                seg["bri"] = colour.Brightness;
                                if (flashSec > 0) seg["fx"] = EffectIds.GetValueOrDefault(phase1Effect);
                                if (flashSec > 0 && solidSec > 0) solidTail.Add((id, colour.Color, colour.Brightness));
                            }
                            segs.Add(seg);
                            slot.TempSegs[id] = (owner, start, stop);
                        }
                        await transport.SendAsync(new JsonObject
                        {
                            ["on"] = true,
                            ["bri"] = 255,
                            ["seg"] = segs,
                        }, cancellationToken);
                    }
                    finally { ended = DateTime.UtcNow; }
                }
            });
        }
        finally
        {
            if (flash >= 0 || temp)
                _ = AfterSectorFlashAsync(slot, ended, flashSec > 0 ? flashSec : durationSeconds, temp ? owner : $"s{flash}", temp,
                    flashSec > 0 ? solidSec : 0, flashSec > 0 && solidSec > 0 ? solidTail : null);
        }
    }

    /// <summary>A flash in the sectors mode: with a target on that sector's segment alone, without one on every segment
    /// of the layout including the gaps, and it takes its segments over from the flashes before it only. Outside a Match
    /// there is no layout: the flash shows as temporary segments over the ranges and is removed when it ends; it takes
    /// its LEDs over from the previews still running, so the older one does not appear again under it.</summary>
    async Task FlashSectorsAsync(WledRule rule, CancellationToken cancellationToken)
    {
        var slot = Controllers.GetOrAdd(slotKey, _ => new());
        var flash = -1; // stays -1 when nothing was sent, so no end is scheduled
        var temp = false;
        var owner = ""; // the temporary flash's own key, never reused while it may still end
        var ended = DateTime.UtcNow; // used when the gate could not even be reached: the flash is over from now
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                var targets = rule.Target == ""
                    ? device.Steady.Sectors.ToList()
                    : device.Steady.Sectors.Where(s => s.Id == rule.Target).ToList();
                if (targets.Count == 0)
                    throw new InvalidDataException($"The WLED rule '{rule.Id}' targets the steady light sector '{rule.Target}', which the device does not have.");
                if (slot.MatchActive && slot.LayoutSegs.Count > 0)
                {
                    var areas = (rule.Target == ""
                            ? slot.LayoutSegs.Select(s => s.Id)
                            : slot.LayoutSegs.Where(s => s.Sector is { } sector && targets.Contains(sector)).Select(s => s.Id))
                        .ToList();
                    if (areas.Count == 0)
                        throw new InvalidDataException($"The steady light sector '{rule.Target}' is not on the controller; the layout will be rebuilt with the next state.");
                    flash = ++slot.Flash;
                    slot.Claims.Claim($"s{flash}", areas.Select(id => id.ToString()));
                    try
                    {
                        foreach (var id in areas) await transport.SendAsync(WithSeg(SegmentFlash(id, rule.Color, rule.Effect)), cancellationToken);
                    }
                    // The flash counts from the end of the send attempt, so a slow controller does not shorten it.
                    finally { ended = DateTime.UtcNow; }
                }
                else
                {
                    // Outside a Match: temporary, unselected segments over the ranges, removed when the flash ends.
                    var info = await transport.ReadInfoAsync(cancellationToken)
                        ?? throw new InvalidDataException("The WLED controller sent no LED information.");
                    var count = (int?)info["leds"]?["count"] ?? throw new InvalidDataException("The WLED controller sent no LED count.");
                    var maxseg = (int?)info["leds"]?["maxseg"] ?? 8;
                    var state = await transport.ReadRawStateAsync(cancellationToken) as JsonObject;
                    var existing = (state?["seg"]?.AsArray() ?? []).Select(s => (int?)s?["id"] ?? 0).ToList();
                    var ranges = (rule.Target == ""
                            ? new[] { (From: 0, To: count) }
                            : targets.Select(t => (From: t.From - 1, To: t.To)).Where(r => r.To <= count)).ToList();
                    if (ranges.Count == 0) return; // every targeted sector reaches beyond the LEDs
                    // This flash takes its LEDs over from the previews still running: their segments give up the
                    // covered LEDs, whole or in parts, so the older flash does not appear again under this one when
                    // it ends. The plan is checked against the segment limit before anything is sent.
                    var giveUp = slot.TempSegs
                        .Where(p => ranges.Any(r => p.Value.From < r.To && r.From < p.Value.Stop))
                        .Select(p => (Id: p.Key, p.Value.Owner, Free: FreeOf((p.Value.From, p.Value.Stop), ranges)))
                        .OrderBy(g => g.Free.Count) // removals before splits so the controller never briefly exceeds maxseg
                        .ThenBy(g => g.Id)
                        .ToList();
                    var needs = existing.Count + ranges.Count
                        + giveUp.Sum(g => Math.Max(0, g.Free.Count - 1)) - giveUp.Count(g => g.Free.Count == 0);
                    if (needs > maxseg)
                        throw new InvalidDataException($"The flash needs {needs} segments, but the WLED controller allows {maxseg} in total.");
                    var next = existing.Count > 0 ? existing.Max() + 1 : 1;
                    owner = $"t{++slot.TempSeq}"; // this preview's own key; a segment id may be reused, the key is not
                    temp = true;
                    try
                    {
                        foreach (var (id, older, free) in giveUp)
                        {
                            if (free.Count == 0)
                            {
                                await transport.SendAsync(WithSeg(new JsonObject { ["id"] = id, ["stop"] = 0 }), cancellationToken);
                                slot.TempSegs.Remove(id);
                            }
                            else
                            {
                                // Every part keeps what the older segment showed, colour and effect among them, also
                                // the ones split off into new segments.
                                var shown = SegmentOf(state, id);
                                await transport.SendAsync(WithSeg(SplitOff(shown, id, free[0])), cancellationToken); // the older id keeps the first free range
                                slot.TempSegs[id] = (older, free[0].From, free[0].Stop);
                                for (var j = 1; j < free.Count; j++)
                                {
                                    var extra = next++;
                                    await transport.SendAsync(WithSeg(SplitOff(shown, extra, free[j])), cancellationToken);
                                    slot.TempSegs[extra] = (older, free[j].From, free[j].Stop);
                                }
                            }
                        }
                        for (var i = 0; i < ranges.Count; i++)
                        {
                            var id = next + i;
                            var seg = SegmentFlash(id, rule.Color, rule.Effect);
                            seg["start"] = ranges[i].From;
                            seg["stop"] = ranges[i].To;
                            seg["sel"] = false;
                            await transport.SendAsync(WithSeg(seg), cancellationToken);
                            slot.TempSegs[id] = (owner, ranges[i].From, ranges[i].To);
                        }
                    }
                    finally { ended = DateTime.UtcNow; }
                }
            });
        }
        // Scheduled even when reading or sending failed, so the flash is always taken over by its end.
        finally { if (flash >= 0 || temp) _ = AfterSectorFlashAsync(slot, ended, rule.DurationSeconds, temp ? owner : $"s{flash}", temp); }
    }

    /// <summary>When a sector flash is over: the temporary segments it still holds are removed, and in a Match the
    /// segments the flash still holds (a newer event took none of them over and the Match did not end) go back to the
    /// colour that is valid by now — dark when their sector shows nothing or no Player state is known yet.</summary>
    async Task AfterSectorFlashAsync(ControllerState slot, DateTime ended, double seconds, string owner, bool temp,
        double solidTailSeconds = 0, List<(int Id, string Color, int Brightness)>? solidTail = null)
    {
        var remaining = ended.AddSeconds(seconds) - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        if (solidTailSeconds > 0 && solidTail is { Count: > 0 })
        {
            var settled = DateTime.UtcNow;
            var keepWaiting = false;
            await WithGateAsync(slot, CancellationToken.None, async () =>
            {
                try
                {
                    if (temp)
                    {
                        var ids = slot.TempSegs.Where(p => p.Value.Owner == owner).Select(p => p.Key).ToHashSet();
                        if (ids.Count == 0) return;
                        foreach (var (id, color, bri) in solidTail.Where(t => ids.Contains(t.Id)))
                            await transport.SendAsync(WithSeg(SegmentColour(id, color, bri)), CancellationToken.None);
                        keepWaiting = true;
                    }
                    else if (slot.MatchActive && slot.Claims.Has(owner))
                    {
                        foreach (var (id, color, bri) in solidTail)
                            await transport.SendAsync(WithSeg(SegmentColour(id, color, bri)), CancellationToken.None);
                        keepWaiting = true;
                    }
                }
                catch (Exception e) { later?.Invoke(this, e); }
                finally { settled = DateTime.UtcNow; }
            });
            if (!keepWaiting) return;
            var tailRemaining = settled.AddSeconds(solidTailSeconds) - DateTime.UtcNow;
            if (tailRemaining > TimeSpan.Zero) await Task.Delay(tailRemaining);
        }
        await WithGateAsync(slot, CancellationToken.None, async () =>
        {
            try
            {
                if (temp)
                {
                    // Every segment the flash still owns in TempSegs goes, including any untouched split parts; a
                    // segment a newer flash already reused has another owner and stays.
                    var ids = slot.TempSegs.Where(p => p.Value.Owner == owner).Select(p => p.Key).OrderBy(id => id).ToList();
                    foreach (var id in ids)
                    {
                        await SendBackAsync(WithSeg(new JsonObject { ["id"] = id, ["stop"] = 0 }), CancellationToken.None);
                        slot.TempSegs.Remove(id);
                    }
                    if (!slot.MatchActive && slot.TempSegs.Count == 0 && slot.TempRestoreSent == slot.Sent && slot.FlashRestore is { } back)
                    {
                        await SendBackAsync(back, CancellationToken.None);
                        slot.FlashRestore = null;
                        slot.TempRestoreSent = null;
                    }
                    if (slot.BriefSectorsOwner == owner) slot.BriefSectorsOwner = null;
                    later?.Invoke(this, null);
                    return;
                }
                var areas = slot.Claims.Expired(owner);
                if (areas.Count == 0 || !slot.MatchActive) return; // a newer event or the Match took these segments over
                var steady = slot.Settings ?? device.Steady; // the settings that are current now, not those of the sink the flash started in
                foreach (var area in areas.OrderBy(a => int.Parse(a, System.Globalization.CultureInfo.InvariantCulture)))
                {
                    if (!slot.LayoutSegs.Any(s => s.Id.ToString() == area)) continue; // the layout was rebuilt while the flash ran
                    var (id, sector) = slot.LayoutSegs.First(s => s.Id.ToString() == area);
                    var current = sector is null ? null : steady.Sectors.FirstOrDefault(s => s.Id == sector.Id && s.From == sector.From && s.To == sector.To);
                    var shown = current is not null && slot.Player is { } player ? steady.ShowSector(current, player) : null;
                    await SendBackAsync(WithSeg(shown is { } colour
                        ? SegmentColour(id, colour.Color, colour.Brightness)
                        : SegmentColour(id, "#000000", 255)), CancellationToken.None);
                }
                later?.Invoke(this, null);
            }
            catch (Exception e)
            {
                later?.Invoke(this, e);
            }
        });
    }

    /// <summary>When the flash is over: the steady colour that is valid by now (a Player state that arrived during the
    /// flash was only remembered), and without one the lights from before the flash. A flash's save that is the only
    /// record of the lights from before the Match becomes that record either way, so a failed send does not lose it and
    /// the end of the Match or the switch-off can still bring the lights back once the controller answers again. When
    /// the connection was lost since the flash, the lights only come back through <see cref="RetryRestoreAsync"/>.</summary>
    async Task AfterFlashAsync(ControllerState slot, DateTime ended, double durationSeconds, (string Color, string Effect, int Brightness) expected, int flash, int sent, int loss, double solidTailSeconds = 0)
    {
        var remaining = ended.AddSeconds(durationSeconds) - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining).ConfigureAwait(false);
        var kept = transport as WledConnection;
        if (solidTailSeconds > 0)
        {
            var settled = DateTime.UtcNow;
            var keepWaiting = false;
            await WithGateAsync(slot, CancellationToken.None, async () =>
            {
                if (!IsRestoreValid(slot, flash, sent)) return;
                try
                {
                    await transport.SendAsync(Solid(expected.Color, "solid", expected.Brightness), CancellationToken.None).ConfigureAwait(false);
                    expected = (expected.Color, "solid", expected.Brightness);
                    keepWaiting = true;
                }
                catch (Exception e) { later?.Invoke(this, e); }
                finally { settled = DateTime.UtcNow; }
            }).ConfigureAwait(false);
            if (!keepWaiting) return;
            var tailRemaining = settled.AddSeconds(solidTailSeconds) - DateTime.UtcNow;
            if (tailRemaining > TimeSpan.Zero) await Task.Delay(tailRemaining).ConfigureAwait(false);
        }
        // The connection was lost since the flash (also a WebSocket drop with direct HTTP fallback): check that the
        // device still shows this flash instead of restoring blindly. The check does not wait for a command that runs.
        bool Lost() => kept is not null && kept.ConnectionLossGeneration != loss && kept.State != WledConnectionState.Disconnected;
        var retry = Lost();
        if (!retry) await WithGateAsync(slot, CancellationToken.None, async () =>
        {
            if (!IsRestoreValid(slot, flash, sent)) return; // a newer flash or command, or the end of the Match, took over
            EndFlash(slot);
            if (AfterFlash(slot) is not { } body) return;
            if (Lost()) // while it waited for the gate
            {
                retry = true;
                return;
            }
            try
            {
                if (kept is not null)
                    await kept.SendWithDeliveryCheckAsync(body, loss, () => IsRestoreValid(slot, flash, sent), CancellationToken.None).ConfigureAwait(false);
                else await transport.SendAsync(body, CancellationToken.None).ConfigureAwait(false);
                slot.FlashRestore = null;
                later?.Invoke(this, null);
            }
            catch (WledUnavailableException e) when (kept is not null)
            {
                // A connection that Configure closed is no failure to report: the checked restore goes over HTTP.
                if (!kept.ClosedByConfigure) later?.Invoke(this, e);
                retry = true; // the save stays until then, so a flash in between does not save this one's colour
            }
            catch (Exception e)
            {
                // Plain HTTP transport or an HTTP error status from the controller: no retry.
                slot.FlashRestore = null;
                later?.Invoke(this, e);
            }
        }).ConfigureAwait(false);
        if (retry) await RetryRestoreAsync(kept!, slot, flash, expected, sent).ConfigureAwait(false);
    }

    /// <summary>The flash's time is up: Player states show again, and its save becomes the Match's when that is missing.</summary>
    static void EndFlash(ControllerState slot)
    {
        if (slot.MatchActive) slot.Saved ??= slot.FlashRestore;
        slot.FlashRunning = false;
        slot.SteadyFlash = false;
    }

    /// <summary>What the lights go back to after a flash; null when nothing is known.</summary>
    static JsonObject? AfterFlash(ControllerState slot) =>
        slot.Steady is { } s ? Solid(s.Color, "solid", s.Brightness)
        : slot.MatchActive ? slot.Saved ?? slot.FlashRestore : slot.FlashRestore;

    /// <summary>A restore that failed at the connection: after the connection is up again, the lights go back
    /// once more, checked by <see cref="RestoreIfStillFlashingAsync"/>. A connection that Configure closed does
    /// not come back, so the check runs right away.</summary>
    async Task RetryRestoreAsync(WledConnection connection, ControllerState slot, int flash, (string Color, string Effect, int Brightness) expected, int sent)
    {
        try
        {
            try
            {
                await connection.WaitUntilUpAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (WledUnavailableException)
            {
                if (!connection.ClosedByConfigure) return; // the app is closing
            }
            await RestoreIfStillFlashingAsync(connection, slot, flash, expected, sent).ConfigureAwait(false);
        }
        finally
        {
            await WithGateAsync(slot, CancellationToken.None, () =>
            {
                if (IsRestoreValid(slot, flash, sent))
                {
                    EndFlash(slot);
                    slot.FlashRestore = null;
                }
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>The only way a restore goes out after the connection was lost or closed, over the kept connection
    /// and over direct HTTP alike: it reads the controller first and sends only while this flash is still the one to
    /// restore, no newer command went through and the controller still shows it (a restarted one does not). A steady
    /// light owns the lights of its Match, so its colour goes out whatever the controller shows. The read runs outside
    /// the controller's gate, so it holds no newer command up; the decision and the send run under it. When Configure
    /// closed the connection, the same steps run again over direct HTTP.</summary>
    async Task RestoreIfStillFlashingAsync(IWledTransport via, ControllerState slot, int flash, (string Color, string Effect, int Brightness) expected, int sent)
    {
        // The kept connection has its own time limits; each direct request gets one here.
        CancellationTokenSource Limit() => new(via is WledConnection ? Timeout.InfiniteTimeSpan : DirectTimeout);
        var reading = true;
        try
        {
            WledState? current;
            using (var limit = Limit()) current = await via.ReadStateAsync(limit.Token).ConfigureAwait(false);
            await WithGateAsync(slot, CancellationToken.None, async () =>
            {
                if (!IsRestoreValid(slot, flash, sent)) return;
                EndFlash(slot);
                if (AfterFlash(slot) is not { } body) return;
                if (slot.Steady is null && !MatchesFlash(current, expected)) return;
                reading = false;
                using var limit = Limit();
                if (via is WledConnection connection)
                {
                    if (!await connection.SendIfAsync(body, () => IsRestoreValid(slot, flash, sent), limit.Token).ConfigureAwait(false)) return;
                }
                else await via.SendAsync(body, limit.Token).ConfigureAwait(false);
                slot.FlashRestore = null;
                later?.Invoke(this, null);
            }).ConfigureAwait(false);
        }
        catch (Exception) when (via is WledConnection { ClosedByConfigure: true })
        {
            if (http is not null)
                await RestoreIfStillFlashingAsync(new WledHttpClient(http, device.Host), slot, flash, expected, sent).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // A read that failed on the kept connection stays quiet: the connection has logged it already.
            if (!reading || via is not WledConnection) later?.Invoke(this, e);
        }
    }

    /// <summary>Runs one read and write sequence of the controller after the one before.</summary>
    static async Task WithGateAsync(ControllerState slot, CancellationToken cancellationToken, Func<Task> action)
    {
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { slot.Gate.Release(); }
    }

    static bool MatchesFlash(WledState? current, (string Color, string Effect, int Brightness) expected)
    {
        if (current is null || current.On != true || current.Brightness != expected.Brightness || current.Segments.Count == 0)
            return false;
        var first = current.Segments[0];
        if (first.Fx != EffectIds.GetValueOrDefault(expected.Effect))
            return false;
        if (first.Colors.Count == 0 || first.Colors[0] is not { Count: >= 3 } color)
            return false;
        var rgb = Convert.FromHexString(expected.Color.TrimStart('#'));
        return color[0] == rgb[0] && color[1] == rgb[1] && color[2] == rgb[2];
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

    /// <summary>A POST that carries a single segment.</summary>
    static JsonObject WithSeg(JsonObject segment) => new() { ["seg"] = segment };

    /// <summary>The ranges left of one when the taken ones are cut out of it, in order; empty when it is fully covered.
    /// A range is 0-based with an exclusive stop, as a WLED segment.</summary>
    static List<(int From, int Stop)> FreeOf((int From, int Stop) range, List<(int From, int To)> taken)
    {
        var free = new List<(int From, int Stop)> { range };
        foreach (var (from, to) in taken)
        {
            var next = new List<(int From, int Stop)>();
            foreach (var f in free)
            {
                if (f.Stop <= from || f.From >= to) next.Add(f);   // beside the taken range
                else
                {
                    if (f.From < from) next.Add((f.From, from));   // the part before it
                    if (f.Stop > to) next.Add((to, f.Stop));       // the part after it
                }
            }
            free = next;
        }
        return free;
    }

    /// <summary>The segment with this id in a state, or null when the state does not carry it.</summary>
    static JsonObject? SegmentOf(JsonObject? state, int id) =>
        (state?["seg"]?.AsArray() ?? []).FirstOrDefault(s => (int?)s?["id"] == id)?.AsObject();

    /// <summary>A segment with new borders that carries what the one with the old borders showed — its colour and
    /// effect among them — so a part split off a preview keeps looking like the whole one did, also in a segment
    /// that is new to the controller.</summary>
    static JsonObject SplitOff(JsonObject? older, int id, (int From, int Stop) range)
    {
        var seg = older is null ? new JsonObject() : (JsonObject)older.DeepClone();
        seg["id"] = id;
        seg["start"] = range.From;
        seg["stop"] = range.Stop;
        return seg;
    }

    /// <summary>A new segment with neutral values: no grouping, spacing, offset or mirroring, full segment brightness
    /// and dark, so the steady state decides what it shows.</summary>
    static JsonObject Segment(int id, int start, int stop) => new()
    {
        ["id"] = id, ["start"] = start, ["stop"] = stop, ["grp"] = 0, ["sp"] = 0, ["of"] = 0,
        ["rev"] = false, ["mi"] = false, ["sel"] = false, ["bri"] = 255,
        ["col"] = new JsonArray(new JsonArray(0, 0, 0)), ["fx"] = 0, ["sx"] = 250,
    };

    /// <summary>The flash colour on one segment, at full segment brightness.</summary>
    static JsonObject SegmentFlash(int id, string color, string effect)
    {
        var c = Convert.FromHexString(color.TrimStart('#'));
        return new JsonObject
        {
            ["id"] = id, ["col"] = new JsonArray(new JsonArray(c[0], c[1], c[2])),
            ["fx"] = EffectIds.GetValueOrDefault(effect), ["sx"] = 200, ["bri"] = 255,
        };
    }

    /// <summary>The steady colour on one segment; its brightness dims the segment alone, so a flash in another sector
    /// stays bright.</summary>
    static JsonObject SegmentColour(int id, string color, int brightness)
    {
        var c = Convert.FromHexString(color.TrimStart('#'));
        return new JsonObject
        {
            ["id"] = id, ["col"] = new JsonArray(new JsonArray(c[0], c[1], c[2])),
            ["fx"] = 0, ["sx"] = 250, ["bri"] = brightness,
        };
    }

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

    public override string ToString() => $"WLED {device.Name} ({device.Host})";
}
