using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

public interface IEventSink
{
    Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken);
}

/// <summary>
/// Fans each Game Event out to all Event Sinks. Every sink has its own queue and worker, so a slow or
/// failing sink never blocks detection or the other sinks; failures are logged. Events reach each sink in order.
/// The Player's state (<see cref="IPlayerStateSink"/>) travels in the same queue and reaches those sinks in the order
/// it was confirmed; the last state is kept for a sink that takes over during a Match. Sinks that hold something per
/// device (OBS, WLED, Hue) deliver one after the other, so a replacement never paints the same lights twice.
/// </summary>
public sealed class EventDispatcher
{
    readonly ILogger _log;
    readonly Lock _lock = new();
    List<(Channel<Item> Queue, Task Worker, IEventSink Sink)> _sinks;
    readonly List<Task> _replaced = []; // workers of replaced sinks, still delivering their queues
    Task _obsDelivery = Task.CompletedTask;
    Task _wledDelivery = Task.CompletedTask;
    Task _hueDelivery = Task.CompletedTask;
    PlayerState? _state; // the last state, for a sink that takes over during the Match; dropped with match_ended

    /// <summary>One queue entry: a Game Event or the Player's state.</summary>
    readonly record struct Item(GameEvent? GameEvent, PlayerState? State)
    {
        public static Item Of(GameEvent gameEvent) => new(gameEvent, null);
        public static Item StateOf(PlayerState state) => new(null, state);
    }

    /// <summary>After each delivery attempt: the sink and the failure, or null on success. Raised on the sink's worker.</summary>
    public event Action<IEventSink, Exception?>? Delivered;

    public EventDispatcher(IEnumerable<IEventSink> sinks, ILogger log)
    {
        _log = log;
        _sinks = Start(sinks);
    }

    public void Dispatch(GameEvent gameEvent)
    {
        _log.LogInformation("Game Event {Json}", gameEvent.ToJson());
        lock (_lock)
        {
            // The Match the state belongs to is over: a sink that takes over later gets no old state.
            if (gameEvent.Type == "match_ended") _state = null;
            foreach (var (queue, _, _) in _sinks)
                if (!queue.Writer.TryWrite(Item.Of(gameEvent)))
                    _log.LogWarning("Game Event {Type} #{Sequence} dropped: the Event Dispatcher is complete", gameEvent.Type, gameEvent.Sequence);
        }
    }

    /// <summary>Sends the Player's state to every sink implementing <see cref="IPlayerStateSink"/> and keeps it for the
    /// sinks from now on. Sinks without that interface never see it.</summary>
    internal void DispatchState(PlayerState state)
    {
        lock (_lock)
        {
            _state = state;
            _log.LogInformation("Player State: {Plates} plates, {Health} health, dead {Dead}", state.Plates?.ToString() ?? "unknown", state.Health ?? "unknown", state.Dead);
            foreach (var (queue, _, sink) in _sinks)
                if (sink is IPlayerStateSink && !queue.Writer.TryWrite(Item.StateOf(state)))
                    _log.LogWarning("Player State dropped: the Event Dispatcher is complete");
        }
    }

    /// <summary>Sends later Game Events to <paramref name="sinks"/>; events already queued still reach the old sinks.</summary>
    public void ReplaceSinks(IEnumerable<IEventSink> sinks)
    {
        lock (_lock)
        {
            var replaced = _sinks;
            var next = sinks.ToList();
            foreach (var (queue, worker, _) in replaced)
            {
                queue.Writer.TryComplete();
                _replaced.Add(worker);
            }
            // A replaced WLED or Hue sink hands the lights of a device no new sink serves with a steady light back once
            // its queue is empty. The chain below runs before the sinks that take over deliver (they wait for it), so
            // the lights are not painted twice; each is kept when the new settings have no sink of that kind at all.
            List<Task> wledHandovers = [], hueHandovers = [];
            foreach (var (_, worker, sink) in replaced.Where(r => r.Item3 is WledSink or HueSink))
            {
                var handover = HandoverAsync(sink, worker, next);
                _replaced.Add(handover); // the app waits for it when it closes
                if (sink is WledSink) wledHandovers.Add(handover);
                else hueHandovers.Add(handover);
            }
            if (wledHandovers.Count > 0) _wledDelivery = Task.WhenAll([_wledDelivery, .. wledHandovers]);
            if (hueHandovers.Count > 0) _hueDelivery = Task.WhenAll([_hueDelivery, .. hueHandovers]);
            _sinks = Start(next);
            // A sink that takes over during a Match is told the current state first, before any later event.
            if (_state is { } state)
                foreach (var (queue, _, sink) in _sinks)
                    if (sink is IPlayerStateSink) queue.Writer.TryWrite(Item.StateOf(state));
        }
    }

