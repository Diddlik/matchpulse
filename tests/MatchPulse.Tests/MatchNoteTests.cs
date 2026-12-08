using System.Drawing;

namespace MatchPulse.Tests;

// The Match Note's state as an Event Sink, and where it goes on screen. No window involved.
public sealed class MatchNoteTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 8, 20, 0, 0, TimeSpan.FromHours(1));
    readonly MatchNote _note = new();
    readonly List<MatchNoteView?> _shown = [];

    public MatchNoteTests() => _note.Changed += _shown.Add;

    static GameEvent Event(string type, int sequence, params (string Key, string Value)[] data) =>
        new(type, type == "kill" && data.Length == 0 ? null : "m1", sequence, Start.AddMinutes(sequence), data.ToDictionary(d => d.Key, d => d.Value));

    Task Send(GameEvent e) => _note.SendAsync(e, default);

    [Fact]
    public async Task Match_started_shows_the_Match_Name_with_no_kills()
    {
        await Send(Event("match_started", 1, ("mode", "RAPID ROYALE – TRIOS"), ("map", "MIRAK-TAL")));

        Assert.Equal(new MatchNoteView("RAPID ROYALE – TRIOS", "MIRAK-TAL", 0, Start.AddMinutes(1), null), Assert.Single(_shown));
    }

    [Fact]
    public async Task Kills_update_the_note_and_match_ended_shows_the_result()
    {
        await Send(Event("match_started", 1));
        await Send(Event("kill", 2, ("kills", "1")));
        await Send(Event("kill", 3, ("kills", "2")));
        await Send(Event("match_ended", 4, ("result", "victory"), ("kills", "2")));

        Assert.Equal([0, 1, 2, 2], _shown.Select(v => v!.Kills));
        Assert.Equal("victory", _shown[^1]!.Result);
        Assert.Equal(Start.AddMinutes(4), _shown[^1]!.EndedAt);
    }

    [Fact]
    public async Task Kills_outside_a_Match_show_nothing()
    {
        await Send(Event("kill", 1));
        await Send(Event("match_started", 2));
        await Send(Event("match_ended", 3, ("result", "defeat")));
        await Send(Event("kill", 4));

        Assert.Equal(2, _shown.Count);
    }

    [Fact]
    public async Task Pause_hides_the_note_until_the_next_Match_starts()
    {
        await Send(Event("match_started", 1));
        _note.Pause();
        await Send(Event("kill", 2, ("kills", "1")));
        await Send(Event("match_ended", 3, ("result", "defeat"), ("reason", "stopped")));
        await Send(Event("match_started", 4));

        Assert.Equal([false, true, false], _shown.Select(v => v is null));
    }

    static readonly NoteMonitor Primary = new(@"\.\DISPLAY1", new Rectangle(0, 0, 2560, 1440), true);
    static readonly NoteMonitor Second = new(@"\.\DISPLAY2", new Rectangle(2560, 0, 1920, 1080), false);

    [Fact]
    public void Automatic_with_one_monitor_is_the_game_monitor()
    {
        Assert.Equal(Primary, MatchNote.Choose([Primary], "auto", Primary.Id));
    }

    [Theory]
    [InlineData(@"\.\DISPLAY1", @"\.\DISPLAY2")]
    [InlineData(@"\.\DISPLAY2", @"\.\DISPLAY1")]
    [InlineData(null, @"\.\DISPLAY2")]
    public void Automatic_with_two_monitors_is_the_one_without_the_game(string? game, string expected)
    {
        Assert.Equal(expected, MatchNote.Choose([Primary, Second], "auto", game).Id);
    }

    [Fact]
    public void A_chosen_monitor_is_used_and_a_missing_one_falls_back_to_automatic()
    {
        Assert.Equal(Primary, MatchNote.Choose([Primary, Second], Primary.Id, Primary.Id));
        Assert.Equal(Primary, MatchNote.Choose([Primary], Second.Id, Primary.Id));
    }

    [Fact]
    public void Position_is_a_fraction_of_the_monitor_and_survives_a_resolution_change()
    {
        var at = MatchNote.Place(Second.Bounds, new Size(280, 100), 1, 0);
        Assert.Equal(new Rectangle(2560 + 1920 - 280, 0, 280, 100), at);

        var (x, y) = MatchNote.Fractions(Second.Bounds, new Rectangle(2560 + 820, 490, 280, 100));
        Assert.Equal((0.5, 0.5), (x, y));
        Assert.Equal(new Rectangle(2560 + 1140, 670, 280, 100), MatchNote.Place(new Rectangle(2560, 0, 2560, 1440), new Size(280, 100), x, y));
    }

    [Fact]
    public void Position_dragged_off_the_monitor_is_clamped()
    {
        Assert.Equal((1.0, 0.0), MatchNote.Fractions(Primary.Bounds, new Rectangle(3000, -50, 280, 100)));
    }

    [Fact]
    public void The_note_slides_in_from_the_nearest_edge()
    {
        Assert.Equal(new Point(2560, 300), MatchNote.SlideFrom(Primary.Bounds, new Rectangle(2200, 300, 280, 100)));
        Assert.Equal(new Point(100, -100), MatchNote.SlideFrom(Primary.Bounds, new Rectangle(100, 10, 280, 100)));
        Assert.Equal(new Point(100, 1440), MatchNote.SlideFrom(Primary.Bounds, new Rectangle(100, 1300, 280, 100)));
        Assert.Equal(new Point(-280, 700), MatchNote.SlideFrom(Primary.Bounds, new Rectangle(5, 700, 280, 100)));
    }
}
