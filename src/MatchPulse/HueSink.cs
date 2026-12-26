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

/// <summary>One Hue Bridge, the app key from pairing (empty until paired), its own rules and the steady light that
/// shows the Player's status during a REDSEC Match (<see cref="SteadyLightSettings"/>, off unless set) on one room or
/// zone (<see cref="SteadyGroup"/>, "0" for all lights).</summary>
public sealed record HueBridge(string Id, string Name, string Host, string AppKey = "", IReadOnlyList<HueRule>? Rules = null,
    SteadyLightSettings? Steady = null, string SteadyGroup = "0")
{
    public IReadOnlyList<HueRule> Rules { get; init; } = Rules ?? [];

    public SteadyLightSettings Steady { get; init; } = Steady ?? SteadyLightSettings.Default;

    /// <summary>The room or zone the steady light shows; "0" (all lights) unless another one is set.</summary>
    public string SteadyGroup { get; init; } = SteadyGroup ?? "0";
}

/// <summary>When <see cref="Event"/> happens, for the lights of room or zone <see cref="Group"/> ("0" = all lights):
/// <c>flash</c> shows <see cref="Color"/> with <see cref="Effect"/> for <see cref="DurationSeconds"/> and then restores the
/// lights; <c>scene</c> recalls <see cref="Scene"/>; <c>color</c> sets <see cref="Color"/> for good; <c>on</c> / <c>off</c>.
/// <see cref="Target"/> (a steady light sector's id) narrows a flash to that sector's lamps while the steady light runs in
/// its <c>sectors</c> mode; empty flashes the rule's room or zone.</summary>
public sealed record HueRule(string Id, string Event, string Action, string Group = "0", string Color = "#FF0000", string Effect = "blink",
    double DurationSeconds = 1.5, string Scene = "", string Target = "");

/// <summary>The bridge refused a request (<paramref name="Type"/> 1 = not paired, 101 = link button not pressed).</summary>
public sealed class HueException(int? type, string message) : Exception(message)
{
    public int? Type => type;
}

/// <summary>
/// Sends the matching Hue rules for each Game Event. A flash saves the state of each light first and restores it
/// afterwards in the background; a newer flash takes over the restore of the one before.
/// With a steady light (<see cref="SteadyLightSettings"/>) the bridge shows the Player's own status on one room or zone
/// (<see cref="HueBridge.SteadyGroup"/>) from the start of a REDSEC Match until its end: the flashes still run on top of
/// it and then bring that colour back, and at the end every saved light goes back to what it was before the Match.
/// Scene, colour, on and off are skipped while the steady light owns the lights. Every read and write of one bridge runs
/// after the one before, so a steady colour is never overtaken by a flash that is still working.
/// </summary>
public sealed class HueSink(HttpClient http, HueBridge bridge, Action<IEventSink, Exception?>? later = null) : IEventSink, IPlayerStateSink
{
    // Per bridge, not per sink: sinks are rebuilt on every settings change and the ▶ button makes its own, and a
    // flash that saved another flash's colours as "before" would leave the lights blinking. The same holds for the
    // lights of a running Match, which have to survive the sink they started in.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, BridgeState> Bridges = new(StringComparer.OrdinalIgnoreCase);

