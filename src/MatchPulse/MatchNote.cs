using System.Drawing;
using System.Globalization;

namespace MatchPulse;

/// <summary>What the Match Note shows: Match Name, Kills, start (for the duration) and, once ended, the result and end.</summary>
public sealed record MatchNoteView(string? Mode, string? Map, int Kills, DateTimeOffset StartedAt, string? Result, DateTimeOffset? EndedAt = null);

/// <summary>A connected monitor: its device name (the <see cref="MatchNoteSettings.Monitor"/> value) and bounds.</summary>
public sealed record NoteMonitor(string Id, Rectangle Bounds, bool Primary);

/// <summary>
/// The Match Note as an Event Sink: follows the Match and raises <see cref="Changed"/> with what to show, null to hide.
/// Kills outside a Match show nothing. After <see cref="Pause"/> it stays hidden until the next <c>match_started</c>.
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

    /// <summary>MatchPulse paused: hide at once.</summary>
    public void Pause()
    {
        lock (_lock) _view = null;
        Changed?.Invoke(null);
    }

    /// <summary>The monitor for the note: the chosen one, else (<c>auto</c> or missing) the first monitor without the game
    /// (<paramref name="game"/>, the monitor of the <c>bf6</c> window; unknown: the first that is not primary), else the game's.</summary>
    public static NoteMonitor Choose(IReadOnlyList<NoteMonitor> monitors, string setting, string? game) =>
        monitors.FirstOrDefault(m => m.Id == setting)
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

    /// <summary>Where the note starts sliding in: just outside the monitor edge nearest to it.</summary>
    public static Point SlideFrom(Rectangle monitor, Rectangle note)
    {
        var left = note.Left - monitor.Left;
        var right = monitor.Right - note.Right;
        var top = note.Top - monitor.Top;
        var bottom = monitor.Bottom - note.Bottom;
        var nearest = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
        return nearest == left ? new(monitor.Left - note.Width, note.Top)
            : nearest == right ? new(monitor.Right, note.Top)
            : nearest == top ? new(note.Left, monitor.Top - note.Height)
            : new(note.Left, monitor.Bottom);
    }

    public override string ToString() => "Match Note";
}