    /// <summary>Stops accepting events and waits until every sink has handled its queue.</summary>
    public Task CompleteAsync()
    {
        lock (_lock)
        {
            foreach (var (queue, _, _) in _sinks) queue.Writer.TryComplete();
            return Task.WhenAll([.. _replaced, .. _sinks.Select(s => s.Worker)]);
        }
    }

    List<(Channel<Item>, Task, IEventSink)> Start(IEnumerable<IEventSink> sinks)
    {
        List<Task> obsDeliveries = [], wledDeliveries = [], hueDeliveries = [];
        List<(Channel<Item>, Task, IEventSink)> workers = [];
        foreach (var sink in sinks)
        {
            var queue = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
            // An old OBS queue may still contain the end of the Match the new queue is about to replace; a WLED or Hue
            // queue may still be painting the same device.
            var previous = sink switch
            {
                ObsSink => _obsDelivery,
                WledSink => _wledDelivery,
                HueSink => _hueDelivery,
                _ => Task.CompletedTask,
            };
            var delivery = Task.Run(async () =>
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await DeliverAsync(sink, queue.Reader);
            });
            if (sink is ObsSink) obsDeliveries.Add(delivery);
            if (sink is WledSink) wledDeliveries.Add(delivery);
            if (sink is HueSink) hueDeliveries.Add(delivery);
            workers.Add((queue, DisposeAfterDeliveryAsync(sink, delivery), sink));
        }
        if (obsDeliveries.Count > 0) _obsDelivery = Task.WhenAll(obsDeliveries);
        if (wledDeliveries.Count > 0) _wledDelivery = Task.WhenAll(wledDeliveries);
        if (hueDeliveries.Count > 0) _hueDelivery = Task.WhenAll(hueDeliveries);
        return workers;
    }

    /// <summary>Once a replaced WLED or Hue sink has delivered everything it had: the lights of its device go back to
    /// what they were, unless a sink that takes over serves the same device with a steady light.</summary>
    async Task HandoverAsync(IEventSink sink, Task worker, IReadOnlyList<IEventSink> successors)
    {
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            switch (sink)
            {
                case WledSink wled: await wled.ReplacedAsync(successors); break;
                case HueSink hue: await hue.ReplacedAsync(successors); break;
            }
        }
        catch (Exception e) { _log.LogWarning(e, "Event Sink {Sink} did not bring the lights back", sink); }
    }

    async Task DeliverAsync(IEventSink sink, ChannelReader<Item> items)
    {
        var stateSink = sink as IPlayerStateSink;
        await foreach (var item in items.ReadAllAsync())
        {
            if (item.State is { } state)
            {
                // Only a failure reaches Delivered: a successful state must not hide an earlier failed event.
                try { await stateSink!.SendStateAsync(state, CancellationToken.None); }
                catch (Exception e)
                {
                    if (e is not WledUnavailableException) _log.LogWarning(e, "Event Sink {Sink} failed for the Player State", sink); // as below
                    Delivered?.Invoke(sink, e);
                }
                continue;
            }
            var gameEvent = item.GameEvent!;
            try
            {
                await sink.SendAsync(gameEvent, CancellationToken.None);
                Delivered?.Invoke(sink, null);
            }
            catch (Exception e)
            {
                // A WLED controller that is not reachable is reported once by the connection itself; one warning
                // per event would flood the log. The delivery result still reaches the sinks' listener.
                if (e is not WledUnavailableException) _log.LogWarning(e, "Event Sink {Sink} failed for {Type} #{Sequence}", sink, gameEvent.Type, gameEvent.Sequence);
                Delivered?.Invoke(sink, e);
            }
        }
    }

    async Task DisposeAfterDeliveryAsync(IEventSink sink, Task delivery)
    {
        await delivery;
        // The new OBS queue can deliver while the old sink finishes background media work.
        if (sink is IAsyncDisposable disposable)
            try { await disposable.DisposeAsync(); }
            catch (Exception e) { _log.LogWarning(e, "Event Sink {Sink} did not close cleanly", sink); }
    }
}