    sealed class BridgeState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);           // one read or write of the bridge at a time
        public readonly Dictionary<string, JsonObject> Saved = [];        // light id → its state before the Match
        public readonly Dictionary<string, JsonObject> FlashRestore = []; // light id → its state before the running flash
        public bool SavedReady;                                      // the lights were read and could come back
        public bool MatchActive;                                    // a REDSEC Match with a steady light is running
        public bool FlashRunning;                                   // a flash is on screen; a Player state is only remembered then
        public bool SteadyFlash;                                    // true when the running room flash was started by the steady light
        public int? BriefSectorsFlash;                              // flash id of an active brief sectors steady display
        public (string Color, int Brightness)? Steady;              // the colour the steady light showed last
        public int Flash;                                           // which flash may still restore
        public string SteadyGroup = "";                             // the group its lights were saved for
        public HashSet<string> SteadyLights = [];                  // the lights of that group, the colour is shown on
        // The sectors mode: the lamps the sector lights show, their last command and the sectors they belong to.
        public AreaClaims Claims = new();                          // which lamps a running sector flash holds
        public readonly Dictionary<string, string> Sent = [];     // light id → the steady command it took last, for the changes only
        public PlayerState? Player;                                // the state the sector lamps show
        public string SectorSig = "";                              // the signature of the sectors that are saved
        public HashSet<string> SectorLights = [];                 // the lamps of those sectors
        public Dictionary<string, SteadySector> SectorMap = new(StringComparer.Ordinal); // lamp id → the sector it shows now
        public SteadyLightSettings? Settings;                      // the steady settings that are current now, so a flash
                                                                   // still running ends with the colours set by then, not those of the sink it started in
    }

    public HueBridge Bridge => bridge;

    /// <summary>The address the bridge's state is kept under.</summary>
    string Key => BaseUrl(bridge.Host);

    /// <summary>The state this bridge is in, however many sinks serve it.</summary>
    BridgeState State => Bridges.GetOrAdd(Key, _ => new());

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
        // The Match ends before its own rules run, so they find the lights back to what they were before it.
        if (gameEvent.Type == "match_ended") await RestoreAsync(cancellationToken);
        if (gameEvent.Type == "match_started" && gameEvent.Data.GetValueOrDefault("game") == "redsec") await StartMatchAsync(cancellationToken);
        foreach (var rule in bridge.Rules.Where(r => ObsSettings.Matches(r.Event, gameEvent)))
            await RunAsync(rule, cancellationToken);
    }

    /// <summary>As an Event Sink that shows the Player's state: the colour of it on the steady light's group, once the
    /// lights from before the Match are saved. A partial state with no health level keeps the colour from before, while a
    /// completely unknown state (<see cref="PlayerState.IsUnknown"/>) clears the steady colour and restores the lights
    /// from before the Match (or cancels an active brief steady display). Nothing is painted while the save is missing
    /// or could not be read: the lights have to be able to come back.</summary>
    Task IPlayerStateSink.SendStateAsync(PlayerState player, CancellationToken cancellationToken) => ShowAsync(player, cancellationToken);

    async Task ShowAsync(PlayerState player, CancellationToken cancellationToken)
    {
        if (bridge.Steady.Mode == "off") return;
        if (bridge.Steady.Behavior == "brief")
        {
            if (player.IsUnknown) { await CancelBriefSteadyAsync(cancellationToken); return; }
            await PreviewSteadyAsync(player, bridge.Steady.DisplaySeconds, cancellationToken, withChangeFlash: bridge.Steady.FlashOnChange, steadyOwned: true);
            return;
        }
        if (bridge.Steady.Mode == "sectors") { await ShowSectorsAsync(player, cancellationToken); return; }
        if (player.IsUnknown) { await ClearSteadyAsync(cancellationToken); return; }
        var steady = bridge.Steady.Show(player);
        if (steady is not { } colour) return;
        var slot = State;
        var flash = -1;
        var ended = DateTime.UtcNow;
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                if (bridge.Steady.Mode == "off" || bridge.Steady.Behavior == "brief") return;
                await SaveAsync(slot, cancellationToken);
                var changed = slot.Steady != steady;
                slot.MatchActive = true;
                slot.Steady = steady;
                // A flash on screen must not be cut short: the colour is remembered and sent when the flash ends.
                if (slot.FlashRunning) return;
                if (bridge.Steady.FlashOnChange && changed)
                {
                    flash = ++slot.Flash;
                    slot.FlashRunning = true;
                    slot.SteadyFlash = true;
                    try { await PutAsync($"groups/{bridge.SteadyGroup}/action", Colour(colour.Color, bridge.Steady.FlashEffect, colour.Brightness), cancellationToken); }
                    finally { ended = DateTime.UtcNow; }
                }
                else await PutAsync($"groups/{bridge.SteadyGroup}/action", Colour(colour.Color, "solid", colour.Brightness), cancellationToken);
            });
        }
        finally
        {
            if (flash >= 0) _ = AfterFlashAsync(slot, ended, bridge.Steady.FlashSeconds, flash);
        }
    }

    async Task ClearSteadyAsync(CancellationToken cancellationToken)
    {
        var slot = State;
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (bridge.Steady.Mode is not ("spectrum" or "health") || bridge.Steady.Behavior == "brief") return;
            if (!slot.MatchActive || slot.Steady is null) return;
            slot.Steady = null;
            if (slot.FlashRunning && slot.SteadyFlash)
            {
                slot.Flash++;
                slot.FlashRunning = false;
                slot.SteadyFlash = false;
            }
            var restore = slot.SteadyLights
                .Where(id => !slot.Claims.Holds(id) && (!slot.FlashRunning || !slot.FlashRestore.ContainsKey(id)))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            var failed = await SendBackAsync(slot.Saved, restore, cancellationToken);
            if (failed.Count > 0) throw failed[0].Error;
        });
    }

    async Task CancelBriefSteadyAsync(CancellationToken cancellationToken)
    {
        var slot = State;
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (bridge.Steady.Mode == "off" || bridge.Steady.Behavior != "brief") return;
            if (bridge.Steady.Mode == "sectors")
            {
                if (slot.BriefSectorsFlash is not { } bf) return;
                slot.BriefSectorsFlash = null;
                var areas = slot.Claims.Expired(Owner(bf));
                if (areas.Count == 0) return;
                if (!slot.Claims.Any) slot.FlashRunning = false;
                var back = areas.OrderBy(id => id, StringComparer.Ordinal).ToList();
                var failed = await SendBackAsync(slot.FlashRestore, back, cancellationToken);
                var refused = failed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var id in back) if (!refused.Contains(id)) slot.FlashRestore.Remove(id);
                if (failed.Count > 0) throw failed[0].Error;
                return;
            }
            if (!slot.FlashRunning || !slot.SteadyFlash) return;
            var currentFlash = slot.Flash;
            slot.Flash++;
            slot.SteadyFlash = false;
            List<string> ids;
            if (slot.Claims.Has(Owner(currentFlash)))
            {
                ids = [.. slot.Claims.Expired(Owner(currentFlash)).OrderBy(id => id, StringComparer.Ordinal)];
                if (!slot.Claims.Any) slot.FlashRunning = false;
            }
            else
            {
                ids = Order(slot.FlashRestore);
                slot.FlashRunning = false;
            }
            var groupFailed = await SendBackAsync(slot.FlashRestore, ids, cancellationToken);
            var groupRefused = groupFailed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids) if (!groupRefused.Contains(id)) slot.FlashRestore.Remove(id);
            if (groupFailed.Count > 0) throw groupFailed[0].Error;
        });
    }

    /// <summary>The steady light begins with the Match and saves the lights as they are for its end. A flash that is
    /// still running has saved exactly these lights already, and its save is the one the Match starts from. The light is
    /// on from the start of the Match even when the save fails: no colour is sent and no other rule changes the lights
    /// until the save could be read, which happens again with the next Player state.</summary>
    async Task StartMatchAsync(CancellationToken cancellationToken)
    {
        if (bridge.Steady.Mode == "off" || bridge.Steady.Behavior == "brief") return;
        var slot = State;
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            slot.MatchActive = true;
            slot.Steady = null; // nothing is known yet: the lights stay as they are until the first colour
            if (bridge.Steady.Mode == "sectors")
            {
                await SaveSectorsAsync(slot, cancellationToken);
                // Nothing is known yet: every sector lamp is dark from the start of the Match, except the ones a
                // running flash still holds. A lamp the save says is already off keeps its place without a command,
                // and is remembered as off, so the first state only sends what changes.
                foreach (var (lamp, _) in SectorLamps().OrderBy(p => p.Lamp, StringComparer.Ordinal))
                {
                    if (slot.Claims.Holds(lamp)) continue;
                    var off = Off();
                    var key = off.ToJsonString();
                    if (slot.Saved.TryGetValue(lamp, out var before) && (bool?)before["on"] == false) { slot.Sent[lamp] = key; continue; }
                    try
                    {
                        await PutAsync($"lights/{lamp}/state", off, cancellationToken);
                        slot.Sent[lamp] = key;
                    }
                    catch (Exception e) when (Gone(e)) { continue; } // the lamp was deleted
                    catch { slot.Sent.Clear(); throw; }              // what the lamps show is unknown from now on
                }
            }
            else await SaveAsync(slot, cancellationToken); // throws when the lights cannot be read; the Match runs on
        });
    }

    /// <summary>The lamps of the sectors, with the sector each one shows; a lamp is in one sector only, as the settings
    /// check demands.</summary>
    IEnumerable<(string Lamp, SteadySector Sector)> SectorLamps() =>
        bridge.Steady.Sectors.SelectMany(s => s.Lights.Select(l => (Lamp: l, Sector: s)));

    /// <summary>The sector steady light: every sector lamp shows the colour of its sector for the Player's state, the
    /// dark sectors are switched off, the lamps outside the sectors keep what they were, and a lamp a sector flash still
    /// holds is left to it. Only the lamps whose command changes are sent; a state that changes the sectors saves the
    /// new lamps and brings the ones that left back.</summary>
    async Task ShowSectorsAsync(PlayerState player, CancellationToken cancellationToken)
    {
        if (bridge.Steady.Behavior == "brief")
        {
            await PreviewSteadySectorsAsync(player, bridge.Steady.DisplaySeconds, cancellationToken, withChangeFlash: bridge.Steady.FlashOnChange, steadyOwned: true);
            return;
        }
        var slot = State;
        var flash = -1;
        var ended = DateTime.UtcNow;
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                var previousPlayer = slot.Player;
                await SaveSectorsAsync(slot, cancellationToken);
                slot.MatchActive = true;
                slot.Player = player;
                var flashingLamps = new List<string>();
                foreach (var (lamp, sector) in SectorLamps().OrderBy(p => p.Lamp, StringComparer.Ordinal))
                {
                    if (slot.Claims.Holds(lamp)) continue; // the flash on it brings the lamp back when it ends
                    var shown = bridge.Steady.ShowSector(sector, player);
                    var prev = previousPlayer is { } p ? bridge.Steady.ShowSector(sector, p) : null;
                    var flashThis = bridge.Steady.FlashOnChange && shown is not null && shown != prev;
                    var body = shown is { } colour ? Colour(colour.Color, flashThis ? bridge.Steady.FlashEffect : "solid", colour.Brightness) : Off();
                    var key = body.ToJsonString();
                    if (!flashThis && slot.Sent.TryGetValue(lamp, out var last) && last == key) continue; // unchanged: no command
                    try
                    {
                        await PutAsync($"lights/{lamp}/state", body, cancellationToken);
                        if (flashThis) flashingLamps.Add(lamp);
                        else slot.Sent[lamp] = key;
                    }
                    catch (Exception e) when (Gone(e)) { continue; } // the lamp was deleted during the Match
                    catch { slot.Sent.Clear(); throw; }              // what the lamps show is unknown from now on
                }
                if (flashingLamps.Count > 0)
                {
                    flash = ++slot.Flash;
                    slot.Claims.Claim(Owner(flash), flashingLamps);
                    ended = DateTime.UtcNow;
                }
            });
        }
        finally
        {
            if (flash >= 0) _ = AfterSectorFlashAsync(slot, ended, bridge.Steady.FlashSeconds, flash);
        }
    }

    /// <summary>Switches a lamp off; the dark sectors of the steady light show nothing.</summary>
    internal static JsonObject Off() => new() { ["on"] = false, ["transitiontime"] = 0, ["alert"] = "none" };

    /// <summary>Saves the lamps the sector steady light may touch: the sector lamps and the lamps of every room a rule
    /// flashes in; <see cref="HueBridge.SteadyGroup"/> is not used in this mode. When the sectors change during the
    /// Match, the new lamps are saved and the ones that left go back to what they were — except the ones a running
    /// flash still holds, which come back when the flash ends.</summary>
    async Task SaveSectorsAsync(BridgeState slot, CancellationToken cancellationToken)
    {
        var signature = string.Join("|", bridge.Steady.Sectors.OrderBy(s => s.Id, StringComparer.Ordinal)
            .Select(s => $"{s.Id}:{string.Join(",", s.Lights)}"));
        if (slot.SavedReady && slot.SectorSig == signature) return;
        HoldRoomFlash(slot); // a room flash from before a mode change stays on screen for its own time
        foreach (var (id, state) in slot.FlashRestore) slot.Saved.TryAdd(id, Copy(state));
        var lights = (await GetAsync("lights", cancellationToken)).AsObject();
        if (slot.SectorSig != "") // the sectors changed: the lamps that left still show the steady colour
        {
            var ids = SectorLamps().Select(p => p.Lamp).ToHashSet(StringComparer.Ordinal);
            var left = slot.SectorLights.Except(ids)
                .Where(id => !slot.FlashRunning || !slot.FlashRestore.ContainsKey(id))
                .OrderBy(id => id, StringComparer.Ordinal).ToList();
            await SendBackAsync(slot.Saved, left, cancellationToken);
        }
        foreach (var (lamp, _) in SectorLamps()) if (lights[lamp] is { } light) slot.Saved.TryAdd(lamp, Restorable(light["state"]));
        // Every room a rule flashes in is saved too, so its lights go back to what they were before the Match.
        foreach (var group in bridge.Rules.Where(r => r.Action == "flash").Select(r => r.Group).Distinct(StringComparer.Ordinal))
        {
            var flashed = await LightIdsAsync(group, cancellationToken);
            if (flashed is null) continue;
            foreach (var id in flashed) if (lights[id] is { } light) slot.Saved.TryAdd(id, Restorable(light["state"]));
        }
        slot.Sent.Clear();
        slot.SectorSig = signature;
        slot.SectorLights = [.. SectorLamps().Select(p => p.Lamp)];
        var map = new Dictionary<string, SteadySector>(StringComparer.Ordinal);
        foreach (var (lamp, sector) in SectorLamps()) map[lamp] = sector;
        slot.SectorMap = map; // the end of a running flash uses the sectors as they are now
        slot.Settings = bridge.Steady; // and so does the end of a running flash with the settings of the sink that saves now
        slot.SavedReady = true;
    }

    /// <summary>Saves the lights the steady light may touch: the steady group's and every group a rule flashes in. The
    /// save of a running flash comes first, so back-to-back flashes restore what was there before the first. When the
    /// steady light moves to another group during the Match, the new group's lights are saved before anything is painted
    /// on them and the lights that left go back to what they were — except the ones the running flash still holds, which
    /// stay on screen for the rest of the flash and come back when it ends. A save that could not be read is read again
    /// with the next Player state, before any colour is painted.</summary>
    async Task SaveAsync(BridgeState slot, CancellationToken cancellationToken)
    {
        if (slot.SavedReady && slot.SteadyGroup == bridge.SteadyGroup) return;
        foreach (var (id, state) in slot.FlashRestore) slot.Saved.TryAdd(id, Copy(state));
        var lights = (await GetAsync("lights", cancellationToken)).AsObject();
        var ids = await LightIdsAsync(bridge.SteadyGroup, cancellationToken)
            ?? throw new HueException(null, $"The steady light group {bridge.SteadyGroup} is not on the bridge any more.");
        if (slot.SteadyLights.Count > 0) // the group changed: these lights still show the steady colour
        {
            // A light the running flash still holds keeps the flash's time: bringing it back now would cut the flash
            // short, and the end of the flash sends it back and then shows the colour on the new group.
            var left = slot.SteadyLights.Except(ids)
                .Where(id => !slot.FlashRunning || !slot.FlashRestore.ContainsKey(id))
                .OrderBy(id => id, StringComparer.Ordinal).ToList();
            await SendBackAsync(slot.Saved, left, cancellationToken);
        }
        foreach (var id in ids) if (lights[id] is { } light) slot.Saved.TryAdd(id, Restorable(light["state"]));
        // Every room or zone a rule flashes in is saved too, so its lights go back to what they were before the Match,
        // even a light that was off; one deleted during the Match is skipped.
        foreach (var group in bridge.Rules.Where(r => r.Action == "flash").Select(r => r.Group)
                     .Where(g => g != bridge.SteadyGroup).Distinct(StringComparer.Ordinal))
        {
            var flashed = await LightIdsAsync(group, cancellationToken);
            if (flashed is null) continue;
            foreach (var id in flashed) if (lights[id] is { } light) slot.Saved.TryAdd(id, Restorable(light["state"]));
        }
        slot.SteadyGroup = bridge.SteadyGroup;
        slot.SteadyLights = ids;
        slot.SavedReady = true;
    }

    /// <summary>Ends the steady light: every saved light goes back to what it had before the Match, and a flash that is
    /// still running is reset completely, so nothing it scheduled sends anything more and the next Match is not held back
    /// by it. A light the bridge refuses stays saved, so the next restore tries it again; a light whose only save is the
    /// one of the running flash (a room added during the Match, for example) is restored from that save too, with the
    /// Match's own state winning where both have one. Only those lights keep a save: the ones that came back and the
    /// ones the bridge does not know any more leave it, so the next Match saves them the way they are then.</summary>
    async Task RestoreAsync(CancellationToken cancellationToken)
    {
        var slot = State;
        await WithGateAsync(slot, cancellationToken, async () =>
        {
            if (!slot.MatchActive) return; // no steady light: a running flash still restores its own lights
            slot.Flash++;                 // this Match takes over the restore of a flash that is still running
            slot.MatchActive = false;
            slot.Steady = null;
            slot.FlashRunning = false;
            slot.SteadyFlash = false;
            slot.BriefSectorsFlash = null;
            slot.Claims.Clear();          // the sector flashes of this Match restore nothing more
            slot.Sent.Clear();            // what the lamps took is unknown from now on
            slot.Player = null;
            // The Match's save first; a light it does not hold comes back from the running flash's save as well, so a
            // light that was off before the Match is off again even when the Match ended during the flash.
            var saved = new Dictionary<string, JsonObject>(slot.Saved);
            foreach (var (id, state) in slot.FlashRestore) saved.TryAdd(id, Copy(state));
            var failed = await SendBackAsync(saved, Order(saved), cancellationToken);
            // Only the lights the bridge refused stay saved: they are still where this Match left them, so the next
            // restore brings them back. The lights that came back and the ones the bridge dropped leave the save with
            // everything else, so the next Match reads them as they are now and does not send them back to a state the
            // user has changed since — a light switched off before this Match stays off even when another light was
            // refused on the way back.
            var refused = failed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            var kept = saved.Where(p => refused.Contains(p.Key)).ToDictionary(p => p.Key, p => Copy(p.Value));
            slot.Saved.Clear();
            slot.FlashRestore.Clear();
            foreach (var (id, state) in kept) slot.Saved[id] = state;
            slot.SavedReady = false;
            slot.SteadyGroup = "";
            slot.SteadyLights = [];
            slot.SectorSig = "";
            slot.SectorLights = [];
            slot.SectorMap = new(StringComparer.Ordinal);
            slot.Settings = null;
            if (failed.Count > 0) later?.Invoke(this, failed[0].Error);
        });
    }

    /// <summary>Called by the Event Dispatcher once this sink's queue is empty and before the sinks that take over
    /// deliver: a bridge no new sink serves with a steady light gets its lights back, so turning the plugin, the bridge
    /// or the steady light off during a Match does not leave the last colour on, whether the address is written the same
    /// way or not. A change between the sectors and another mode brings them back too, before the new mode paints.
    /// Every other settings change keeps the light as it is; one within the sectors mode hands the
    /// sector mapping over to the bridge's state, so the end of a sector flash still running uses the sectors as they
    /// are now and a lamp that left its sector comes back to the state before the Match.</summary>
    internal Task ReplacedAsync(IReadOnlyList<IEventSink> successors)
    {
        var keeps = successors.OfType<HueSink>()
            .Where(s => s.Key.Equals(Key, StringComparison.OrdinalIgnoreCase) && s.Bridge.Steady.Mode != "off" && s.Bridge.Steady.Behavior == "continuous").ToList();
        if (keeps.Count == 0) return RestoreAsync(CancellationToken.None);
        // A mode change away from or to the sectors changes which lamps show the light: they go back to what they were
        // before the Match first and a flash still running ends here, so the new mode starts from the lights of before
        // and nothing of the old one paints over it.
        if (keeps.Any(s => (s.Bridge.Steady.Mode == "sectors") != (bridge.Steady.Mode == "sectors")))
            return RestoreAsync(CancellationToken.None);
        if (keeps[0].Bridge.Steady.Mode != "sectors") return Task.CompletedTask;
        var slot = State;
        return WithGateAsync(slot, CancellationToken.None, () =>
        {
            var map = new Dictionary<string, SteadySector>(StringComparer.Ordinal);
            foreach (var (lamp, sector) in keeps[0].Bridge.Steady.Sectors.SelectMany(s => s.Lights.Select(l => (Lamp: l, Sector: s))))
                map[lamp] = sector;
            slot.SectorMap = map;
            slot.Settings = keeps[0].Bridge.Steady; // a flash still running ends with the settings that are current now
            return Task.CompletedTask;
        });
    }

    /// <summary>Asks the bridge for an app key; the link button on the bridge must have been pressed just before.</summary>
    public static async Task<string> PairAsync(HttpClient http, string host, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync(BaseUrl(host), Body(new JsonObject { ["devicetype"] = "matchpulse#windows" }), cancellationToken);
        var answer = Checked(await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken), false);
        return (string?)answer?[0]?["success"]?["username"] ?? throw new HueException(null, "The bridge sent no app key.");
    }

    /// <summary>The bridge's name, rooms and zones (with "0" for all lights), scenes and lights with their names; throws
    /// when it cannot be reached or MatchPulse is not paired.</summary>
    public static async Task<(string Name, JsonArray Rooms, JsonArray Scenes, JsonArray Lights)> TestAsync(HttpClient http, HueBridge bridge, CancellationToken cancellationToken)
    {
        var config = await http.GetFromJsonAsync<JsonObject>($"{BaseUrl(bridge.Host)}/config", cancellationToken);
        if (bridge.AppKey == "") throw new HueException(1, "Not paired yet: press the link button on the bridge, then Pair.");
        var sink = new HueSink(http, bridge);
        var groups = (await sink.GetAsync("groups", cancellationToken)).AsObject();
        var scenes = (await sink.GetAsync("scenes", cancellationToken)).AsObject();
        var lamps = (await sink.GetAsync("lights", cancellationToken)).AsObject();
        var rooms = groups.Where(g => (string?)g.Value?["type"] is "Room" or "Zone").ToDictionary(g => g.Key, g => (string?)g.Value?["name"] ?? g.Key);
        return ($"{(string?)config?["name"] ?? "Hue Bridge"} {(string?)config?["apiversion"]}".Trim(),
            new JsonArray([new JsonObject { ["id"] = "0", ["name"] = "*" }, .. rooms.OrderBy(r => r.Value).Select(r => (JsonNode)new JsonObject { ["id"] = r.Key, ["name"] = r.Value })]),
            new JsonArray([.. scenes.Where(s => (string?)s.Value?["group"] is { } g && rooms.ContainsKey(g))
                .Select(s => (Id: s.Key, Name: $"{rooms[(string)s.Value!["group"]!]} · {(string?)s.Value["name"]}"))
                .OrderBy(s => s.Name).Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["name"] = s.Name })]),
            new JsonArray([.. lamps.Select(l => (Id: l.Key, Name: (string?)l.Value?["name"] ?? l.Key))
                .OrderBy(l => l.Name).Select(l => (JsonNode)new JsonObject { ["id"] = l.Id, ["name"] = l.Name })]));
    }

    /// <summary>Runs one rule now (the plugin page's play button).</summary>
    public Task RunAsync(HueRule rule, CancellationToken cancellationToken) => rule.Action switch
    {
        "flash" => FlashAsync(rule, cancellationToken),
        "scene" when rule.Scene == "" => NoSceneAsync(cancellationToken),
        "scene" => UnlessSteadyAsync(() => PutAsync("groups/0/action", new JsonObject { ["scene"] = rule.Scene }, cancellationToken), cancellationToken),
        "color" => UnlessSteadyAsync(() => PutAsync($"groups/{rule.Group}/action", Colour(rule.Color, "solid"), cancellationToken), cancellationToken),
        "on" => UnlessSteadyAsync(() => PutAsync($"groups/{rule.Group}/action", new JsonObject { ["on"] = true }, cancellationToken), cancellationToken),
        "off" => UnlessSteadyAsync(() => PutAsync($"groups/{rule.Group}/action", new JsonObject { ["on"] = false }, cancellationToken), cancellationToken),
        _ => throw new InvalidDataException($"Unknown Hue action {rule.Action}."),
    };

    /// <summary>Sends a scene, a colour, on or off after the one before of this bridge, but only while the steady light
    /// does not own the lights of a running Match: the check and the send run together under the bridge's gate, so a
    /// Player state that arrives at the same time is never painted over.</summary>
    Task UnlessSteadyAsync(Func<Task> send, CancellationToken cancellationToken)
    {
        var slot = State;
        return WithGateAsync(slot, cancellationToken, async () =>
        {
            if (slot.MatchActive && bridge.Steady.Mode != "off" && bridge.Steady.Behavior == "continuous") return; // a scene, a colour, on or off would end the Match light for good
            await send();
        });
    }

    /// <summary>Previews the steady light for <paramref name="player"/> for <paramref name="durationSeconds"/>,
    /// restoring the previous lights (or live Match steady light) afterwards. When <paramref name="withChangeFlash"/>
    /// is true, flashes briefly with <see cref="SteadyLightSettings.FlashEffect"/> before settling to solid for the
    /// remainder of <paramref name="durationSeconds"/>.</summary>
    internal Task PreviewSteadyAsync(PlayerState player, double durationSeconds, CancellationToken cancellationToken, bool withChangeFlash = false, bool steadyOwned = false)
    {
        if (bridge.Steady.Mode == "off")
            throw new InvalidDataException("Steady light is turned off for this Hue Bridge.");
        if (bridge.Steady.Mode == "sectors")
            return PreviewSteadySectorsAsync(player, durationSeconds, cancellationToken, withChangeFlash, steadyOwned);
        var shown = bridge.Steady.Show(player);
        if (shown is not { } colour) return Task.CompletedTask;
        if (withChangeFlash && bridge.Steady.FlashSeconds > 0)
        {
            var flashSec = Math.Min(bridge.Steady.FlashSeconds, durationSeconds);
            var solidSec = Math.Max(0, durationSeconds - flashSec);
            return FlashGroupAsync(bridge.SteadyGroup, Colour(colour.Color, bridge.Steady.FlashEffect, colour.Brightness), flashSec, cancellationToken,
                solidTailSeconds: solidSec, solidTailCommand: solidSec > 0 ? Colour(colour.Color, "solid", colour.Brightness) : null, steadyOwned: steadyOwned);
        }
        return FlashGroupAsync(bridge.SteadyGroup, Colour(colour.Color, "solid", colour.Brightness), durationSeconds, cancellationToken, steadyOwned: steadyOwned);
    }

    async Task FlashAsync(HueRule rule, CancellationToken cancellationToken)
    {
        if (bridge.Steady.Mode == "sectors") { await FlashSectorsAsync(rule, cancellationToken); return; }
        await FlashGroupAsync(rule.Group, Colour(rule.Color, rule.Effect), rule.DurationSeconds, cancellationToken);
    }

    async Task FlashGroupAsync(string group, JsonObject command, double durationSeconds, CancellationToken cancellationToken,
        double solidTailSeconds = 0, JsonObject? solidTailCommand = null, bool steadyOwned = false)
    {
        var slot = State;
        var flash = -1; // stays -1 when nothing is sent, so no restore takes it for the running one
        var ended = DateTime.UtcNow; // used when the gate could not even be reached: the flash is over from now
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                var ids = await LightIdsAsync(group, cancellationToken);
                if (ids is null) return; // the room or zone was deleted: there is nothing to flash
                // Read before anything is taken over: when this fails nothing was sent, and the flash that is still
                // running keeps its lamps and ends on its own time.
                var lights = (await GetAsync("lights", cancellationToken)).AsObject();
                flash = ++slot.Flash; // this flash replaces the restore of the one before
                slot.FlashRunning = true;
                slot.SteadyFlash = steadyOwned;
                // A sector flash from before a mode change is still running: this flash takes over only the lamps it hits,
                // and each of the two ends on its own time.
                if (slot.Claims.Any) slot.Claims.Claim(Owner(flash), ids);
                // Keep the state from before the first of back-to-back flashes.
                foreach (var id in ids) if (lights[id] is { } light) slot.FlashRestore.TryAdd(id, Restorable(light["state"]));
                try { await PutAsync($"groups/{group}/action", command, cancellationToken); }
                // The flash counts from the end of the send attempt, so a slow bridge does not shorten it.
                finally { ended = DateTime.UtcNow; }
            });
        }
        // Scheduled even when reading or sending failed, so the flash is always taken over by its end.
        finally { _ = AfterFlashAsync(slot, ended, durationSeconds, flash, solidTailSeconds, group, solidTailCommand); }
    }

    async Task PreviewSteadySectorsAsync(PlayerState player, double durationSeconds, CancellationToken cancellationToken, bool withChangeFlash = false, bool steadyOwned = false)
    {
        var slot = State;
        var flash = -1;
        var ended = DateTime.UtcNow;
        var flashSec = withChangeFlash && bridge.Steady.FlashSeconds > 0 ? Math.Min(bridge.Steady.FlashSeconds, durationSeconds) : 0;
        var solidSec = Math.Max(0, durationSeconds - flashSec);
        var phase1Effect = flashSec > 0 ? bridge.Steady.FlashEffect : "solid";
        var solidTail = new List<(string Id, JsonObject Body)>();
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                var pairs = SectorLamps().OrderBy(p => p.Lamp, StringComparer.Ordinal).ToList();
                if (pairs.Count == 0) return;
                var areas = pairs.Select(p => p.Lamp).ToList();
                var lights = (await GetAsync("lights", cancellationToken)).AsObject();
                HoldRoomFlash(slot);
                flash = ++slot.Flash;
                slot.FlashRunning = true;
                slot.SteadyFlash = false;
                slot.BriefSectorsFlash = steadyOwned ? flash : null;
                slot.Sent.Clear();
                foreach (var id in areas) if (lights[id] is { } light) slot.FlashRestore.TryAdd(id, Restorable(light["state"]));
                try
                {
                    slot.Claims.Claim(Owner(flash), areas);
                    foreach (var (id, sector) in pairs)
                    {
                        var shown = bridge.Steady.ShowSector(sector, player);
                        var body = shown is { } colour ? Colour(colour.Color, phase1Effect, colour.Brightness) : Off();
                        if (shown is { } solid && flashSec > 0 && solidSec > 0)
                            solidTail.Add((id, Colour(solid.Color, "solid", solid.Brightness)));
                        await PutAsync($"lights/{id}/state", body, cancellationToken);
                    }
                }
                finally { ended = DateTime.UtcNow; }
            });
        }
        finally
        {
            if (flash >= 0)
                _ = AfterSectorFlashAsync(slot, ended, flashSec > 0 ? flashSec : durationSeconds, flash,
                    flashSec > 0 ? solidSec : 0, flashSec > 0 && solidSec > 0 ? solidTail : null);
        }
    }

    /// <summary>A flash in the sectors mode: with a target on the sector's lamps alone, without one on the rule's room
    /// as before. The lamps are held for the flash, and a newer event takes them over only where it flashes too.</summary>
    async Task FlashSectorsAsync(HueRule rule, CancellationToken cancellationToken)
    {
        var slot = State;
        var flash = -1; // stays -1 when nothing is sent, so no end is scheduled
        var ended = DateTime.UtcNow; // used when the gate could not even be reached: the flash is over from now
        try
        {
            await WithGateAsync(slot, cancellationToken, async () =>
            {
                List<string> areas;
                if (rule.Target != "")
                {
                    var sector = bridge.Steady.Sectors.FirstOrDefault(s => s.Id == rule.Target)
                        ?? throw new HueException(null, $"The rule '{rule.Id}' targets the steady light sector '{rule.Target}', which the bridge does not have.");
                    areas = [.. sector.Lights];
                }
                else
                {
                    var ids = await LightIdsAsync(rule.Group, cancellationToken);
                    if (ids is null) return; // the room or zone was deleted: there is nothing to flash
                    areas = [.. ids];
                }
                if (areas.Count == 0) return;
                var lights = (await GetAsync("lights", cancellationToken)).AsObject(); // when this fails nothing was sent, and no flash runs
                HoldRoomFlash(slot); // a room flash from before a mode change keeps the lamps this one does not hit
                flash = ++slot.Flash;
                slot.FlashRunning = true;
                slot.SteadyFlash = false;
                slot.Sent.Clear(); // the lamps of this flash take the steady state again when it ends
                // Keep the state from before the first of back-to-back flashes.
                foreach (var id in areas) if (lights[id] is { } light) slot.FlashRestore.TryAdd(id, Restorable(light["state"]));
                try
                {
                    slot.Claims.Claim(Owner(flash), areas);
                    if (rule.Target != "")
                        foreach (var id in areas) await PutAsync($"lights/{id}/state", Colour(rule.Color, rule.Effect), cancellationToken);
                    else
                        await PutAsync($"groups/{rule.Group}/action", Colour(rule.Color, rule.Effect), cancellationToken);
                }
                // The flash counts from the end of the send attempt, so a slow bridge does not shorten it.
                finally { ended = DateTime.UtcNow; }
            });
        }
        // Scheduled even when reading or sending failed, so the flash is always taken over by its end.
        finally { if (flash >= 0) _ = AfterSectorFlashAsync(slot, ended, rule.DurationSeconds, flash); }
    }

    /// <summary>The name a flash holds its lamps under.</summary>
    static string Owner(int flash) => $"s{flash}";

    /// <summary>A flash of another mode replaces the one before as a whole and holds no lamps by itself. When the
    /// sectors take over while it runs, it holds the lamps it saved, so it ends on its own time and a sector flash or a
    /// steady colour leaves them alone until then.</summary>
    static void HoldRoomFlash(BridgeState slot)
    {
        if (slot.FlashRunning && slot.FlashRestore.Count > 0 && !slot.Claims.Any) slot.Claims.Claim(Owner(slot.Flash), slot.FlashRestore.Keys);
    }

    /// <summary>When a sector flash is over: the lamps it still holds (a newer event took none of them over and the
    /// Match did not end) come back — the sector lamps to the colour that is valid by now, or dark while none is known,
    /// and the lamps without a sector by now to the state from before the Match, which wins over the flash's so a lamp
    /// that left its sector shows no steady colour. Outside a Match every lamp goes back to the flash's save. A lamp
    /// the bridge refuses stays saved, like everywhere else.</summary>
    async Task AfterSectorFlashAsync(BridgeState slot, DateTime ended, double seconds, int flash,
        double solidTailSeconds = 0, List<(string Id, JsonObject Body)>? solidTail = null)
    {
        var remaining = ended.AddSeconds(seconds) - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        if (solidTailSeconds > 0 && solidTail is { Count: > 0 })
        {
            var settled = DateTime.UtcNow;
            var keepWaiting = false;
            await WithGateAsync(slot, CancellationToken.None, async () =>
            {
                if (!slot.Claims.Has(Owner(flash))) return;
                try
                {
                    foreach (var (id, body) in solidTail)
                        await PutAsync($"lights/{id}/state", body, CancellationToken.None);
                    keepWaiting = true;
                }
                catch (Exception e) { later?.Invoke(this, e); }
                finally { settled = DateTime.UtcNow; }
            });
            if (!keepWaiting) return;
            var tailRemaining = settled.AddSeconds(solidTailSeconds) - DateTime.UtcNow;
            if (tailRemaining > TimeSpan.Zero) await Task.Delay(tailRemaining);
        }
        await WithGateAsync(slot, CancellationToken.None, () => ReleaseAsync(slot, flash));
    }

    /// <summary>Brings back the lamps a flash still holds, whatever other flashes are running on other lamps; called
    /// under the bridge's gate.</summary>
    async Task ReleaseAsync(BridgeState slot, int flash)
    {
        var areas = slot.Claims.Expired(Owner(flash));
        if (slot.BriefSectorsFlash == flash) slot.BriefSectorsFlash = null;
        if (areas.Count == 0) return; // a newer event or the Match took these lamps over
        var last = !slot.Claims.Any;
        if (last) { slot.FlashRunning = false; slot.SteadyFlash = false; } // no flash is on screen any more: a Player state is painted at once again
        // A flash from before a mode change can end in a Match whose steady light shows one colour on a room; a
        // Player state that arrived meanwhile was only remembered.
        var room = slot.MatchActive && slot.SectorSig == "" && slot.SteadyGroup != "" ? slot.Steady : null;
        try
        {
            List<string> back;
            Exception? steadyFailed = null; // one lamp that refuses its colour does not hold up the others
            if (slot.MatchActive)
            {
                // A lamp the Match's save does not hold comes into it from the flash's save.
                foreach (var id in areas) if (slot.FlashRestore.TryGetValue(id, out var state)) slot.Saved.TryAdd(id, Copy(state));
                back = [];
                var steady = slot.Settings ?? bridge.Steady; // the settings that are current now, not those of the sink the flash started in
                foreach (var id in areas.OrderBy(id => id, StringComparer.Ordinal))
                {
                    (string Color, int Brightness)? shown;
                    if (room is not null && slot.SteadyLights.Contains(id))
                    {
                        if (last) continue; // the room's colour, sent below, covers it
                        shown = room;       // the room still has a flash on other lamps: this lamp alone takes the colour
                    }
                    else if (slot.SectorSig == "" || !slot.SectorMap.TryGetValue(id, out var sector)) { back.Add(id); continue; } // it left its sector meanwhile
                    else shown = slot.Player is { } player ? steady.ShowSector(sector, player) : null;
                    var body = shown is { } colour ? Colour(colour.Color, "solid", colour.Brightness) : Off();
                    try
                    {
                        await PutAsync($"lights/{id}/state", body, CancellationToken.None);
                        slot.Sent[id] = body.ToJsonString();
                    }
                    catch (Exception e) when (Gone(e)) { slot.Saved.Remove(id); }
                    catch (Exception e) { steadyFailed ??= e; }
                }
            }
            else back = [.. areas];
            // The lamps back come from the Match's save, which won over the flash's where both hold one, so a lamp
            // that left its sector goes back to the state before the Match and shows no steady colour.
            var failed = await SendBackAsync(slot.MatchActive ? slot.Saved : slot.FlashRestore, back, CancellationToken.None);
            foreach (var id in areas) slot.FlashRestore.Remove(id);
            if (last && room is { } now)
                await PutAsync($"groups/{slot.SteadyGroup}/action", Colour(now.Color, "solid", now.Brightness), CancellationToken.None);
            later?.Invoke(this, steadyFailed ?? (failed.Count > 0 ? failed[0].Error : null));
        }
        catch (Exception e)
        {
            later?.Invoke(this, e);
        }
    }

    /// <summary>A scene rule without a selected scene. While the steady light owns the lights of a running Match it is
    /// skipped like every other scene, colour, on or off, so the rules that follow it for the same Event still run;
    /// outside the Match it stays the error it has always been, reported through the plugin page's play button.</summary>
    Task NoSceneAsync(CancellationToken cancellationToken)
    {
        var slot = State;
        return WithGateAsync(slot, cancellationToken, async () =>
        {
            if (slot.MatchActive && bridge.Steady.Mode != "off" && bridge.Steady.Behavior == "continuous") return; // the steady light skips it, whatever scene is missing
            throw new HueException(null, "The rule has no scene.");
        });
    }

    /// <summary>When the flash is over: the steady colour that is valid by now (a Player state that arrived during the
    /// flash was only remembered) on the steady group of the bridge's state at this moment, and without one the lights
    /// from before the flash. The flashed lights the steady light does not cover go back the way they were, also when
    /// the bridge refuses the colour of the group. A flash's save that is the only record of the lights from before the
    /// Match becomes that record either way, so a failed send does not lose it and the end of the Match or the switch-off
    /// can still bring the lights back once the bridge answers again.</summary>
    async Task AfterFlashAsync(BridgeState slot, DateTime ended, double seconds, int flash,
        double solidTailSeconds = 0, string? solidGroup = null, JsonObject? solidTailCommand = null)
    {
        var remaining = ended.AddSeconds(seconds) - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
        if (solidTailSeconds > 0 && solidGroup is not null && solidTailCommand is not null)
        {
            var settled = DateTime.UtcNow;
            var keepWaiting = false;
            await WithGateAsync(slot, CancellationToken.None, async () =>
            {
                if (flash != slot.Flash) return;
                try
                {
                    await PutAsync($"groups/{solidGroup}/action", solidTailCommand, CancellationToken.None);
                    keepWaiting = true;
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
            if (slot.Claims.Has(Owner(flash))) { await ReleaseAsync(slot, flash); return; } // it ran beside a sector flash
            if (flash != slot.Flash) return; // a newer flash, or the end of the Match, takes over
            var steady = slot.Steady;
            if (slot.MatchActive) foreach (var (id, state) in slot.FlashRestore) slot.Saved.TryAdd(id, Copy(state));
            // The Match's own save is kept; the flash's save is dropped, so its states are copied out first. A Match
            // whose own save failed takes the lights from the flash, the only record of them there is.
            var saved = slot.MatchActive && slot.Saved.Count > 0 ? slot.Saved : slot.FlashRestore.ToDictionary(p => p.Key, p => p.Value);
            var flashed = Order(slot.FlashRestore);
            slot.FlashRestore.Clear();
            slot.FlashRunning = false;
            slot.SteadyFlash = false;
            try
            {
                // The group shows the colour that is valid by now, the one the bridge's state names at this moment, so a
                // group that changed during the flash gets it; only the lights outside it are sent back one by one, also
                // when the bridge refuses the colour of the group.
                Exception? steadyFailed = null;
                if (steady is { } colour && slot.SteadyGroup != "")
                    try { await PutAsync($"groups/{slot.SteadyGroup}/action", Colour(colour.Color, "solid", colour.Brightness), CancellationToken.None); }
                    catch (Exception e) { steadyFailed = e; }
                var failed = await SendBackAsync(saved, steady is null ? flashed : flashed.Where(id => !slot.SteadyLights.Contains(id)).ToList(), CancellationToken.None);
                later?.Invoke(this, steadyFailed ?? (failed.Count > 0 ? failed[0].Error : null));
            }
            catch (Exception e)
            {
                later?.Invoke(this, e);
            }
        });
    }

    /// <summary>The lights in the order of their ids, so the lights always come back in the same order.</summary>
    static List<string> Order(Dictionary<string, JsonObject> saved) => [.. saved.Keys.OrderBy(id => id, StringComparer.Ordinal)];

    /// <summary>The saved state of a light, kept apart from the one of a flash.</summary>
    static JsonObject Copy(JsonObject state) => (JsonObject)state.DeepClone()!;

    /// <summary>Runs one read and write sequence of the bridge after the one before.</summary>
    static async Task WithGateAsync(BridgeState slot, CancellationToken cancellationToken, Func<Task> action)
    {
        await slot.Gate.WaitAsync(cancellationToken);
        try { await action(); }
        finally { slot.Gate.Release(); }
    }

    /// <summary>The lights of a room or zone, or null when the bridge no longer knows it (deleted during the Match).
    /// A bridge that is not reachable or not paired any more is not swallowed: it has to be reported.</summary>
    async Task<HashSet<string>?> LightIdsAsync(string group, CancellationToken cancellationToken)
    {
        try { return (await GetAsync($"groups/{group}", cancellationToken))["lights"]?.AsArray().Select(l => (string)l!).ToHashSet() ?? []; }
        catch (HueException e) when (Gone(e)) { return null; }
    }

    /// <summary>Sends each light back the way it was. A light the bridge refuses stays saved, so the next restore tries
    /// it again and does not hold up the others; one the bridge does not know any more is dropped.</summary>
    async Task<List<(string Id, Exception Error)>> SendBackAsync(Dictionary<string, JsonObject> saved, List<string> ids, CancellationToken cancellationToken)
    {
        List<(string, Exception)> failed = [];
        foreach (var id in ids)
        {
            if (!saved.TryGetValue(id, out var state)) continue;
            try { await PutAsync($"lights/{id}/state", state, cancellationToken); }
            catch (Exception e) when (Gone(e)) { saved.Remove(id); }
            catch (Exception e) { failed.Add((id, e)); }
        }
        return failed;
    }

    /// <summary>The light is gone from the bridge, not merely refusing: sending it back can never work again.</summary>
    static bool Gone(Exception e) => e is HueException { Type: 3 or 21 } or HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound };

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

    /// <summary>The colour as a Hue command. <paramref name="brightness"/> (1-255) is the steady light's brightness;
    /// without one the colour is shown at full brightness, as for a flash. xy carries the hue only, so the brightness
    /// has to come from here: the darker plates of the spectrum stay darker, and the dimmed dead colour stays dimmed.</summary>
    internal static JsonObject Colour(string color, string effect, int brightness = 0)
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
        // The brightest channel decides how bright a colour can get: a dark colour is dimmed the same way as the dead one.
        var bri = brightness > 0 ? (int)Math.Clamp(Math.Round(254.0 * Math.Max(c[0], Math.Max(c[1], c[2])) / 255.0 * brightness / 255.0), 1, 254) : 254;
        return new JsonObject
        {
            ["on"] = true,
            ["bri"] = bri,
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
