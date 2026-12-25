using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace MatchPulse.Tests;

// The OBS plugin against a fake OBS WebSocket v5 server on the loopback address.
[Collection("OBS")]
public sealed class ObsSinkTests : IDisposable
{
    static readonly DateTimeOffset Start = new(2026, 11, 23, 20, 0, 0, TimeSpan.FromHours(1));
    /// <summary>Upper limit for an expected event; only reached when the test fails, so it can be generous for slow CI runners.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    readonly FakeObs _obs = new("secret");

    public void Dispose() => _obs.Dispose();

    // 127.0.0.1, not localhost: the fake listens on IPv4 only, and a client trying ::1 first could lose time.
    // save_replay rules turn the replay medium on, as a legacy config file with them is read (ObsMigration).
    // Legacy fixtures omit full_match unless they exercise migration from the old catch-all rule.
    ObsSettings Settings(string password = "secret", params ObsRule[] rules) =>
        (new ObsSettings(true, "127.0.0.1", _obs.Port, password, rules) with { Replays = new(rules.Any(r => r.Action == "save_replay")) })
            with { Outcomes = [.. new ObsSettings().Outcomes.Where(o => o?.Condition != "full_match")] };

    static GameEvent Event(string type, int sequence = 1) =>
        new(type, "m1", sequence, Start, type switch
        {
            "kill" => new Dictionary<string, string> { ["kills"] = (sequence - 1).ToString() },
            "match_ended" => new Dictionary<string, string> { ["game"] = "multiplayer", ["reason"] = "end_screen" },
            _ => new Dictionary<string, string>(),
        });

    static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public void Placeholders_are_filled_from_the_Game_Event()
    {
        var kill = new GameEvent("kill", "91fdb6ce4f2a", 4, Start, new Dictionary<string, string> { ["kills"] = "3" });
        var mpKill = new GameEvent("kill", null, 2, Start, new Dictionary<string, string> { ["kills"] = "2" });
        var ended = new GameEvent("match_ended", "91fdb6ce4f2a", 5, Start, new Dictionary<string, string> { ["result"] = "victory", ["kills"] = "3" });

        Assert.Equal("2026-11-23_91fdb6ce_Kill-3_20-00-00", ObsTemplate.Fill("{date}_{match}_Kill-{kills}_{time}", kill));
        Assert.Equal("mp 2 kills", ObsTemplate.Fill("{match} {kills} kills", mpKill));
        Assert.Equal("victory with 3 kills (#5)", ObsTemplate.Fill("{result} with {kills} kills (#{n})", ended));
        var started = new GameEvent("match_started", "91fdb6ce4f2a", 1, Start, new Dictionary<string, string> { ["mode"] = "RAPID ROYALE – TRIOS", ["map"] = "MIRAK-TAL: FLUSSUFER" });
        Assert.Equal("RAPID ROYALE – TRIOS / MIRAK-TAL: FLUSSUFER", ObsTemplate.Fill("{mode} / {map}", started));
        Assert.Equal(" / ", ObsTemplate.Fill("{mode} / {map}", kill));
    }

    [Fact]
    public async Task Chapter_marker_and_text_take_the_kill_count()
    {
        var sink = new ObsSink(Settings("secret",
            new ObsRule("r1", "kill", "record_chapter"),
            new ObsRule("r2", "kill", "set_text", "Kills", "Kills: {kills}")));

        await sink.SendAsync(Event("kill", sequence: 3), default);

        Assert.Equal(["CreateRecordChapter", "SetInputSettings"], _obs.Requests.Select(r => r.Type));
        Assert.Equal("Kill 2", (string?)_obs.Requests[0].Data!["chapterName"]);
        Assert.Equal(("Kills", "Kills: 2"), ((string?)_obs.Requests[1].Data!["inputName"], (string?)_obs.Requests[1].Data!["inputSettings"]!["text"]));
    }

    [Fact]
    public async Task Source_is_shown_in_the_current_scene_and_hidden_after_its_duration()
    {
        var later = new List<Exception?>();
        var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "show_source", "Kill overlay", DurationSeconds: 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        var shown = _obs.Requests.Last();
        await Until(() => later.Count == 1);

        Assert.Equal(("Game", 7, true), ((string?)shown.Data!["sceneName"], (int)shown.Data["sceneItemId"]!, (bool)shown.Data["sceneItemEnabled"]!));
        Assert.Null(later[0]);
        Assert.False((bool)_obs.Requests.Last().Data!["sceneItemEnabled"]!);
    }

