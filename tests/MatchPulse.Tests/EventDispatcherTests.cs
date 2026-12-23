using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatchPulse.Tests;

public class EventDispatcherTests
{
    sealed class Recorder : IEventSink
    {
        public readonly List<int> Received = [];

        public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken); // slow enough that events are still queued when the sinks are replaced
            lock (Received) Received.Add(gameEvent.Sequence);
        }
    }

    [Fact]
    public async Task Replacing_the_Event_Sinks_drops_no_Game_Event()
    {
        var before = new Recorder();
        var after = new Recorder();
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        for (var i = 1; i <= 5; i++) dispatcher.Dispatch(Kill(i));
        dispatcher.ReplaceSinks([after]);
        for (var i = 6; i <= 8; i++) dispatcher.Dispatch(Kill(i));
        await dispatcher.CompleteAsync();

        Assert.Equal([1, 2, 3, 4, 5], before.Received);
        Assert.Equal([6, 7, 8], after.Received);
    }

    // The Player State travels in the same queue as the Game Events, but only to sinks that ask for it.
    sealed class StateRecorder : IEventSink, IPlayerStateSink
    {
        public readonly List<string> Received = [];

        public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken);
            lock (Received) Received.Add($"event {gameEvent.Sequence}");
        }

        public async Task SendStateAsync(PlayerState state, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken);
            lock (Received) Received.Add(Line(state));
        }
    }

    sealed class PlainRecorder : IEventSink
    {
        public readonly List<int> Sequences = [];

        public Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            lock (Sequences) Sequences.Add(gameEvent.Sequence);
            return Task.CompletedTask;
        }
    }

    // Fails on the death, the state a light sink must not show: later states and events must still arrive.
    sealed class FailingStateSink : IEventSink, IPlayerStateSink
    {
        public readonly List<string> Received = [];

        public Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            lock (Received) Received.Add($"event {gameEvent.Sequence}");
            return Task.CompletedTask;
        }

        public Task SendStateAsync(PlayerState state, CancellationToken cancellationToken)
        {
            if (state.Dead) throw new InvalidOperationException("no light for a dead Player");
            lock (Received) Received.Add(Line(state));
            return Task.CompletedTask;
        }
    }

    static string Line(PlayerState state) => $"state {state.Plates?.ToString() ?? "-"} {state.Health ?? "-"} dead {state.Dead}";

    [Fact]
    public async Task States_and_events_reach_a_state_sink_in_the_order_they_were_set()
    {
        var sink = new StateRecorder();
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);

        dispatcher.DispatchState(State(1, "full", false));
        dispatcher.Dispatch(Kill(1));
        dispatcher.DispatchState(State(0, "middle", false));
        dispatcher.Dispatch(Kill(2));
        await dispatcher.CompleteAsync();

        Assert.Equal([Line(State(1, "full", false)), "event 1", Line(State(0, "middle", false)), "event 2"], sink.Received);
    }

    [Fact]
    public async Task A_sink_without_the_state_interface_gets_the_events_only()
    {
        var plain = new PlainRecorder();
        var stateful = new StateRecorder();
        var dispatcher = new EventDispatcher([plain, stateful], NullLogger.Instance);

        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.Dispatch(Kill(1));
        await dispatcher.CompleteAsync();

        Assert.Equal([1], plain.Sequences); // the plain sink has no way to take a state at all
        Assert.Equal([Line(State(2, "full", false)), "event 1"], stateful.Received);
    }

    [Fact]
    public async Task A_sink_taking_over_during_a_Match_gets_the_current_state_first()
    {
        var dispatcher = new EventDispatcher([new StateRecorder()], NullLogger.Instance);
        dispatcher.DispatchState(State(2, "full", false));
        var after = new StateRecorder();
        dispatcher.ReplaceSinks([after]);
        dispatcher.Dispatch(Kill(6));
        await dispatcher.CompleteAsync();

        // The state it was told on taking over comes before the event set afterwards.
        Assert.Equal([Line(State(2, "full", false)), "event 6"], after.Received);
    }

    [Fact]
    public async Task After_match_ended_a_new_sink_gets_no_old_state()
    {
        var dispatcher = new EventDispatcher([new StateRecorder()], NullLogger.Instance);
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.Dispatch(new GameEvent("match_ended", "m", 2, DateTimeOffset.Now, new Dictionary<string, string>()));
        var after = new StateRecorder();
        dispatcher.ReplaceSinks([after]);
        dispatcher.Dispatch(Kill(3));
        await dispatcher.CompleteAsync();

        Assert.Equal(["event 3"], after.Received);
    }

    [Fact]
    public async Task A_failing_state_is_reported_once_and_blocks_no_later_delivery()
    {
        var sink = new FailingStateSink();
        var failures = new List<Exception?>();
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);
        dispatcher.Delivered += (_, error) => failures.Add(error);

        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.DispatchState(State(0, "middle", true));
        dispatcher.DispatchState(State(0, "middle", false));
        dispatcher.Dispatch(Kill(1));
        await dispatcher.CompleteAsync();

        Assert.Equal([Line(State(2, "full", false)), Line(State(0, "middle", false)), "event 1"], sink.Received);
        // The failed state is reported once; the two successful states report nothing, only the event does (as always).
        Assert.Single(failures.Where(f => f is not null));
        Assert.Equal(1, failures.Count(f => f is null));
    }

    // ---------- WLED lights across a replacement of the Event Sinks ----------

    /// <summary>A WLED sink of a settings change: the controller answers, every POST is recorded. Sinks that take over
    /// can share the controller, so one test can watch all of them.</summary>
    static (WledSink Sink, WledSoundTests.Controller Controller) WledLight(string host, string mode = "spectrum", WledSoundTests.Controller? controller = null)
    {
        controller ??= new WledSoundTests.Controller(host);
        return (new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", host, [], new SteadyLightSettings { Mode = mode })), controller);
    }

    static GameEvent RedsecMatch(string type) => new(type, "m", 2, DateTimeOffset.Now, new Dictionary<string, string> { ["game"] = "redsec" });

    [Fact]
    public async Task A_WLED_sink_that_is_replaced_without_a_successor_returns_the_lights()
    {
        var host = WledSoundTests.NewHost();
        var (sink, controller) = WledLight(host);
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([]); // the plugin goes off
        await dispatcher.CompleteAsync();

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,160,40]", 80, 9)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_WLED_sink_keeps_the_lights_when_another_sink_serves_the_same_controller()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var (after, _) = WledLight(host, controller: controller);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([after]);
        await dispatcher.CompleteAsync();

        // The sink that takes over is told the state and shows it again; the light is not brought back in between.
        Assert.Equal([("[34,197,94]", 255, 0), ("[34,197,94]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Turning_the_steady_light_off_returns_the_lights()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([WledLight(host, "off").Sink]); // the same device, the steady light off
        await dispatcher.CompleteAsync();

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,160,40]", 80, 9)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_device_that_moved_to_another_address_returns_the_lights_of_the_old_one()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([WledLight(WledSoundTests.NewHost()).Sink]); // the device now has another address
        await dispatcher.CompleteAsync();

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,160,40]", 80, 9)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_settings_change_that_keeps_the_steady_light_brings_the_lights_back_not()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var (after, _) = WledLight(host, controller: controller);
        var dispatcher = new EventDispatcher([before, new PlainRecorder()], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([after, new PlainRecorder()]); // a changed Kill Marker colour, say
        await dispatcher.CompleteAsync();

        Assert.DoesNotContain(Warm, controller.Posted.Select(Light));
    }

    // ---------- The Hue steady light across a replacement of the Event Sinks ----------

    /// <summary>A Hue sink of a settings change: the bridge answers, every command is recorded. Sinks that take over can
    /// share the bridge, so one test can watch all of them.</summary>
    static (HueSink Sink, HueTests.FakeBridge Bridge) HueLight(string host, string mode = "spectrum", HueTests.FakeBridge? bridge = null)
    {
        bridge ??= new HueTests.FakeBridge(host);
        return (new HueSink(new HttpClient(bridge), new HueBridge("b1", "Bridge", host, "key", [], new SteadyLightSettings { Mode = mode })), bridge);
    }

    [Fact]
    public async Task A_Hue_sink_that_is_replaced_without_a_successor_returns_the_lights()
    {
        var host = HueTests.NewHost();
        var (sink, bridge) = HueLight(host);
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([]); // the plugin goes off
        await dispatcher.CompleteAsync();

        Assert.Contains(HueSteady("#22C55E"), bridge.Put.Select(p => HueSent(p)));
        Assert.Equal(["lights/1/state", "lights/2/state", "lights/3/state"], bridge.Put.Skip(1).Select(p => p.Path));
    }

    [Fact]
    public async Task A_Hue_sink_keeps_the_lights_when_another_sink_serves_the_same_bridge()
    {
        var host = HueTests.NewHost();
        var (before, bridge) = HueLight(host);
        var (after, _) = HueLight(host, bridge: bridge);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([after]);
        await dispatcher.CompleteAsync();

        // The sink that takes over is told the state and shows it again; the lights are not brought back in between.
        Assert.Equal(2, bridge.Put.Count);
        Assert.All(bridge.Put, p => Assert.Equal("groups/0/action", p.Path));
        Assert.Equal(HueSteady("#22C55E"), HueSent(bridge.Put[0]));
        Assert.Equal(HueSent(bridge.Put[0]), HueSent(bridge.Put[1]));
    }

    [Fact]
    public async Task Turning_the_Hue_steady_light_off_returns_the_lights()
    {
        var host = HueTests.NewHost();
        var (before, bridge) = HueLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([HueLight(host, "off").Sink]); // the same bridge, the steady light off
        await dispatcher.CompleteAsync();

        Assert.Equal([HueSteady("#22C55E"), HueBring("1"), HueBring("2"), HueBring("3")], bridge.Put.Select(HueSent));
    }

    [Fact]
    public async Task A_bridge_that_moved_to_another_address_returns_the_lights_of_the_old_one()
    {
        var host = HueTests.NewHost();
        var (before, bridge) = HueLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([HueLight(HueTests.NewHost()).Sink]); // the bridge now has another address
        await dispatcher.CompleteAsync();

        Assert.Equal([HueSteady("#22C55E"), HueBring("1"), HueBring("2"), HueBring("3")], bridge.Put.Select(HueSent));
    }

    /// <summary>The command the steady light shows a colour with, as the sink sends it.</summary>
    static string HueSteady(string hex) => $"groups/0/action {HueSink.Colour(hex, "solid", 255).ToJsonString()}";

    /// <summary>The command that brings a light back the way the test bridge had it.</summary>
    static string HueBring(string id) => $"lights/{id}/state " + (id switch
    {
        "1" => """{"transitiontime":0,"alert":"none","on":true,"bri":120,"ct":366}""",
        "2" => """{"transitiontime":0,"alert":"none","on":false,"bri":254,"xy":[0.3,0.3]}""",
        _ => """{"transitiontime":0,"alert":"none","on":true,"bri":1,"xy":[0.5,0.5]}""",
    });

    static string HueSent((string Path, JsonNode Body) put) => $"{put.Path} {put.Body.ToJsonString()}";

    static (string Col, int Bri, int Fx) Light(JsonNode post) =>
        (post["seg"]![0]!["col"]![0]!.ToJsonString(), (int)post["bri"]!, (int)post["seg"]![0]!["fx"]!);

    /// <summary>The warm white the test controller starts with.</summary>
    static readonly (string Col, int Bri, int Fx) Warm = ("[255,160,40]", 80, 9);

    static PlayerState State(int? plates, string health, bool dead) => new("m", plates, health, dead);

    static GameEvent Kill(int sequence) => new("kill", "m", sequence, DateTimeOffset.Now, new Dictionary<string, string>());
}
