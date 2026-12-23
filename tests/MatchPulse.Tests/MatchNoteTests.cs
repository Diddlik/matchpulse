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
    public async Task The_ended_Match_stays_the_last_view_until_the_next_match_started()
    {
        await Send(Event("match_started", 1, ("mode", "RAPID ROYALE – TRIOS"), ("map", "MIRAK-TAL")));
        await Send(Event("kill", 2, ("kills", "5")));
        await Send(Event("match_ended", 3, ("result", "victory")));
        var ended = new MatchNoteView("RAPID ROYALE – TRIOS", "MIRAK-TAL", 5, Start.AddMinutes(1), "victory", Start.AddMinutes(3));
        // Nothing else arrives (the lobby, a long wait): the note is never hidden and keeps the ended view.
        Assert.Equal([false, false, false], _shown.Take(3).Select(v => v is null));
        Assert.Equal(ended, _shown[^1]);

        await Send(Event("match_started", 4, ("mode", "AIRBORNE"), ("map", "CASPIAN BORDER")));
        Assert.Equal(new MatchNoteView("AIRBORNE", "CASPIAN BORDER", 0, Start.AddMinutes(4), null), _shown[^1]);
    }

    [Fact]
    public async Task The_next_Match_resets_kills_result_and_end_time()
    {
        await Send(Event("match_started", 1));
        await Send(Event("kill", 2, ("kills", "7")));
        await Send(Event("match_ended", 3, ("result", "defeat")));
        await Send(Event("match_started", 4));
        await Send(Event("kill", 5, ("kills", "1")));

        Assert.Equal("defeat", _shown[2]!.Result);
        Assert.Equal(7, _shown[2]!.Kills);
        Assert.Equal(new MatchNoteView(null, null, 0, Start.AddMinutes(4), null), _shown[3]);
        Assert.Equal(new MatchNoteView(null, null, 1, Start.AddMinutes(4), null), _shown[^1]);
        Assert.Null(_shown[^1]!.EndedAt);
    }

    [Fact]
    public async Task Pause_after_match_ended_hides_the_note_and_a_late_match_ended_does_not_show_it()
    {
        await Send(Event("match_started", 1));
        await Send(Event("kill", 2, ("kills", "3")));
        await Send(Event("match_ended", 3, ("result", "victory")));
        _note.Pause();
        await Send(Event("match_ended", 4, ("result", "defeat")));

        Assert.Equal([false, false, false, true], _shown.Select(v => v is null));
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
    static readonly NoteMonitor Third = new(@"\.\DISPLAY3", new Rectangle(-1920, 0, 1920, 1080), false);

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
    public void A_chosen_game_monitor_is_avoided_when_another_monitor_exists()
    {
        Assert.Equal(Second, MatchNote.Choose([Primary, Second], Primary.Id, Primary.Id));
        Assert.Equal(Primary, MatchNote.Choose([Primary, Second], Second.Id, Second.Id));
    }

    [Fact]
    public void A_chosen_side_monitor_stays_selected_when_it_is_not_the_game_monitor()
    {
        Assert.Equal(Third, MatchNote.Choose([Primary, Second, Third], Third.Id, Primary.Id));
        Assert.Equal(Second, MatchNote.Choose([Primary, Second, Third], Second.Id, Third.Id));
    }

    [Fact]
    public void A_missing_chosen_monitor_falls_back_to_another_or_the_only_monitor()
    {
        Assert.Equal(Second, MatchNote.Choose([Primary, Second], @"\.\DISPLAY9", Primary.Id));
        Assert.Equal(Primary, MatchNote.Choose([Primary, Second], @"\.\DISPLAY9", Second.Id));
        Assert.Equal(Primary, MatchNote.Choose([Primary], Primary.Id, Primary.Id));
        Assert.Equal(Primary, MatchNote.Choose([Primary], Second.Id, Primary.Id));
    }

    [Fact]
    public void Unknown_game_monitor_keeps_a_connected_choice_else_non_primary_else_primary()
    {
        Assert.Equal(Primary, MatchNote.Choose([Primary, Second], Primary.Id, null));
        Assert.Equal(Second, MatchNote.Choose([Primary, Second], Second.Id, null));
        Assert.Equal(Second, MatchNote.Choose([Primary, Second], @"\.\DISPLAY9", null));
        Assert.Equal(Primary, MatchNote.Choose([Primary], "auto", null));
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

    [Fact]
    public void The_note_avoids_sliding_in_from_a_neighboring_monitor()
    {
        // Neighbor on the left: skip left edge and use top edge.
        Assert.Equal(new Point(2570, -100), MatchNote.SlideFrom(Second.Bounds, new Rectangle(2570, 300, 280, 100), [Primary.Bounds]));
        // Neighbor on the right: skip right edge and use top edge.
        Assert.Equal(new Point(2200, -100), MatchNote.SlideFrom(Primary.Bounds, new Rectangle(2200, 300, 280, 100), [Second.Bounds]));
        // Neighbor on the right does not overlap vertically at y=1100: right edge stays free.
        Assert.Equal(new Point(2560, 1100), MatchNote.SlideFrom(Primary.Bounds, new Rectangle(2200, 1100, 280, 100), [Second.Bounds]));
    }

    [Fact]
    public void The_note_starts_at_target_when_no_edge_is_free()
    {
        var center = new Rectangle(0, 0, 1920, 1080);
        Rectangle[] surrounding =
        [
            new(-1920, 0, 1920, 1080),
            new(1920, 0, 1920, 1080),
            new(0, -1080, 1920, 1080),
            new(0, 1080, 1920, 1080),
        ];
        Assert.Equal(new Point(100, 100), MatchNote.SlideFrom(center, new Rectangle(100, 100, 280, 100), surrounding));
    }

    [Fact]
    public void Provisional_choice_moves_to_another_monitor_when_the_game_window_appears()
    {
        string? game = null;
        var lookups = 0;
        var tracker = new NoteMonitorTracker(() => [Primary, Second], () => { lookups++; return game; }, () => true);

        Assert.Equal(Primary.Bounds, tracker.ForMatch(Start, Primary.Id));
        Assert.True(tracker.IsProvisional);
        Assert.Null(tracker.TryResolveProvisional(Primary.Id));
        Assert.True(tracker.IsProvisional);

        game = Primary.Id;
        Assert.Equal(Second.Bounds, tracker.TryResolveProvisional(Primary.Id));
        Assert.False(tracker.IsProvisional);

        var lookupsBefore = lookups;
        Assert.Equal(Second.Bounds, tracker.ForMatch(Start, Primary.Id));
        Assert.Equal(lookupsBefore, lookups);
    }

    [Fact]
    public void Provisional_choice_that_already_avoids_the_game_monitor_finalizes_without_moving()
    {
        string? game = null;
        var tracker = new NoteMonitorTracker(() => [Primary, Second], () => game, () => true);

        Assert.Equal(Second.Bounds, tracker.ForMatch(Start, "auto"));
        Assert.True(tracker.IsProvisional);

        game = Primary.Id;
        Assert.Null(tracker.TryResolveProvisional("auto"));
        Assert.False(tracker.IsProvisional);
    }

    [Fact]
    public void Provisional_choice_also_resolves_on_the_next_ForMatch_call_during_the_same_match()
    {
        string? game = null;
        var tracker = new NoteMonitorTracker(() => [Primary, Second], () => game, () => true);

        Assert.Equal(Second.Bounds, tracker.ForMatch(Start, "auto"));
        Assert.True(tracker.IsProvisional);

        game = Second.Id;
        Assert.Equal(Primary.Bounds, tracker.ForMatch(Start, "auto"));
        Assert.False(tracker.IsProvisional);
    }

    [Fact]
    public void Remembered_game_monitor_is_reused_while_game_runs_and_cleared_when_game_exits()
    {
        string? game = Primary.Id;
        var running = true;
        var tracker = new NoteMonitorTracker(() => [Primary, Second], () => game, () => running);

        tracker.OnGameRunningChanged(true);
        game = null;

        Assert.Equal(Second.Bounds, tracker.ForMatch(Start, Primary.Id));
        Assert.False(tracker.IsProvisional);

        running = false;
        tracker.OnGameRunningChanged(false);

        Assert.Equal(Primary.Bounds, tracker.ForMatch(Start.AddMinutes(10), Primary.Id));
        Assert.True(tracker.IsProvisional);
    }

    [Fact]
    public void Invalidate_re_evaluates_the_match_monitor_and_ForPreview_does_not_change_match_state()
    {
        var tracker = new NoteMonitorTracker(() => [Primary, Second, Third], () => Primary.Id, () => true);

        Assert.Equal(Second.Bounds, tracker.ForMatch(Start, Second.Id));
        Assert.Equal(Third.Bounds, tracker.ForPreview(Third.Id));
        Assert.Equal(Second.Bounds, tracker.ForMatch(Start, Third.Id));

        tracker.Invalidate();
        Assert.Equal(Third.Bounds, tracker.ForMatch(Start, Third.Id));
    }
}