    [Fact]
    public async Task Delayed_rule_runs_later_without_holding_up_the_Game_Event()
    {
        var later = new List<Exception?>();
        await using var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay", DelaySeconds: 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        Assert.Empty(_obs.Requests);
        await sink.SendAsync(Ended("m1", "redsec"), default);
        await sink.DisposeAsync();

        Assert.Equal("SaveReplayBuffer", Assert.Single(_obs.Requests).Type);
        Assert.Null(later[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delayed_replay_failure_is_reported_once_at_match_end(bool background)
    {
        _obs.Fail["SaveReplayBuffer"] = 501;
        var results = new List<Exception?>();
        await using var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay", DelaySeconds: 0.1)),
            background ? (_, failure) => results.Add(failure) : null);

        await sink.SendAsync(Event("kill"), default);
        var end = () => sink.SendAsync(Ended("m1", "redsec"), default);
        ObsException error;
        if (background)
        {
            await end();
            await sink.DisposeAsync();
            error = Assert.IsType<ObsException>(Assert.Single(results));
        }
        else error = await Assert.ThrowsAsync<ObsException>(end);

        Assert.Equal(501, error.Code);
        Assert.Equal(["SaveReplayBuffer", "StartReplayBuffer"], _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task Saved_replay_is_renamed_from_its_template()
    {
        var folder = Directory.CreateTempSubdirectory("mp-replays-").FullName;
        try
        {
            _obs.ReplayPath = Path.Combine(folder, "Replay 2026-11-23 20-00-01.mkv");
            File.WriteAllText(_obs.ReplayPath, "");

            await new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay", "{date}_{match}_Kill-{kills}"))).SendAsync(Event("kill", sequence: 2), default);

            Assert.Equal(["2026-11-23_m1_Kill-1.mkv"], Directory.GetFiles(folder).Select(Path.GetFileName));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Next_Match_starting_at_once_does_not_take_the_replays_of_the_highlight_video()
    {
        // 2026-12-06 23:23:55: the next match_started cleared the replays before the highlight video took them.
        var folder = Directory.CreateTempSubdirectory("mp-replays-").FullName;
        try
        {
            _obs.ReplayPath = Path.Combine(folder, "Replay 2026-11-23 20-00-01.mkv");
            File.WriteAllText(_obs.ReplayPath, "");
            var later = new List<Exception?>();
            var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay")) with { HighlightReel = true }, (_, e) => { lock (later) later.Add(e); });

            await sink.SendAsync(Event("kill", sequence: 2), default);
            await sink.SendAsync(Event("match_ended", sequence: 3), default);
            await sink.SendAsync(new GameEvent("match_started", "m2", 1, Start, new Dictionary<string, string>()), default);
            // Only the highlight video reports here (no delayed rules): built, or failed on the empty file, but attempted.
            await Until(() => later.Count == 1);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Replays_of_the_built_highlight_video_go_to_the_Recycle_Bin_overlapping_ones_included()
    {
        var (error, files) = await HighlightVideoAsync(deleteReplays: true, validReplays: true, includeMissing: false);

        Assert.Null(error);
        Assert.StartsWith("Highlights", Assert.Single(files));
    }

    [Fact]
    public async Task Delete_permanently_deletes_the_replays_after_the_export_without_the_Recycle_Bin()
    {
        var recycled = new List<string>();
        var log = new List<string>();

        var (error, files) = await HighlightVideoAsync(deleteReplays: true, validReplays: true, includeMissing: false,
            deletePermanently: true, recycled: recycled, log: log);

        Assert.Null(error);
        Assert.StartsWith("Highlights", Assert.Single(files));
        Assert.Empty(recycled);
        Assert.Contains(log, line => line.EndsWith("deleted for good."));
        Assert.DoesNotContain(log, line => line.Contains("Warning"));
    }

    [Fact]
    public async Task All_existing_replays_stay_when_export_cleanup_has_a_missing_replay()
    {
        var (error, files) = await HighlightVideoAsync(deleteReplays: true, validReplays: true);

        Assert.Contains("missing.mkv is not on this PC", Assert.IsType<ObsException>(error).Message);
        Assert.Single(files, f => f.StartsWith("Highlights"));
        Assert.Equal(["a.mkv", "b.mkv"], files.Where(f => !f.StartsWith("Highlights")));
    }

    [Theory]
    // b.mkv stays open while the check runs: either a program still writing it (shares nothing), one that lets others
    // read it but not delete it (FileShare.Read), one that lets others read and write it but not delete it
    // (FileShare.ReadWrite) or one still writing it that shares read and delete (FileShare.ReadWrite | FileShare.Delete):
    // the last passes the rename check but still blocks the read open ApplyAsync's delete makes, so the group check has
    // to probe that access too. In every case the group check must stop before the first delete.
    [InlineData(FileAccess.ReadWrite, FileShare.None)]
    [InlineData(FileAccess.Read, FileShare.Read)]
    [InlineData(FileAccess.Read, FileShare.ReadWrite)]
    [InlineData(FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)]
    public async Task All_replays_stay_when_one_in_the_group_is_locked_before_the_first_delete(FileAccess access, FileShare share)
    {
        var folder = Directory.CreateTempSubdirectory("mp-replays-").FullName;
        try
        {
            var later = new List<Exception?>();
            // Stands in for the Recycle Bin, so the test does not fill the real one.
            var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay")) with
                { Otherwise = new ObsOutcome(FileAction: "delete", DeleteRecording: false, DeleteReplays: true) },
                (_, e) => { lock (later) later.Add(e); }, recycle: path => { File.Delete(path); return Task.CompletedTask; });
            var sequence = 1;
            foreach (var name in new[] { "a.mkv", "b.mkv" })
            {
                _obs.ReplayPath = Path.Combine(folder, name);
                File.WriteAllText(_obs.ReplayPath, "");
                await sink.SendAsync(Event("kill", ++sequence), default);
            }

            using (new FileStream(Path.Combine(folder, "b.mkv"), FileMode.Open, access, share))
            {
                await sink.SendAsync(Event("match_ended", ++sequence), default);
                await sink.DisposeAsync();
            }

            Assert.Contains(Path.Combine(folder, "b.mkv"), Assert.IsType<ObsException>(later.SingleOrDefault()).Message);
            Assert.Equal(["a.mkv", "b.mkv"], Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order());
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Replays_stay_when_the_highlight_video_fails()
    {
        var (error, files) = await HighlightVideoAsync(deleteReplays: true, validReplays: false);

        Assert.NotNull(error);
        Assert.Equal(["a.mkv", "b.mkv"], files.Where(f => !f.StartsWith("Highlights")));
    }

    [Fact]
    public async Task Replays_stay_when_the_option_is_off()
    {
        var (error, files) = await HighlightVideoAsync(deleteReplays: false, validReplays: true);

        Assert.Null(error);
        Assert.Equal(["a.mkv", "b.mkv"], files.Where(f => !f.StartsWith("Highlights")));
    }

    [Theory]
    [InlineData(true, false, false, 1)]
    [InlineData(true, true, false, 0)]
    [InlineData(true, true, true, 0)]
    [InlineData(false, false, false, 0)]
    public async Task Outcome_deletes_only_selected_replay_media(bool build, bool deleteHighlight, bool keepReplays, int highlights)
    {
        var outcome = new ObsOutcome(FileAction: "delete", DeleteRecording: false, DeleteReplays: !keepReplays, DeleteHighlight: deleteHighlight);
        var (error, files) = await HighlightVideoAsync(deleteReplays: false, validReplays: build && !deleteHighlight,
            build: build, outcome: outcome);

        if (keepReplays) Assert.Null(error);
        else Assert.Contains("missing.mkv is not on this PC", Assert.IsType<ObsException>(error).Message);
        Assert.Equal(highlights, files.Count(f => f.StartsWith("Highlights")));
        Assert.Equal(["a.mkv", "b.mkv"], files.Where(f => !f.StartsWith("Highlights")));
    }

    // Two overlapping replays a and b (b covers a in the video) and optionally one that is not on this PC; returns what the
    // highlight video reported and the files left in the replay folder. Valid replays are made with ffmpeg.
    async Task<(Exception? Error, string[] Files)> HighlightVideoAsync(bool deleteReplays, bool validReplays, bool build = true, ObsOutcome? outcome = null,
        bool includeMissing = true, bool deletePermanently = false, List<string>? recycled = null, List<string>? log = null)
    {
        var folder = Directory.CreateTempSubdirectory("mp-replays-").FullName;
        try
        {
            var later = new List<Exception?>();
            // Stands in for the Recycle Bin, so the test does not fill the real one.
            var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay")) with
                { HighlightReel = build, DeleteReplays = deleteReplays, DeletePermanently = deletePermanently, Otherwise = outcome ?? new() },
                (_, e) => { lock (later) later.Add(e); }, log is null ? null : log.Add,
                recycle: path => { recycled?.Add(path); File.Delete(path); return Task.CompletedTask; });
            var sequence = 1;
            foreach (var name in includeMissing ? (string[])["a.mkv", "b.mkv", "missing.mkv"] : ["a.mkv", "b.mkv"])
            {
                _obs.ReplayPath = Path.Combine(folder, name);
                if (name != "missing.mkv") await ReplayAsync(_obs.ReplayPath, validReplays);
                await sink.SendAsync(Event("kill", ++sequence), default);
            }
            await sink.SendAsync(Event("match_ended", ++sequence), default);
            await sink.DisposeAsync();
            return (later.SingleOrDefault(), [.. Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order()]);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    static async Task ReplayAsync(string path, bool valid)
    {
        if (!valid)
        {
            await File.WriteAllTextAsync(path, "");
            return;
        }
        using var ffmpeg = System.Diagnostics.Process.Start("ffmpeg", ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=duration=2:size=64x48:rate=10", path]);
        await ffmpeg.WaitForExitAsync();
        Assert.Equal(0, ffmpeg.ExitCode);
    }

    [Fact]
    public async Task Replay_deletion_waits_for_a_delayed_kill_rule_across_a_settings_save()
    {
        var folder = Directory.CreateTempSubdirectory("mp-delayed-replay-");
        try
        {
            _obs.ReplayPath = Path.Combine(folder.FullName, "replay.mkv");
            File.WriteAllText(_obs.ReplayPath, "");
            var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay", DelaySeconds: 0.3)) with
                { Otherwise = new(FileAction: "delete", DeleteRecording: false, DeleteReplays: true) };
            var recording = new MatchRecording();
            await using var before = new ObsSink(settings, recording: recording);
            await using var after = new ObsSink(settings, recycle: path => throw new NoRecycleBinException("Recycle Bin is off"), recording: recording);

            await before.SendAsync(Event("kill", 1), default);
            await after.SendAsync(Event("match_ended", 2), default);
            await after.DisposeAsync();

            Assert.Empty(folder.GetFiles());
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData(false, "both")]
    [InlineData(true, "redsec")]
    public async Task Missing_Match_end_finishes_saved_and_delayed_replays_of_the_old_Match_across_a_settings_save(
        bool recordMatches, string games)
    {
        var folder = Directory.CreateTempSubdirectory("mp-no-end-replays-");
        try
        {
            var immediate = Path.Combine(folder.FullName, "immediate.mkv");
            var delayed = Path.Combine(folder.FullName, "delayed.mkv");
            var current = Path.Combine(folder.FullName, "current.mkv");
            foreach (var path in new[] { immediate, delayed, current }) File.WriteAllText(path, "");

            var settings = Settings("secret", new("r1", "kill", "save_replay"), new("r2", "knockdown", "save_replay", "{match}-delayed", DelaySeconds: 0.1))
                with { Recording = new(recordMatches, games), Highlight = new(true) };
            settings = settings with { Outcomes = settings.WithOutcome(new("no_end", 5, Replays: new("delete"), Highlight: new("delete"))) };
            var recording = new MatchRecording();
            var recycled = new List<string>();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            void Report(IEventSink _, Exception? error) { if (error is not null) errors.Enqueue(error); }
            await using var old = new ObsSink(settings, Report, recording: recording);
            await using var renewed = new ObsSink(settings with { Highlight = new(false) }, Report,
                recycle: path => { recycled.Add(Path.GetFileName(path)); File.Delete(path); return Task.CompletedTask; }, recording: recording);

            await old.SendAsync(Started("m1", "multiplayer"), default);
            _obs.ReplayPath = immediate;
            await old.SendAsync(Event("kill"), default);
            _obs.ReplayPath = delayed;
            _obs.DelayMs["SaveReplayBuffer"] = 300;
            await old.SendAsync(Event("knockdown"), default);

            await renewed.SendAsync(Started("m2", "multiplayer"), default);
            await renewed.SendAsync(Ended("m1", "multiplayer", "victory", kills: 15), default);
            await renewed.DisposeAsync();

            _obs.ReplayPath = current;
            await renewed.SendAsync(Event("kill") with { MatchId = "m2" }, default);
            await renewed.SendAsync(Ended("m2", "multiplayer"), default);
            await renewed.DisposeAsync();

            Assert.Empty(errors);
            Assert.Equal(["immediate.mkv", "m1-delayed.mkv"], recycled);
            Assert.Equal("current.mkv", Assert.Single(folder.GetFiles()).Name);
            Assert.Equal(["SaveReplayBuffer", "SaveReplayBuffer", "SaveReplayBuffer"], _obs.Requests.Select(r => r.Type));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task An_aborted_match_keeps_its_start_settings_across_a_settings_save()
    {
        var folder = Directory.CreateTempSubdirectory("mp-no-end-replays-off-");
        try
        {
            var immediate = Path.Combine(folder.FullName, "immediate.mkv");
            var delayed = Path.Combine(folder.FullName, "delayed.mkv");
            foreach (var path in new[] { immediate, delayed }) File.WriteAllText(path, "");

            // Both replay actions belong to the first match, whose initial outcome keeps them.
            var off = Settings("secret", new("r1", "kill", "save_replay"), new("r2", "knockdown", "save_replay", DelaySeconds: 0.1));
            Assert.False(off.Highlight.Enabled);
            Assert.DoesNotContain(off.Outcomes, o => o.Replays.Action == "delete");
            var on = off with { Outcomes = off.WithOutcome(new("no_end", 5, Replays: new("delete"))) };

            var recording = new MatchRecording();
            var recycled = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            void Report(IEventSink _, Exception? error) { if (error is not null) errors.Enqueue(error); }
            await using var before = new ObsSink(off, Report, recording: recording);
            await using var after = new ObsSink(on, Report,
                recycle: path => { recycled.Enqueue(Path.GetFileName(path)); File.Delete(path); return Task.CompletedTask; }, recording: recording);

            await before.SendAsync(Started("m1", "multiplayer"), default);
            _obs.ReplayPath = immediate;
            await before.SendAsync(Event("kill") with { MatchId = "m1" }, default);
            _obs.ReplayPath = delayed;
            _obs.DelayMs["SaveReplayBuffer"] = 300;
            await before.SendAsync(Event("knockdown") with { MatchId = "m1" }, default);

            // The settings save happens while the delayed save of m1 still runs; m2 starts without an end of m1.
            await after.SendAsync(Started("m2", "multiplayer"), default);
            await after.DisposeAsync();
            await before.DisposeAsync();

            Assert.Empty(errors);
            Assert.Empty(recycled);
            Assert.Equal(["delayed.mkv", "immediate.mkv"], folder.GetFiles().Select(f => f.Name).Order());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Selected_Outcome_moves_the_recording_and_deletes_its_replay_independently()
    {
        var folder = Directory.CreateTempSubdirectory("mp-outcome-media-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "replay.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            File.WriteAllText(_obs.ReplayPath, "");

            var settings = Recording() with { Rules = [new("r1", "kill", "save_replay")], Replays = new(true) };
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Recording: new("move", "Defeats"), Replays: new("delete"))) };
            await using var sink = new ObsSink(settings, recycle: path => { File.Delete(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "multiplayer"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "multiplayer", "defeat"), default);
            await sink.DisposeAsync();

            Assert.Empty(folder.GetFiles());
            Assert.Equal("rec.mkv", Assert.Single(folder.GetFiles("*.mkv", SearchOption.AllDirectories)).Name);
            Assert.True(File.Exists(Path.Combine(folder.FullName, "Defeats", "rec.mkv")));
            Assert.Equal(["StartRecord", "SaveReplayBuffer", "StopRecord"], _obs.Requests.Select(r => r.Type));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Match_end_handles_the_media_in_order_highlight_video_then_replays_then_recording()
    {
        var folder = Directory.CreateTempSubdirectory("mp-media-order-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            await ReplayAsync(_obs.ReplayPath, valid: true);
            var settings = Recording() with { Rules = [new("r1", "kill", "save_replay")], Replays = new(true), Highlight = new(true) };
            settings = settings with
            {
                Outcomes = settings.WithOutcome(new("otherwise", 4, Recording: new("move", "Rec"), Replays: new("move", "Clips"), Highlight: new("move", "Reels"))),
            };
            var steps = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            await using var sink = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); }, steps.Enqueue);

            await sink.SendAsync(Started("m1", "multiplayer"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "multiplayer", "defeat"), default);
            await sink.DisposeAsync();

            Assert.Empty(errors);
            string[] order = ["Highlight video ", "Replay moved ", "Match Recording moved "];
            Assert.Equal(order, steps.Select(s => order.FirstOrDefault(s.StartsWith) ?? s));
            Assert.StartsWith("Highlights", Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(folder.FullName, "Reels")))));
            Assert.True(File.Exists(Path.Combine(folder.FullName, "Clips", "a.mkv")));
            Assert.True(File.Exists(Path.Combine(folder.FullName, "Rec", "rec.mkv")));
            Assert.Empty(folder.GetFiles());
            Assert.Equal(["StartRecord", "SaveReplayBuffer", "StopRecord"], _obs.Requests.Select(r => r.Type));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Failed_highlight_video_keeps_the_replays_but_still_deletes_the_recording_and_is_reported()
    {
        var folder = Directory.CreateTempSubdirectory("mp-export-failed-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            await ReplayAsync(_obs.ReplayPath, valid: false); // ffmpeg cannot read it
            var settings = Recording() with { Rules = [new("r1", "kill", "save_replay")], Replays = new(true), Highlight = new(true) };
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Recording: new("delete"), Replays: new("delete"))) };
            var recycled = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var reports = new System.Collections.Concurrent.ConcurrentQueue<Exception?>();
            await using var sink = new ObsSink(settings, (_, e) => reports.Enqueue(e),
                recycle: path => { recycled.Enqueue(Path.GetFileName(path)); File.Delete(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "redsec"), default);
            await sink.DisposeAsync();

            Assert.Equal(["rec.mkv"], recycled);
            Assert.Equal("a.mkv", Assert.Single(folder.GetFiles()).Name);
            Assert.Contains("Highlight video", Assert.IsType<ObsException>(Assert.Single(reports)).Message);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(false, "both", 0)]
    [InlineData(true, "redsec", 0)]
    [InlineData(true, "both", 1)]
    public async Task Cleanup_after_the_highlight_video_deletes_replays_only_while_the_replay_medium_is_on_for_the_game(bool replays, string games, int deleted)
    {
        var folder = Directory.CreateTempSubdirectory("mp-export-cleanup-scope-");
        try
        {
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            await ReplayAsync(_obs.ReplayPath, valid: true);
            var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay")) with
                { DeleteReplays = true, Replays = new(replays, games), Highlight = new(true) };
            var recycled = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            await using var sink = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); },
                recycle: path => { recycled.Enqueue(Path.GetFileName(path)); File.Delete(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "multiplayer"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "multiplayer"), default);
            await sink.DisposeAsync();

            Assert.Empty(errors);
            Assert.Equal(deleted, recycled.Count);
            Assert.Equal(1 - deleted, folder.GetFiles("a.mkv").Length);
            Assert.Single(folder.GetFiles("Highlights*"));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(true, true, "")]
    [InlineData(false, true, "Clips")]
    [InlineData(true, false, "")]
    public async Task The_modes_export_cleanup_overrides_move_only_after_a_successful_export(
        bool cleanup, bool valid, string destination)
    {
        var folder = Directory.CreateTempSubdirectory("mp-mode-export-");
        try
        {
            var replay = _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            await ReplayAsync(replay, valid);
            var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay")) with
            {
                Highlight = new(true),
                DeleteReplaysAfterExportRedsec = cleanup,
                DeleteReplaysAfterExportMultiplayer = !cleanup,
                ModeOutcomes = [new ObsOutcomeRule("otherwise", 4, Replays: new("move", "Clips")) { Game = "redsec" }],
            };
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var recycled = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await using var sink = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); },
                recycle: path => { recycled.Enqueue(path); File.Delete(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "redsec"), default);
            await sink.DisposeAsync();

            Assert.Equal(valid && cleanup ? [replay] : [], recycled);
            Assert.Equal(!valid, File.Exists(replay));
            Assert.Equal(destination.Length > 0, File.Exists(Path.Combine(folder.FullName, "Clips", "a.mkv")));
            Assert.Equal(valid ? 0 : 1, errors.Count);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Highlight_video_with_an_invalid_move_folder_is_reported_and_keeps_its_replays()
    {
        var folder = Directory.CreateTempSubdirectory("mp-highlight-bad-folder-");
        try
        {
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            await ReplayAsync(_obs.ReplayPath, valid: true);
            var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay")) with { Highlight = new(true) };
            // The Match has no map, so the folder fills to "\Reels": neither a full path nor relative.
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Replays: new("delete"), Highlight: new("move", @"{map}\Reels"))) };
            var recycled = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            await using var sink = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); },
                recycle: path => { recycled.Enqueue(path); File.Delete(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "multiplayer"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "multiplayer"), default);
            await sink.DisposeAsync();

            Assert.Contains("Highlight video", Assert.IsType<ObsException>(Assert.Single(errors)).Message);
            Assert.Empty(recycled);
            Assert.True(File.Exists(_obs.ReplayPath));
            Assert.Single(folder.GetFiles("Highlights*")); // built into the reel folder instead
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("Reels", "Reels")]
    [InlineData("", "Other")]
    [InlineData("{map}", "Other")]
    public async Task Highlight_video_uses_the_move_folder_or_the_outcome_default_and_keeps_existing_files(string moveFolder, string expectedFolder)
    {
        var folder = Directory.CreateTempSubdirectory("mp-highlight-collision-");
        try
        {
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            await ReplayAsync(_obs.ReplayPath, valid: true);
            var reels = Directory.CreateDirectory(Path.Combine(folder.FullName, expectedFolder));
            var name = $"Highlights {Start.ToLocalTime().ToString("yyyy-MM-dd HH-mm", System.Globalization.CultureInfo.InvariantCulture)} m1";
            var existing = Path.Combine(reels.FullName, name + ".mkv");
            File.WriteAllText(existing, "earlier video");
            var reelFolder = Path.Combine(folder.FullName, "DefaultExport");
            var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay")) with { Highlight = new(true), ReelFolder = reelFolder };
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Highlight: new("move", moveFolder))) };
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            await using var sink = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); });

            await sink.SendAsync(Started("m1", "multiplayer"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "multiplayer"), default);
            await sink.DisposeAsync();

            Assert.Empty(errors);
            Assert.Equal("earlier video", File.ReadAllText(existing));
            Assert.True(new FileInfo(Path.Combine(reels.FullName, name + " (2).mkv")).Length > 0);
            Assert.False(Directory.Exists(reelFolder));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Failed_stop_at_the_Match_end_holds_back_all_media_until_the_next_Match_stopped_the_recording()
    {
        var folder = Directory.CreateTempSubdirectory("mp-failed-stop-media-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            File.WriteAllText(_obs.ReplayPath, "");
            var settings = Recording() with { Rules = [new("r1", "kill", "save_replay")], Replays = new(true) };
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Recording: new("delete"), Replays: new("delete"))) };
            var steps = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            await using var sink = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); },
                recycle: path => { steps.Enqueue("delete " + Path.GetFileName(path)); File.Delete(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Event("kill"), default);
            _obs.Fail["StopRecord"] = 600;
            await Assert.ThrowsAsync<ObsException>(() => sink.SendAsync(Ended("m1", "redsec"), default));
            await sink.DisposeAsync();

            // The recording still runs: the replay must not go before it.
            Assert.Empty(steps);
            Assert.Empty(errors); // reported once, by match_ended
            Assert.True(File.Exists(_obs.ReplayPath));

            _obs.Fail.Remove("StopRecord");
            await sink.SendAsync(Started("m2", "redsec"), default);
            await sink.DisposeAsync();

            Assert.Empty(errors);
            Assert.Equal(["delete a.mkv", "delete rec.mkv"], steps);
            Assert.Equal(["StartRecord", "SaveReplayBuffer", "StopRecord", "StopRecord", "StartRecord"], _obs.Requests.Select(r => r.Type));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Failed_stop_retried_after_a_settings_save_still_builds_the_highlight_video_before_deleting_the_replays()
    {
        var folder = Directory.CreateTempSubdirectory("mp-failed-stop-plan-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            await ReplayAsync(_obs.ReplayPath, valid: true);
            var settings = Recording() with { Rules = [new("r1", "kill", "save_replay")], Replays = new(true), Highlight = new(true) };
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Replays: new("delete"))) };
            var recording = new MatchRecording();
            var steps = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            Func<string, Task> recycle = path => { steps.Enqueue("delete " + Path.GetFileName(path)); File.Delete(path); return Task.CompletedTask; };
            await using var before = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); }, steps.Enqueue, recycle, recording: recording);

            await before.SendAsync(Started("m1", "redsec"), default);
            await before.SendAsync(Event("kill"), default);
            _obs.Fail["StopRecord"] = 600;
            await Assert.ThrowsAsync<ObsException>(() => before.SendAsync(Ended("m1", "redsec"), default));
            await before.DisposeAsync();
            _obs.Fail.Remove("StopRecord");

            // The highlight video is turned off before the next Match retries the stop: m1 keeps what was decided at its end.
            await using var after = new ObsSink(settings with { Highlight = new(false) }, (_, e) => { if (e is not null) errors.Enqueue(e); },
                steps.Enqueue, recycle, recording: recording);
            await after.SendAsync(Started("m2", "redsec"), default);
            await after.DisposeAsync();

            Assert.Empty(errors);
            string[] order = ["Match Recording stopped ", "Highlight video ", "delete a.mkv"];
            Assert.Equal(order, steps.Select(s => order.FirstOrDefault(s.StartsWith) ?? s));
            Assert.Single(folder.GetFiles("Highlights*"));
            Assert.False(File.Exists(_obs.ReplayPath));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(100)] // OBS A confirms the retry.
    [InlineData(600)] // OBS A rejects the retry.
    [InlineData(500)] // OutputRunning is not confirmation that StopRecord succeeded.
    [InlineData(501)] // Already stopped, but the original stop and its file were never confirmed.
    public async Task Failed_stop_after_switching_OBS_retries_only_on_the_original_instance(int retryCode)
    {
        using var other = new FakeObs("secret") { RecordActive = true };
        other.Fail["StartRecord"] = 500; // OBS B was already recording when the settings changed.
        var folder = Directory.CreateTempSubdirectory("mp-failed-stop-obs-switch-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "obs-a.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "replay-a.mkv");
            other.RecordPath = Path.Combine(folder.FullName, "obs-b.mkv");
            foreach (var path in new[] { _obs.RecordPath, _obs.ReplayPath, other.RecordPath })
                File.WriteAllText(path, path);

            var settings = Recording() with { Rules = [new("r1", "kill", "save_replay")], Replays = new(true) };
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Recording: new("delete"), Replays: new("delete"))) };
            var recording = new MatchRecording();
            var deleted = new List<string>();
            Task Recycle(string path)
            {
                deleted.Add(path);
                File.Delete(path);
                return Task.CompletedTask;
            }

            await using var before = new ObsSink(settings, recycle: Recycle, recording: recording);
            await before.SendAsync(Started("m1", "redsec"), default);
            await before.SendAsync(Event("kill"), default);
            _obs.Fail["StopRecord"] = 600;
            await Assert.ThrowsAsync<ObsException>(() => before.SendAsync(Ended("m1", "redsec"), default));
            Assert.Empty(deleted);

            _obs.Fail["StopRecord"] = retryCode;
            await using var after = new ObsSink(settings with { Port = other.Port }, recycle: Recycle, recording: recording);
            var startNextMatch = () => after.SendAsync(Started("m2", "redsec"), default);
            if (retryCode == 100)
            {
                await startNextMatch();
                Assert.Equal(new[] { _obs.ReplayPath, _obs.RecordPath }, deleted);
            }
            else
            {
                var conflict = await Assert.ThrowsAsync<ObsException>(startNextMatch);
                Assert.Contains($"127.0.0.1:{_obs.Port}", conflict.Message);
                Assert.Contains($"127.0.0.1:{other.Port}", conflict.Message);
                Assert.Contains("did not confirm the stop", conflict.Message);
                Assert.Empty(deleted);
                Assert.True(File.Exists(_obs.RecordPath));
                Assert.True(File.Exists(_obs.ReplayPath));
            }

            Assert.Equal(["StartRecord", "SaveReplayBuffer", "StopRecord", "StopRecord"], _obs.Requests.Select(r => r.Type));
            Assert.Equal(["StartRecord"], other.Requests.Select(r => r.Type));
            Assert.Equal(other.RecordPath, File.ReadAllText(other.RecordPath));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(false, "both", false, "multiplayer", 0)]
    [InlineData(true, "redsec", false, "multiplayer", 0)]
    [InlineData(true, "redsec", false, "redsec", 1)]
    [InlineData(true, "both", false, "multiplayer", 1)]
    [InlineData(false, "both", true, "multiplayer", 1)]
    public async Task Replays_are_saved_only_while_the_replay_medium_or_the_highlight_video_is_on_for_the_game(
        bool replays, string games, bool highlight, string game, int saves)
    {
        var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay")) with { Replays = new(replays, games), Highlight = new(highlight) };
        await using var sink = new ObsSink(settings);

        await sink.SendAsync(Started("m1", game), default);
        await sink.SendAsync(Event("kill"), default);

        Assert.Equal(saves, _obs.Requests.Count(r => r.Type == "SaveReplayBuffer"));
    }

    [Theory]
    [InlineData(true, "multiplayer", 2)]
    [InlineData(true, "redsec", 0)]
    [InlineData(false, "multiplayer", 0)]
    public async Task Kills_outside_a_match_use_the_multiplayer_replay_scope(bool enabled, string games, int saves)
    {
        var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay")) with { Replays = new(enabled, games) };
        await using var sink = new ObsSink(settings);

        await sink.SendAsync(Event("kill", sequence: 2) with { MatchId = null }, default);
        await sink.SendAsync(Event("kill", sequence: 3) with { MatchId = null }, default);

        Assert.Equal(Enumerable.Repeat("SaveReplayBuffer", saves), _obs.Requests.Select(r => r.Type));
    }

    [Theory]
    [InlineData(false, "both")]
    [InlineData(true, "redsec")]
    public async Task Replays_saved_only_for_the_highlight_video_get_no_replay_action(bool replays, string games)
    {
        var folder = Directory.CreateTempSubdirectory("mp-highlight-only-");
        try
        {
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.ReplayPath, "");
            // The highlight video is on but not built for this Outcome, so only the replay medium could touch the clip.
            var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay")) with { Replays = new(replays, games), Highlight = new(true) };
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Replays: new("delete"), Highlight: new("delete"))) };
            var recycled = new List<string>();
            await using var sink = new ObsSink(settings, recycle: path => { recycled.Add(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "multiplayer"), default);
            await sink.SendAsync(Event("kill"), default);
            await sink.SendAsync(Ended("m1", "multiplayer"), default);
            await sink.DisposeAsync();

            Assert.Equal(["SaveReplayBuffer"], _obs.Requests.Select(r => r.Type));
            Assert.Empty(recycled);
            Assert.Equal("a.mkv", Assert.Single(folder.GetFiles()).Name);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Outcome_shortcut_keeps_the_recording_and_uses_the_delayed_replay_for_the_highlight_before_deleting_it()
    {
        var folder = Directory.CreateTempSubdirectory("mp-shortcut-media-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            await ReplayAsync(_obs.ReplayPath, valid: true);
            var settings = Recording() with
            {
                Rules = [new("r1", "match_ended", "save_replay", DelaySeconds: 0.1)],
                Replays = new(true),
                Highlight = new(true),
            };
            settings = settings with
            {
                Outcomes = settings.WithOutcome(new("victory", 1, Replays: new("delete"),
                    Highlight: new("move", "Reels"), Shortcut: "Ctrl+Alt+F9")),
            };
            var steps = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await using var sink = new ObsSink(settings, log: steps.Enqueue, press: key => steps.Enqueue("press " + key),
                recycle: path => { steps.Enqueue("delete " + Path.GetFileName(path)); File.Delete(path); return Task.CompletedTask; });

            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Ended("m1", "redsec", "victory"), default);
            await sink.DisposeAsync();

            var highlight = Assert.Single(Directory.GetFiles(Path.Combine(folder.FullName, "Reels")));
            var logLines = steps.ToArray();
            Assert.Equal(3, logLines.Length);
            Assert.Equal("press Ctrl+Alt+F9", logLines[0]);
            Assert.StartsWith($"Highlight video {highlight} (encoder: ", logLines[1]);
            Assert.EndsWith(")", logLines[1]);
            Assert.Equal("delete a.mkv", logLines[2]);
            Assert.Equal("rec.mkv", Assert.Single(folder.GetFiles()).Name);
            Assert.Equal(["StartRecord", "SaveReplayBuffer"], _obs.Requests.Select(r => r.Type));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Highlight_video_logs_encoder_and_any_cpu_fallback_reason()
    {
        var log = new List<string>();
        var (error, files) = await HighlightVideoAsync(deleteReplays: false, validReplays: true, includeMissing: false, log: log);

        Assert.Null(error);
        var highlight = Assert.Single(files, f => f.StartsWith("Highlights"));
        var line = Assert.Single(log, l => l.StartsWith("Highlight video "));
        Assert.Contains(highlight, line);
        Assert.Matches(@"\(encoder: (h264_nvenc|h264_amf|h264_qsv|libx264)(, CPU fallback.+)?\)$", line);
        if (line.Contains("(encoder: libx264"))
            Assert.Contains("CPU fallback", line);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(120, true)]
    [InlineData(0, false)]
    public async Task Failed_outcome_shortcut_on_an_external_recording_keeps_all_media_and_reports_once(int victorySeconds, bool background)
    {
        var folder = Directory.CreateTempSubdirectory("mp-failed-shortcut-");
        try
        {
            _obs.RecordActive = true;
            _obs.Fail["StartRecord"] = 500;
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            await ReplayAsync(_obs.ReplayPath, valid: true);
            var settings = Recording() with
            {
                VictorySeconds = victorySeconds,
                Rules = [new("r1", "match_ended", "save_replay", DelaySeconds: 0.1)],
                Replays = new(true),
                Highlight = new(true),
            };
            settings = settings with
            {
                Outcomes = settings.WithOutcome(new("victory", 1, Replays: new("delete"),
                    Highlight: new("move", "Reels"), Shortcut: "Ctrl+Alt+F9")),
            };
            var failure = new InvalidOperationException("Windows did not press the shortcut.");
            var reports = new System.Collections.Concurrent.ConcurrentQueue<Exception?>();
            var recycled = new List<string>();
            var recording = new MatchRecording();
            await using var sink = new ObsSink(settings, background ? (_, e) => reports.Enqueue(e) : null,
                press: _ => throw failure, recycle: path => { recycled.Add(path); File.Delete(path); return Task.CompletedTask; },
                recording: recording);
            await using var renewed = new ObsSink(settings, (_, e) => reports.Enqueue(e), recording: recording);

            var ended = Ended("m1", "redsec", "victory");
            await sink.SendAsync(Started("m1", "redsec"), default);
            if (background)
                await sink.SendAsync(ended, default);
            else
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => sink.SendAsync(ended, default)));
            await renewed.SendAsync(ended, default);
            await recording.EndNowAsync();
            await sink.DisposeAsync();
            await renewed.DisposeAsync();

            if (background) Assert.Same(failure, Assert.Single(reports));
            else Assert.Empty(reports);
            Assert.Empty(recycled);
            Assert.Empty(recording.DelayedReplays);
            Assert.Empty(recording.Replays);
            Assert.Empty(folder.GetDirectories());
            Assert.Equal(["a.mkv", "rec.mkv"], folder.GetFiles().Select(f => f.Name).Order());
            Assert.True(_obs.RecordActive);
            Assert.Equal(["StartRecord", "SaveReplayBuffer"], _obs.Requests.Select(r => r.Type));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Replay_reported_twice_is_moved_once()
    {
        var folder = Directory.CreateTempSubdirectory("mp-replay-once-");
        try
        {
            _obs.ReplayPath = Path.Combine(folder.FullName, "a.mkv");
            File.WriteAllText(_obs.ReplayPath, "");
            // Two triggers for the same kill; OBS reports the same file for both.
            var settings = Settings("secret", new ObsRule("r1", "kill", "save_replay"), new ObsRule("r2", "kill", "save_replay", DelaySeconds: 0.1));
            settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Replays: new("move", "Clips"))) };
            var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var recording = new MatchRecording();
            await using var before = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); }, recording: recording);
            await using var after = new ObsSink(settings, (_, e) => { if (e is not null) errors.Enqueue(e); }, recording: recording);

            await before.SendAsync(Started("m1", "redsec"), default);
            await before.SendAsync(Event("kill"), default);
            await after.SendAsync(Ended("m1", "redsec"), default); // a settings save between the kill and the end
            await after.DisposeAsync();
            await before.DisposeAsync();

            Assert.Empty(errors);
            Assert.Equal(2, _obs.Requests.Count(r => r.Type == "SaveReplayBuffer"));
            Assert.Equal(["a.mkv"], Directory.GetFiles(Path.Combine(folder.FullName, "Clips")).Select(Path.GetFileName));
            Assert.Empty(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Rules_for_the_Game_Event_run_as_OBS_requests_after_authenticating()
    {
        var sink = new ObsSink(Settings("secret",
            new("r1", "match_started", "start_recording"),
            new("r2", "kill", "save_replay"),
            new("r3", "kill", "switch_scene", "Highlight")));

        await sink.SendAsync(Event("kill"), default);

        Assert.True(_obs.Authenticated);
        Assert.Equal(["SaveReplayBuffer", "SetCurrentProgramScene"], _obs.Requests.Select(r => r.Type));
        Assert.Equal("Highlight", (string?)_obs.Requests[1].Data!["sceneName"]);
    }

    [Fact]
    public async Task Migrated_rule_starts_the_replay_buffer_before_saving()
    {
        var plugin = JsonNode.Parse($$"""
            {"id":"obs","enabled":true,"config":{"host":"127.0.0.1","port":{{_obs.Port}},"password":"secret"},
             "rules":[{"id":"start","event":"kill","action":"start_replay_buffer"},{"id":"save","event":"kill","action":"save_replay"}]}
            """)!.AsObject();
        await using var sink = new ObsSink(UiHub.ObsFrom(plugin));

        await sink.SendAsync(Event("kill"), default);

        Assert.Equal(["StartReplayBuffer", "SaveReplayBuffer"], _obs.Requests.Select(r => r.Type));
    }

    [Theory]
    [InlineData("victory", "redsec", 1)]
    [InlineData("victory", "multiplayer", 0)]
    [InlineData("defeat", "redsec", 0)]
    public async Task Redsec_victory_rule_runs_only_for_a_won_REDSEC_Match(string result, string game, int requests)
    {
        var sink = new ObsSink(Settings("secret", new ObsRule("r1", "redsec_victory", "save_replay")));

        await sink.SendAsync(new GameEvent("match_ended", "m1", 2, Start, new Dictionary<string, string> { ["result"] = result, ["game"] = game }), default);

        Assert.Equal(requests, _obs.Requests.Count(r => r.Type == "SaveReplayBuffer"));
    }

    static GameEvent Started(string match, string game) => new("match_started", match, 1, Start, new Dictionary<string, string> { ["game"] = game });

    static GameEvent Ended(string match, string game, string result = "unknown", int kills = 0, string reason = "end_screen") =>
        new("match_ended", match, 9, Start, new Dictionary<string, string> { ["result"] = result, ["reason"] = reason, ["kills"] = kills.ToString(), ["game"] = game });

    ObsSettings Recording(string games = "both") => Settings() with { RecordMatches = true, RecordGames = games, VictorySeconds = 0 };

    [Theory]
    [InlineData("redsec")]
    [InlineData("multiplayer")]
    public async Task Victory_keeps_recording_for_the_set_seconds(string game)
    {
        var done = new TaskCompletionSource<Exception?>();
        var sink = new ObsSink(Recording() with { VictorySeconds = 1 }, (_, e) => done.TrySetResult(e));
        await sink.SendAsync(Started("m1", game), default);

        await sink.SendAsync(Ended("m1", game, "victory"), default);

        Assert.Equal(["StartRecord"], _obs.Requests.Select(r => r.Type));
        Assert.Null(await done.Task.WaitAsync(Patience));
        Assert.Equal(["StartRecord", "StopRecord"], _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task Next_Match_ends_a_recording_still_running_after_a_Victory_and_gets_its_own()
    {
        var log = new List<string>();
        var sink = new ObsSink(Recording() with { VictorySeconds = 120 }, (_, _) => { }, log.Add);
        await sink.SendAsync(Started("m1", "redsec"), default);
        await sink.SendAsync(Ended("m1", "redsec", "victory"), default);

        await sink.SendAsync(Started("m2", "redsec"), default).WaitAsync(Patience);

        Assert.Equal(["StartRecord", "StopRecord", "StartRecord"], _obs.Requests.Select(r => r.Type));
        Assert.Empty(log);
    }

    [Theory]
    [InlineData("redsec", "defeat")]
    [InlineData("multiplayer", "defeat")]
    public async Task Defeat_stops_recording_immediately(string game, string result)
    {
        var sink = new ObsSink(Recording() with { VictorySeconds = 120 }, (_, _) => { });
        await sink.SendAsync(Started("m1", game), default);

        await sink.SendAsync(Ended("m1", game, result), default);

        Assert.Equal(["StartRecord", "StopRecord"], _obs.Requests.Select(r => r.Type));
    }

    [Theory]
    [InlineData("network share without a Recycle Bin")]
    [InlineData("the Recycle Bin is turned off for this drive")]
    public async Task Recording_without_a_Recycle_Bin_is_deleted_for_good_with_a_warning(string reason)
    {
        var settings = Recording() with { Otherwise = new("matchpulse", "delete") };

        var (files, log) = await RecordedMatchAsync(settings, Ended("m1", "redsec"), _ => throw new NoRecycleBinException(reason));

        Assert.Empty(files);
        Assert.Contains(reason, Assert.Single(log));
    }

    [Theory]
    [InlineData("both", "multiplayer", true)]
    [InlineData("redsec", "redsec", true)]
    [InlineData("redsec", "multiplayer", false)]
    [InlineData("multiplayer", "redsec", false)]
    public async Task Every_Match_of_the_selected_games_is_recorded_from_its_start_to_its_end(string games, string game, bool recorded)
    {
        var sink = new ObsSink(Recording(games));

        await sink.SendAsync(Started("m1", game), default);
        await sink.SendAsync(Ended("m1", game), default);

        Assert.Equal(recorded ? ["StartRecord", "StopRecord"] : [], _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task The_same_outcome_can_move_one_modes_recording_and_keep_the_other()
    {
        var settings = Recording() with
        {
            ModeOutcomes =
            [
                new ObsOutcomeRule("otherwise", 4, Recording: new("move", "REDSEC")) { Game = "redsec" },
                new ObsOutcomeRule("otherwise", 4) { Game = "multiplayer" },
            ],
        };

        var (redsec, _) = await RecordedMatchAsync(settings, Ended("m1", "redsec"));
        var (multiplayer, _) = await RecordedMatchAsync(settings, Ended("m2", "multiplayer"));

        Assert.Equal(["REDSEC/2026-11-23 20-00-00.mkv"], redsec);
        Assert.Equal(["2026-11-23 20-00-00.mkv"], multiplayer);
    }

    [Theory]
    [InlineData("redsec", 5, true)]
    [InlineData("redsec", 4, false)]
    [InlineData("multiplayer", 9, true)]
    [InlineData("multiplayer", 8, false)]
    public async Task The_kills_Outcome_moves_recordings_that_meet_the_modes_threshold(string game, int kills, bool moved)
    {
        var settings = Recording() with { KillThresholdRedsec = 5, KillThresholdMultiplayer = 9 };
        settings = settings with { Outcomes = [new("kills", 2, Recording: new("move", "Kills")), new("otherwise", 4), new("no_end", 5)] };

        var (files, _) = await RecordedMatchAsync(settings, Ended("m1", game, kills: kills));

        Assert.Equal(moved ? ["Kills/2026-11-23 20-00-00.mkv"] : ["2026-11-23 20-00-00.mkv"], files);
    }

    // Records one Match in a temporary folder with the Outcome settings; returns the files left there (relative paths) and the log.
    async Task<(string[] Files, List<string> Log)> RecordedMatchAsync(ObsSettings settings, GameEvent ended, Func<string, Task>? recycle = null, params string[] existing)
    {
        var folder = Directory.CreateTempSubdirectory("mp-recordings-").FullName;
        try
        {
            _obs.RecordPath = Path.Combine(folder, "2026-11-23 20-00-00.mkv").Replace('\\', '/'); // OBS reports forward slashes
            File.WriteAllText(_obs.RecordPath, "");
            foreach (var file in existing) File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!).FullName + "/" + Path.GetFileName(file), "");
            var log = new List<string>();
            var done = new TaskCompletionSource<Exception?>();
            var sink = new ObsSink(settings, (_, e) => done.TrySetResult(e), log.Add, recycle);

            await sink.SendAsync(Started(ended.MatchId!, ended.Data["game"]), default);
            await sink.SendAsync(ended, default);
            // The Outcome's file action runs in the background and reports to later.
            if (settings.OutcomeOf(ended).Recording.Action is "move" or "delete"
                && await done.Task.WaitAsync(Patience) is { } error)
                throw error;

            return ([.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Order()], log);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Recording_without_a_folder_is_moved_to_the_folder_of_its_Outcome_next_to_one_of_the_same_name()
    {
        var settings = Recording() with { Victory = new("matchpulse", "move"), Kills = new("matchpulse", "move"), KillThreshold = 3 };

        var (victory, _) = await RecordedMatchAsync(settings, Ended("m1", "redsec", "victory"), existing: "Victory/2026-11-23 20-00-00.mkv");
        var (kills, _) = await RecordedMatchAsync(settings, Ended("m1", "multiplayer", "defeat", kills: 3));

        Assert.Equal(["Victory/2026-11-23 20-00-00 (2).mkv", "Victory/2026-11-23 20-00-00.mkv"], victory);
        Assert.Equal(["3+ Kills/2026-11-23 20-00-00.mkv"], kills);
    }

    [Fact]
    public async Task Recording_is_moved_to_a_folder_filled_from_the_end_of_its_Match()
    {
        var absolute = Path.Combine(Path.GetTempPath(), $"mp-absolute-{Guid.NewGuid():N}");
        try
        {
            var (relative, log) = await RecordedMatchAsync(Recording() with { Otherwise = new("matchpulse", "move", "{result}/{date}") }, Ended("m1", "redsec"));
            await RecordedMatchAsync(Recording() with { Otherwise = new("matchpulse", "move", absolute) }, Ended("m1", "redsec"));

            Assert.Equal(["unknown/2026-11-23/2026-11-23 20-00-00.mkv"], relative);
            Assert.Contains("moved", Assert.Single(log));
            Assert.Equal(["2026-11-23 20-00-00.mkv"], Directory.GetFiles(absolute).Select(Path.GetFileName));
        }
        finally
        {
            if (Directory.Exists(absolute)) Directory.Delete(absolute, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleted_recording_goes_to_the_Recycle_Bin_or_is_deleted_for_good_when_too_big(bool tooBig)
    {
        var recycled = new List<string>();
        var settings = Recording() with { Otherwise = new("matchpulse", "delete") };

        var (files, log) = await RecordedMatchAsync(settings, Ended("m1", "redsec"), path =>
        {
            if (tooBig) throw new TooBigForRecycleBinException("too big");
            recycled.Add(path);
            File.Delete(path);
            return Task.CompletedTask;
        });

        Assert.Empty(files);
        Assert.Equal(tooBig ? 0 : 1, recycled.Count);
        if (!tooBig) Assert.True(Path.IsPathFullyQualified(recycled[0]) && !recycled[0].Contains('/'));
        Assert.Equal(tooBig ? 1 : 0, log.Count);
    }

    [Theory]
    [InlineData("redsec")]
    [InlineData("multiplayer")]
    public async Task Delete_permanently_deletes_the_recording_without_the_Recycle_Bin_and_without_a_warning(string game)
    {
        var recycled = new List<string>();
        var settings = Recording() with { Otherwise = new("matchpulse", "delete"), DeletePermanently = true };

        var (files, log) = await RecordedMatchAsync(settings, Ended("m1", game), path =>
        {
            recycled.Add(path);
            File.Delete(path);
            return Task.CompletedTask;
        });

        Assert.Empty(files);
        Assert.Empty(recycled); // the Recycle Bin is not asked for at all
        Assert.EndsWith("deleted for good.", Assert.Single(log));
        Assert.DoesNotContain("Warning", log[0]);
    }

    [Fact]
    public async Task Delete_permanently_deletes_the_replays_of_a_Match_without_the_Recycle_Bin()
    {
        var folder = Directory.CreateTempSubdirectory("mp-replays-").FullName;
        try
        {
            var later = new List<Exception?>();
            var recycled = new List<string>();
            var log = new List<string>();
            await using var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay")) with
                { Otherwise = new ObsOutcome(FileAction: "delete", DeleteRecording: false, DeleteReplays: true), DeletePermanently = true },
                (_, e) => { lock (later) later.Add(e); }, log.Add,
                recycle: path => { recycled.Add(path); File.Delete(path); return Task.CompletedTask; });
            var sequence = 1;
            foreach (var name in new[] { "a.mkv", "b.mkv" })
            {
                _obs.ReplayPath = Path.Combine(folder, name);
                File.WriteAllText(_obs.ReplayPath, "");
                await sink.SendAsync(Event("kill", ++sequence), default);
            }

            await sink.SendAsync(Event("match_ended", ++sequence), default);
            await sink.DisposeAsync();

            Assert.Null(later.SingleOrDefault());
            Assert.Empty(Directory.GetFiles(folder));
            Assert.Empty(recycled);
            Assert.Equal(2, log.Count(line => line.EndsWith("deleted for good.")));
            Assert.DoesNotContain(log, line => line.Contains("Warning"));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Delete_permanently_still_keeps_the_group_when_one_replay_is_missing_or_locked()
    {
        var folder = Directory.CreateTempSubdirectory("mp-replays-").FullName;
        try
        {
            var later = new List<Exception?>();
            var recycled = new List<string>();
            await using var sink = new ObsSink(Settings("secret", new ObsRule("r1", "kill", "save_replay")) with
                { Otherwise = new ObsOutcome(FileAction: "delete", DeleteRecording: false, DeleteReplays: true), DeletePermanently = true },
                (_, e) => { lock (later) later.Add(e); },
                recycle: path => { recycled.Add(path); File.Delete(path); return Task.CompletedTask; });
            var sequence = 1;
            foreach (var name in new[] { "a.mkv", "b.mkv" })
            {
                _obs.ReplayPath = Path.Combine(folder, name);
                File.WriteAllText(_obs.ReplayPath, "");
                await sink.SendAsync(Event("kill", ++sequence), default);
            }

            using (new FileStream(Path.Combine(folder, "b.mkv"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await sink.SendAsync(Event("match_ended", ++sequence), default);
                await sink.DisposeAsync();
            }

            Assert.Contains(Path.Combine(folder, "b.mkv"), Assert.IsType<ObsException>(later.SingleOrDefault()).Message);
            Assert.Equal(["a.mkv", "b.mkv"], Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order());
            Assert.Empty(recycled);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Recording_stays_when_the_matching_rule_only_deletes_other_media()
    {
        var settings = Recording() with { Otherwise = new(FileAction: "delete", DeleteRecording: false, DeleteReplays: true) };
        var (files, _) = await RecordedMatchAsync(settings, Ended("m1", "redsec"), _ => throw new InvalidOperationException());

        Assert.Single(files);
    }

    [Fact]
    public async Task Recording_the_Recycle_Bin_refuses_for_another_reason_is_an_error_and_not_deleted_for_good()
    {
        var settings = Recording() with { Otherwise = new("matchpulse", "delete") };

        var error = await Assert.ThrowsAsync<IOException>(() => RecordedMatchAsync(settings, Ended("m1", "redsec"), _ => throw new IOException("refused")));

        Assert.Equal("refused", error.Message);
    }

    [Fact]
    public async Task Recording_still_held_by_OBS_is_moved_once_OBS_lets_go_of_it()
    {
        FileStream? held = null;
        var folder = Directory.CreateTempSubdirectory("mp-held-").FullName;
        try
        {
            _obs.RecordPath = Path.Combine(folder, "rec.mkv");
            held = new FileStream(_obs.RecordPath, FileMode.Create, FileAccess.Write, FileShare.None); // OBS still writes it
            var done = new TaskCompletionSource<Exception?>();
            var sink = new ObsSink(Recording() with { Otherwise = new("matchpulse", "move") }, (_, e) => done.TrySetResult(e));
            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Ended("m1", "redsec"), default);
            await Task.Delay(1500);
            held.Dispose();

            Assert.Null(await done.Task.WaitAsync(Patience));
            Assert.True(File.Exists(Path.Combine(folder, "Other", "rec.mkv")));
        }
        finally
        {
            held?.Dispose();
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Recording_is_moved_to_a_folder_with_invalid_characters_replaced_or_named_after_its_Outcome_when_empty()
    {
        var ended = Ended("m1", "redsec") with { Data = new Dictionary<string, string>(Ended("m1", "redsec").Data) { ["map"] = "MIRAK-TAL: FLUSSUFER" } };

        var (filled, _) = await RecordedMatchAsync(Recording() with { Otherwise = new("matchpulse", "move", "{map}/{result}") }, ended);
        var (empty, _) = await RecordedMatchAsync(Recording() with { Otherwise = new("matchpulse", "move", "{mode}") }, ended);

        Assert.Equal(["MIRAK-TAL_ FLUSSUFER/unknown/2026-11-23 20-00-00.mkv"], filled);
        Assert.Equal(["Other/2026-11-23 20-00-00.mkv"], empty);
    }

    [Fact]
    public async Task Outcome_file_action_runs_in_the_background_after_the_rules_of_match_ended()
    {
        var gate = new TaskCompletionSource();
        var done = new TaskCompletionSource<Exception?>();
        var folder = Directory.CreateTempSubdirectory("mp-recordings-").FullName;
        try
        {
            _obs.RecordPath = Path.Combine(folder, "rec.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            var sink = new ObsSink(Settings("secret", new ObsRule("r1", "match_ended", "switch_scene", "Lobby")) with { RecordMatches = true, Otherwise = new("matchpulse", "delete") },
                (_, e) => done.TrySetResult(e), recycle: _ => gate.Task);

            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Ended("m1", "redsec"), default).WaitAsync(Patience); // not held up by the file action (the gate stays shut until below)

            Assert.Equal(["StartRecord", "StopRecord", "SetCurrentProgramScene"], _obs.Requests.Select(r => r.Type));
            Assert.False(done.Task.IsCompleted);
            gate.SetResult();
            Assert.Null(await done.Task.WaitAsync(Patience));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Failed_recording_and_failed_rule_are_both_reported()
    {
        var sink = new ObsSink(Settings("secret", new ObsRule("r1", "match_ended", "switch_scene", "Lobby")) with { RecordMatches = true });
        await sink.SendAsync(Started("m1", "redsec"), default);
        _obs.Fail["StopRecord"] = 600;
        _obs.Fail["SetCurrentProgramScene"] = 600;

        var error = await Assert.ThrowsAsync<AggregateException>(() => sink.SendAsync(Ended("m1", "redsec"), default));

        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.Contains("StopRecord", error.InnerExceptions[0].Message);
        Assert.Contains("SetCurrentProgramScene", error.InnerExceptions[1].Message);
    }

    [Fact]
    public async Task Recording_survives_a_settings_save_and_is_stopped_by_the_new_OBS_plugin()
    {
        var recording = new MatchRecording();
        using var http = new HttpClient();
        var settings = Recording();
        IEventSink Obs(ObsSettings obs) => Program.Sinks(new Config([], Obs: obs), http, recording: recording).OfType<ObsSink>().Single();

        await Obs(settings).SendAsync(Started("m1", "redsec"), default);
        await Obs(settings with { Recording = new(false) }).SendAsync(Ended("m1", "redsec"), default);

        Assert.Equal(["StartRecord", "StopRecord"], _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task Recording_is_still_stopped_at_the_next_Match_when_stopping_it_failed()
    {
        var log = new List<string>();
        var sink = new ObsSink(Recording(), log: log.Add);
        await sink.SendAsync(Started("m1", "redsec"), default);
        _obs.Fail["StopRecord"] = 600;
        await Assert.ThrowsAsync<ObsException>(() => sink.SendAsync(Started("m2", "redsec"), default));
        _obs.Fail.Remove("StopRecord");

        await sink.SendAsync(Started("m3", "redsec"), default);

        Assert.Equal(["StartRecord", "StopRecord", "StopRecord", "StartRecord"], _obs.Requests.Select(r => r.Type));
        Assert.Single(log);
    }

    [Theory]
    [InlineData(false, 0, new[] { "StartRecord", "GetRecordStatus", "StartRecord" }, 0)]
    [InlineData(true, 3_600_000, new[] { "StartRecord", "GetRecordStatus", "StopRecord", "StartRecord" }, 1)]
    [InlineData(true, 0, new[] { "StartRecord", "GetRecordStatus", "StartRecord" }, 0)] // the Player started a new one by hand
    public async Task Recording_OBS_did_not_stop_for_its_Outcome_is_stopped_at_the_next_Match_and_logged(bool stillRecording, long durationMs, string[] requests, int logged)
    {
        var log = new List<string>();
        var sink = new ObsSink(Recording() with { Victory = new("obs", Shortcut: "Ctrl+Alt+F9") }, log: log.Add, press: _ => { });
        await sink.SendAsync(Started("m1", "redsec"), default);
        await sink.SendAsync(Ended("m1", "redsec", "victory"), default);
        _obs.RecordActive = stillRecording;
        _obs.RecordDurationMs = durationMs;

        await sink.SendAsync(Started("m2", "redsec"), default);

        Assert.Equal(requests, _obs.Requests.Select(r => r.Type));
        Assert.Equal(logged, log.Count);
    }

    [Fact]
    public async Task OBS_not_answering_after_an_Outcome_handled_by_OBS_is_taken_as_not_recording_and_checked_once()
    {
        var sink = new ObsSink(Recording("redsec") with { Victory = new("obs", Shortcut: "Ctrl+Alt+F9") }, press: _ => { });
        await sink.SendAsync(Started("m1", "redsec"), default);
        await sink.SendAsync(Ended("m1", "redsec", "victory"), default);
        _obs.Fail["GetRecordStatus"] = 600;

        await sink.SendAsync(Started("m2", "multiplayer"), default);
        await sink.SendAsync(Started("m3", "multiplayer"), default);

        Assert.Equal(["StartRecord", "GetRecordStatus"], _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task Start_waits_for_a_successful_stop_if_OBS_left_the_previous_recording_running()
    {
        var sink = new ObsSink(Recording() with { Victory = new("obs", Shortcut: "Ctrl+Alt+F9") }, press: _ => { });
        await sink.SendAsync(Started("m1", "redsec"), default);
        await sink.SendAsync(Ended("m1", "redsec", "victory"), default);
        _obs.RecordActive = true;
        _obs.RecordDurationMs = 3_600_000;
        _obs.Fail["StopRecord"] = 600;

        await Assert.ThrowsAsync<ObsException>(() => sink.SendAsync(Started("m2", "redsec"), default));
        _obs.Fail.Remove("StopRecord");
        await sink.SendAsync(Started("m3", "redsec"), default);

        Assert.Equal(["StartRecord", "GetRecordStatus", "StopRecord", "GetRecordStatus", "StopRecord", "StartRecord"],
            _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task Recording_whose_stop_failed_at_its_Match_end_is_stopped_at_the_next_Match_without_claiming_it_had_no_end()
    {
        var log = new List<string>();
        var sink = new ObsSink(Recording(), log: log.Add);
        await sink.SendAsync(Started("m1", "redsec"), default);
        _obs.Fail["StopRecord"] = 600;
        await Assert.ThrowsAsync<ObsException>(() => sink.SendAsync(Ended("m1", "redsec"), default));
        _obs.Fail.Remove("StopRecord");

        await sink.SendAsync(Started("m2", "redsec"), default);

        Assert.DoesNotContain("no end", Assert.Single(log));
    }

    [Fact]
    public async Task Old_and_new_OBS_plugin_after_a_settings_save_change_the_Match_Recording_one_after_the_other()
    {
        var recording = new MatchRecording();
        var log = new List<string>();
        var old = new ObsSink(Recording(), log: log.Add, recording: recording);
        var renewed = new ObsSink(Recording(), log: log.Add, recording: recording);
        await old.SendAsync(Started("m1", "redsec"), default);
        _obs.DelayMs["StopRecord"] = 500;

        var ending = old.SendAsync(Ended("m1", "redsec"), default);
        // The old plugin's StopRecord is with OBS (answered after 500 ms) before the new plugin starts the next Match.
        await Until(() => { lock (_obs.Requests) return _obs.Requests.Any(r => r.Type == "StopRecord"); });
        await renewed.SendAsync(Started("m2", "redsec"), default);
        await ending;

        Assert.Equal(["StartRecord", "StopRecord", "StartRecord"], _obs.Requests.Select(r => r.Type));
        Assert.Empty(log);
    }

    [Fact]
    public async Task Replacing_OBS_delivers_the_queued_Victory_before_the_new_Match_starts()
    {
        var recording = new MatchRecording();
        var log = new List<string>();
        var settings = Recording() with { VictorySeconds = 120 };
        var old = new ObsSink(settings, (_, _) => { }, log.Add, recording: recording);
        var renewed = new ObsSink(settings, (_, _) => { }, log.Add, recording: recording);
        _obs.DelayMs["StartRecord"] = 300;
        var dispatcher = new EventDispatcher([old], Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        dispatcher.Dispatch(Started("m1", "multiplayer"));
        await Until(() => { lock (_obs.Requests) return _obs.Requests.Any(r => r.Type == "StartRecord"); });
        dispatcher.Dispatch(Ended("m1", "multiplayer", "victory"));
        dispatcher.ReplaceSinks([renewed]);
        dispatcher.Dispatch(Started("m2", "multiplayer"));

        await dispatcher.CompleteAsync().WaitAsync(Patience);

        Assert.Equal(["StartRecord", "StopRecord", "StartRecord"], _obs.Requests.Select(r => r.Type));
        Assert.Empty(log);
    }

    [Fact]
    public async Task Without_a_result_callback_the_Outcome_file_action_runs_before_match_ended_returns_and_its_error_surfaces()
    {
        var folder = Directory.CreateTempSubdirectory("mp-recordings-").FullName;
        try
        {
            _obs.RecordPath = Path.Combine(folder, "rec.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            var sink = new ObsSink(Recording() with { Otherwise = new("matchpulse", "delete") }, recycle: _ => throw new IOException("refused"));
            await sink.SendAsync(Started("m1", "redsec"), default);

            var error = await Assert.ThrowsAsync<IOException>(() => sink.SendAsync(Ended("m1", "redsec"), default));

            Assert.Equal("refused", error.Message);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Completing_the_Event_Dispatcher_waits_for_the_Outcome_file_action()
    {
        var gate = new TaskCompletionSource();
        var folder = Directory.CreateTempSubdirectory("mp-recordings-").FullName;
        try
        {
            _obs.RecordPath = Path.Combine(folder, "rec.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            var sink = new ObsSink(Recording() with { Otherwise = new("matchpulse", "delete") }, (_, _) => { }, recycle: _ => gate.Task);
            var dispatcher = new EventDispatcher([sink], Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            dispatcher.Dispatch(Started("m1", "redsec"));
            dispatcher.Dispatch(Ended("m1", "redsec"));

            var complete = dispatcher.CompleteAsync();
            await Task.Delay(1000);
            Assert.False(complete.IsCompleted);
            gate.SetResult();
            await complete.WaitAsync(Patience);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Recording_read_by_another_program_is_moved_at_once()
    {
        FileStream? reader = null;
        var folder = Directory.CreateTempSubdirectory("mp-read-").FullName;
        try
        {
            _obs.RecordPath = Path.Combine(folder, "rec.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            reader = new FileStream(_obs.RecordPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // a virus scanner
            var done = new TaskCompletionSource<Exception?>();
            var sink = new ObsSink(Recording() with { Otherwise = new("matchpulse", "move") }, (_, e) => done.TrySetResult(e));
            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Ended("m1", "redsec"), default);

            // A held file would be retried and then reported as an error, so a generous limit still checks "at once".
            Assert.Null(await done.Task.WaitAsync(Patience));
            Assert.True(File.Exists(Path.Combine(folder, "Other", "rec.mkv")));
        }
        finally
        {
            reader?.Dispose();
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Recording_is_moved_inside_its_folder_whatever_the_filled_folder_says()
    {
        var ended = Ended("m1", "redsec") with { Data = new Dictionary<string, string>(Ended("m1", "redsec").Data) { ["map"] = ".." } };

        var (inside, _) = await RecordedMatchAsync(Recording() with { Otherwise = new("matchpulse", "move", "../{map}/./{result}") }, ended);
        await Assert.ThrowsAsync<ObsException>(() => RecordedMatchAsync(Recording() with { Otherwise = new("matchpulse", "move", "C:{result}") }, ended));
        await Assert.ThrowsAsync<ObsException>(() => RecordedMatchAsync(Recording() with { Otherwise = new("matchpulse", "move", @"\{result}") }, ended));

        Assert.Equal(["unknown/2026-11-23 20-00-00.mkv"], inside);
    }

    [Fact]
    public async Task Recording_is_kept_by_default_and_left_running_for_an_Outcome_handled_by_OBS()
    {
        var (kept, log) = await RecordedMatchAsync(Recording(), Ended("m1", "redsec", "victory"));
        _obs.Requests.Clear();
        await RecordedMatchAsync(Recording() with { Victory = new("obs", "delete") }, Ended("m1", "redsec", "victory"));

        Assert.Equal(["2026-11-23 20-00-00.mkv"], kept);
        Assert.Empty(log);
        Assert.Equal(["StartRecord"], _obs.Requests.Select(r => r.Type));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Outcome_handled_by_OBS_presses_its_shortcut_and_leaves_the_recording_running(bool recordMatches)
    {
        var pressed = new List<string>();
        var settings = Settings() with
        {
            Recording = new(recordMatches),
            // The victory-tail tests cover timing. This test checks the shortcut and recording handoff.
            VictorySeconds = 0,
            Outcomes = [new("victory", 1, Shortcut: "Ctrl+Alt+F9"), new("otherwise", 4, Shortcut: "Ctrl+Alt+F10"), new("no_end", 5)],
        };
        var sink = new ObsSink(settings, press: pressed.Add);

        await sink.SendAsync(Started("m1", "redsec"), default);
        await sink.SendAsync(Ended("m1", "redsec", "victory"), default);
        await sink.SendAsync(Started("m2", "redsec"), default);
        await sink.SendAsync(Ended("m2", "redsec", reason: "game_exited"), default);

        Assert.Equal(["Ctrl+Alt+F9"], pressed);
        Assert.Equal(recordMatches ? ["StartRecord", "GetRecordStatus", "StartRecord", "StopRecord"] : [], _obs.Requests.Select(r => r.Type));
    }

    [Theory]
    [InlineData("victory")]
    [InlineData("defeat")]
    [InlineData("no_end")]
    public void OBS_plugin_runs_for_an_Outcome_shortcut_without_rules_or_Match_Recording(string condition)
    {
        static bool Runs(ObsSettings obs) => Program.Sinks(new Config([], Obs: obs), new HttpClient()).OfType<ObsSink>().Any();

        Assert.False(Runs(new ObsSettings(Enabled: true, Victory: new("obs"))));
        var settings = new ObsSettings { Enabled = true };
        Assert.True(Runs(settings with { Outcomes = settings.WithOutcome(new(condition, ObsOutcomeRule.DefaultPriority(condition), Shortcut: "Ctrl+Alt+F9")) }));
    }

    [Fact]
    public async Task Match_without_end_is_stopped_at_the_next_Match_and_uses_its_Outcome_once()
    {
        var log = new List<string>();
        var folder = Directory.CreateTempSubdirectory("mp-no-end-recording-");
        try
        {
            _obs.RecordPath = Path.Combine(folder.FullName, "rec.mkv");
            File.WriteAllText(_obs.RecordPath, "");
            var settings = Recording() with { Rules = [new("r1", "match_ended", "switch_scene", "Lobby")] };
            settings = settings with { Outcomes = settings.WithOutcome(new("no_end", 5, Recording: new("move", "{match}"))) };
            var sink = new ObsSink(settings, log: log.Add);

            await sink.SendAsync(Started("m1", "redsec"), default);
            await sink.SendAsync(Started("m2", "multiplayer"), default);
            await sink.SendAsync(Ended("m1", "redsec", "victory", 15), default);

            Assert.Equal(["StartRecord", "StopRecord", "StartRecord"], _obs.Requests.Select(r => r.Type));
            Assert.True(File.Exists(Path.Combine(folder.FullName, "m1", "rec.mkv")));
            Assert.Contains(log, message => message.Contains(ObsSettings.SupersededMatchReason));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("game_exited")]
    [InlineData("stopped")]
    [InlineData("hud_lost")]
    public async Task Interrupted_Match_uses_the_no_end_Outcome_even_with_enough_kills(string reason)
    {
        var settings = Recording();
        settings = settings with { Outcomes = settings.WithOutcome(new("no_end", 5, Recording: new("move", "Interrupted"))) };
        var (files, log) = await RecordedMatchAsync(settings, Ended("m1", "redsec", kills: 15, reason: reason));

        Assert.Equal(["Interrupted/2026-11-23 20-00-00.mkv"], files);
        Assert.Contains(log, message => message.Contains(reason));
        Assert.Equal(["StartRecord", "StopRecord"], _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task Game_Event_without_a_rule_does_not_connect()
    {
        await new ObsSink(Settings("secret", new ObsRule("r1", "match_started", "start_recording"))).SendAsync(Event("kill"), default);

        Assert.Empty(_obs.Requests);
        Assert.False(_obs.Authenticated);
    }

    [Fact]
    public async Task Wrong_password_is_reported()
    {
        var error = await Assert.ThrowsAsync<ObsException>(() => ObsSink.TestAsync(Settings("wrong"), default));

        Assert.Contains("password", error.Message);
    }

    [Fact]
    public async Task Match_outcome_keeps_a_recording_that_was_already_running()
    {
        _obs.RecordActive = true;
        _obs.Fail["StartRecord"] = 500;
        var settings = Recording();
        settings = settings with { Outcomes = settings.WithOutcome(new("otherwise", 4, Recording: new("delete"))) };
        await using var sink = new ObsSink(settings, recycle: _ => throw new InvalidOperationException("Cannot recycle a recording started outside MatchPulse."));

        await sink.SendAsync(Started("m1", "redsec"), default);
        await sink.SendAsync(Ended("m1", "redsec"), default);

        Assert.True(_obs.RecordActive);
        Assert.Equal("StartRecord", Assert.Single(_obs.Requests).Type);
    }

    [Fact]
    public async Task Starting_a_running_recording_is_fine_but_saving_a_stopped_replay_buffer_fails()
    {
        _obs.Fail["StartRecord"] = 500;
        _obs.Fail["SaveReplayBuffer"] = 501;

        await new ObsSink(Settings("secret", new ObsRule("r1", "match_started", "start_recording"))).SendAsync(Event("match_started"), default);
        var error = await Assert.ThrowsAsync<ObsException>(() => new ObsSink(Settings("secret", new ObsRule("r2", "kill", "save_replay"))).SendAsync(Event("kill"), default));

        // The replay buffer was off: MatchPulse starts it so the next kills are saved, and says so.
        Assert.Equal(501, error.Code);
        Assert.Contains("replay buffer was off", error.Message);
        Assert.Equal(["StartRecord", "SaveReplayBuffer", "StartReplayBuffer"], _obs.Requests.Select(r => r.Type));
    }

    [Theory]
    [InlineData(false, true, new[] { "GetVirtualCamStatus", "StartVirtualCam" })]
    [InlineData(true, false, new[] { "GetVirtualCamStatus" })]
    public async Task Virtual_camera_is_started_only_when_it_is_off(bool active, bool started, string[] requests)
    {
        _obs.VirtualCameraActive = active;

        Assert.Equal(started, await ObsSink.StartVirtualCameraAsync(Settings(), default));
        Assert.Equal(requests, _obs.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task Output_size_is_read_from_the_OBS_video_settings()
    {
        Assert.Equal((2560, 1440), await ObsSink.OutputSizeAsync(Settings(), default));
    }

    [Fact]
    public async Task Test_returns_the_OBS_version()
    {
        Assert.Equal("31.0.0", await ObsSink.TestAsync(Settings(), default));
    }

    [Fact]
    public void Plugin_from_the_window_maps_to_the_OBS_settings()
    {
        var plugin = JsonNode.Parse("""{"id":"obs","enabled":true,"status":"connected","config":{"host":" 192.168.1.5 ","port":4456,"password":"pw"},"rules":[{"id":"r1","event":"kill","action":"save_replay","param":""}]}""")!.AsObject();

        var obs = UiHub.ObsFrom(plugin);

        Assert.Equal((true, "192.168.1.5", 4456, "pw"), (obs.Enabled, obs.Host, obs.Port, obs.Password));
        Assert.Equal(new ObsRule("r1", "kill", "save_replay"), Assert.Single(obs.Rules));
    }

    /// <summary>Speaks just enough OBS WebSocket v5: Hello with an auth challenge, Identify, requests.</summary>
    sealed class FakeObs : IDisposable
    {
        const string Salt = "c2FsdA==", Challenge = "Y2hhbGxlbmdl";
        const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11", SubProtocol = "obswebsocket.json";
        // Port 0: the OS hands out a free port while binding, so no other process can take it in between.
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly List<TcpClient> _clients = [];
        readonly string _password;
        volatile bool _disposed;

        public FakeObs(string password)
        {
            _password = password;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }
        public bool Authenticated { get; private set; }
        public List<(string Type, JsonNode? Data)> Requests { get; } = [];
        public Dictionary<string, int> Fail { get; } = [];
        public string? ReplayPath { get; set; }
        public string? RecordPath { get; set; }
        public bool VirtualCameraActive { get; set; }
        public bool RecordActive { get; set; }
        public long RecordDurationMs { get; set; }
        public Dictionary<string, int> DelayMs { get; } = [];

        async Task AcceptAsync()
        {
            while (!_disposed)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); } catch (Exception) { return; } // stopped by Dispose
                lock (_clients)
                {
                    if (_disposed) { client.Dispose(); return; }
                    _clients.Add(client);
                }
                _ = ServeAsync(client);
            }
        }

        async Task ServeAsync(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                if (await UpgradeAsync(stream) is not { } ws) return;
                using (ws) await ServeAsync(ws);
            }
            catch (Exception) when (_disposed)
            {
                // The test ended and closed the connection under it.
            }
            catch (Exception e) when (e is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The client (an ObsSession) dropped the connection, e.g. after a timeout of its own.
            }
            finally
            {
                lock (_clients) _clients.Remove(client);
                client.Dispose();
            }
        }

        /// <summary>The HTTP/1.1 WebSocket upgrade (RFC 6455): reads the request headers and answers 101 with the subprotocol OBS speaks.</summary>
        static async Task<WebSocket?> UpgradeAsync(NetworkStream stream)
        {
            var request = new List<byte>();
            var one = new byte[1];
            // Byte by byte up to the blank line: the client sends no frames before it has read the 101.
            while (!(request.Count >= 4 && request[^4] == '\r' && request[^3] == '\n' && request[^2] == '\r' && request[^1] == '\n'))
            {
                if (await stream.ReadAsync(one) == 0) return null;
                request.Add(one[0]);
            }
            var key = Encoding.ASCII.GetString([.. request]).Split("\r\n")
                .Select(line => line.Split(':', 2))
                .Where(parts => parts.Length == 2 && parts[0].Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                .Select(parts => parts[1].Trim())
                .FirstOrDefault();
            if (key is null)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                return null;
            }
            var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n" +
                $"Sec-WebSocket-Protocol: {SubProtocol}\r\n\r\n"));
            return WebSocket.CreateFromStream(stream, isServer: true, SubProtocol, Timeout.InfiniteTimeSpan);
        }

        async Task ServeAsync(WebSocket ws)
        {
            {
                await SendAsync(ws, new JsonObject { ["op"] = 0, ["d"] = new JsonObject { ["rpcVersion"] = 1, ["authentication"] = new JsonObject { ["salt"] = Salt, ["challenge"] = Challenge } } });
                var identify = await ReceiveAsync(ws);
                if ((string?)identify!["d"]!["authentication"] != ObsSession.Authentication(_password, Salt, Challenge))
                {
                    await ws.CloseAsync((WebSocketCloseStatus)4009, "Authentication failed.", default);
                    return;
                }
                Authenticated = true;
                await SendAsync(ws, new JsonObject { ["op"] = 2, ["d"] = new JsonObject { ["negotiatedRpcVersion"] = 1 } });
                while (await ReceiveAsync(ws) is { } request)
                {
                    var type = (string)request["d"]!["requestType"]!;
                    lock (Requests) Requests.Add((type, request["d"]!["requestData"]?.DeepClone()));
                    var code = Fail.GetValueOrDefault(type, 100);
                    if (DelayMs.GetValueOrDefault(type) is > 0 and var delay) await Task.Delay(delay);
                    await SendAsync(ws, new JsonObject
                    {
                        ["op"] = 7,
                        ["d"] = new JsonObject
                        {
                            ["requestType"] = type, ["requestId"] = (string?)request["d"]!["requestId"],
                            ["requestStatus"] = new JsonObject { ["result"] = code == 100, ["code"] = code },
                            ["responseData"] = type switch
                            {
                                "GetVersion" => new JsonObject { ["obsVersion"] = "31.0.0" },
                                "GetCurrentProgramScene" => new JsonObject { ["currentProgramSceneName"] = "Game" },
                                "GetSceneItemId" => new JsonObject { ["sceneItemId"] = 7 },
                                "GetVirtualCamStatus" => new JsonObject { ["outputActive"] = VirtualCameraActive },
                                "GetRecordStatus" => new JsonObject { ["outputActive"] = RecordActive, ["outputDuration"] = RecordDurationMs },
                                "GetVideoSettings" => new JsonObject { ["outputWidth"] = 2560, ["outputHeight"] = 1440 },
                                "StopRecord" => new JsonObject { ["outputPath"] = RecordPath },
                                _ => null,
                            },
                        },
                    });
                    // Like OBS, every successful save reports its file; without a ReplayPath it is a file not on this PC.
                    if (type == "SaveReplayBuffer" && code == 100)
                        await SendAsync(ws, new JsonObject { ["op"] = 5, ["d"] = new JsonObject { ["eventType"] = "ReplayBufferSaved", ["eventData"] = new JsonObject { ["savedReplayPath"] = ReplayPath ?? "Z:/obs-not-on-this-pc/replay.mkv" } } });
                }
            }
        }

        static Task SendAsync(WebSocket ws, JsonNode message) =>
            ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, default);

        static async Task<JsonNode?> ReceiveAsync(WebSocket ws)
        {
            var message = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, default);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
                    return null;
                }
                message.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) return JsonNode.Parse(message.ToArray());
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients) client.Dispose();
                _clients.Clear();
            }
        }
    }
}
