using System.Drawing;
using System.Globalization;

namespace MatchPulse;

/// <summary>What the Match Note shows: Match Name, Kills, start (for the duration) and, once ended, the result and end.</summary>
public sealed record MatchNoteView(string? Mode, string? Map, int Kills, DateTimeOffset StartedAt, string? Result, DateTimeOffset? EndedAt = null);

/// <summary>A connected monitor: its device name (the <see cref="MatchNoteSettings.Monitor"/> value) and bounds.</summary>
public sealed record NoteMonitor(string Id, Rectangle Bounds, bool Primary);

/// <summary>
/// The Match Note as an Event Sink: follows the Match and raises <see cref="Changed"/> with what to show, null to hide.
/// Kills outside a Match show nothing. The last view (result, Match Name, kills, duration) stays shown until the next
/// <c>match_started</c> replaces it. After <see cref="Pause"/> it stays hidden until the next <c>match_started</c>.
/// <see cref="Changed"/> is raised on the calling thread.
/// </summary>
public sealed class MatchNote : IEventSink
{
    readonly Lock _lock = new();
    MatchNoteView? _view;

    public event Action<MatchNoteView?>? Changed;

    public Task SendAsync(GameEvent e, CancellationToken cancellationToken)
    {
        MatchNoteView? view;
        lock (_lock)
        {
            switch (e.Type)
            {
                case "match_started":
                    _view = new(e.Data.GetValueOrDefault("mode"), e.Data.GetValueOrDefault("map"), 0, e.OccurredAt, null);
                    break;
                case "kill" when _view is { Result: null } && int.TryParse(e.Data.GetValueOrDefault("kills"), CultureInfo.InvariantCulture, out var kills):
                    _view = _view with { Kills = kills };
                    break;
                case "match_ended" when _view is { Result: null }:
                    _view = _view with { Result = e.Data.GetValueOrDefault("result") ?? "", EndedAt = e.OccurredAt };
                    break;
                default:
                    return Task.CompletedTask;
            }
            view = _view;
        }
        Changed?.Invoke(view);
        return Task.CompletedTask;
    }

    /// <summary>MatchPulse paused or the game closed: hide at once and forget the view, so a late <c>match_ended</c>
    /// cannot bring it back.</summary>
    public void Pause()
    {
        lock (_lock) _view = null;
        Changed?.Invoke(null);
    }

    /// <summary>The monitor for the note: the chosen one if connected and not the game's (<paramref name="game"/>,
    /// the monitor of the <c>bf6</c> window), else the first other monitor (when <paramref name="game"/> is unknown:
    /// the chosen one, else the first that is not primary), else the game's or the primary monitor.</summary>
    public static NoteMonitor Choose(IReadOnlyList<NoteMonitor> monitors, string setting, string? game) =>
        monitors.FirstOrDefault(m => m.Id == setting && m.Id != game)
        ?? monitors.FirstOrDefault(m => game is null ? !m.Primary : m.Id != game)
        ?? monitors.FirstOrDefault(m => m.Id == game)
        ?? monitors.First(m => m.Primary);

    /// <summary>Where a note of <paramref name="size"/> goes: <paramref name="x"/>, <paramref name="y"/> are fractions of the free space.</summary>
    public static Rectangle Place(Rectangle monitor, Size size, double x, double y) => new(
        monitor.Left + (int)Math.Round(x * Math.Max(0, monitor.Width - size.Width)),
        monitor.Top + (int)Math.Round(y * Math.Max(0, monitor.Height - size.Height)), size.Width, size.Height);

    /// <summary>The inverse of <see cref="Place"/>, clamped to the monitor.</summary>
    public static (double X, double Y) Fractions(Rectangle monitor, Rectangle note) => (
        Fraction(note.Left - monitor.Left, monitor.Width - note.Width), Fraction(note.Top - monitor.Top, monitor.Height - note.Height));

    static double Fraction(int offset, int free) => free <= 0 ? 0 : Math.Clamp((double)offset / free, 0, 1);

    /// <summary>Where the note starts sliding in: just outside the nearest monitor edge whose start rectangle
    /// does not intersect any of <paramref name="otherMonitors"/>, or at <paramref name="note"/>'s location if no edge is free.</summary>
    public static Point SlideFrom(Rectangle monitor, Rectangle note, IReadOnlyList<Rectangle>? otherMonitors = null)
    {
        (int Distance, Point Start)[] edges =
        [
            (note.Left - monitor.Left, new(monitor.Left - note.Width, note.Top)),
            (monitor.Right - note.Right, new(monitor.Right, note.Top)),
            (note.Top - monitor.Top, new(note.Left, monitor.Top - note.Height)),
            (monitor.Bottom - note.Bottom, new(note.Left, monitor.Bottom)),
        ];
        foreach (var (_, start) in edges.OrderBy(e => e.Distance))
        {
            var startRect = new Rectangle(start, note.Size);
            if (otherMonitors is null || !otherMonitors.Any(m => startRect.IntersectsWith(m)))
                return start;
        }
        return note.Location;
    }

    public override string ToString() => "Match Note";
}
