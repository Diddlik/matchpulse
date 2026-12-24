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

    static PlayerState State(int? plates, string health, bool dead) => new("m", plates, health, dead);

    static GameEvent Kill(int sequence) => new("kill", "m", sequence, DateTimeOffset.Now, new Dictionary<string, string>());
}
