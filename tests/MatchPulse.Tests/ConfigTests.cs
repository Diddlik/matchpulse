namespace MatchPulse.Tests;

public class ConfigTests
{
    readonly string _path = Path.Combine(Path.GetTempPath(), $"matchpulse-{Guid.NewGuid():N}", "config.json");

    [Fact]
    public void Saved_settings_are_loaded_back_after_a_restart()
    {
        var saved = new Config([new Uri("http://localhost:8080/bf6")], Scripts: [@"C:\obs\mark.cmd"], GameLanguage: "en", UiLanguage: "de", MatchNames: ["TEAM DEATHMATCH"]);

        saved.Save(_path);
        var loaded = Config.Load(_path);

        Assert.Equal(["http://localhost:8080/bf6"], loaded.Webhooks.Select(u => u.ToString()));
        Assert.Equal([@"C:\obs\mark.cmd"], loaded.Scripts);
        Assert.Equal("en", loaded.GameLanguage);
        Assert.Equal("de", loaded.UiLanguage);
        Assert.Equal(["TEAM DEATHMATCH"], loaded.MatchNames);
    }

    [Fact]
    public void Match_Note_is_off_by_default_at_the_top_right_of_the_automatic_monitor()
    {
        var note = Config.LoadOrDefault(_path).MatchNote;

        Assert.False(note.Enabled);
        Assert.Equal("auto", note.Monitor);
        Assert.Equal(280, note.Width);
        Assert.Equal(14, note.FontSize);
        Assert.Equal(0.9, note.Opacity);
        Assert.True(note.X > 0.9 && note.Y < 0.1);
    }

    [Fact]
    public void Match_Note_values_out_of_range_are_clamped_when_loaded()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, """{ "webhooks": [], "matchNote": { "enabled": true, "monitor": null, "x": 1.5, "y": -1, "width": 2000, "fontSize": 4, "opacity": 0.1 } }""");

        var note = Config.Load(_path).MatchNote;

        Assert.Equal(("auto", 1.0, 0.0, 600, 10, 0.3), (note.Monitor, note.X, note.Y, note.Width, note.FontSize, note.Opacity));
        Assert.Equal((200, 32, 1.0), (new MatchNoteSettings(Width: 10, FontSize: 99, Opacity: 3).Width, new MatchNoteSettings(FontSize: 99).FontSize, new MatchNoteSettings(Opacity: 3).Opacity));
    }

    [Fact]
    public void Missing_config_file_gives_defaults()
    {
        var config = Config.LoadOrDefault(_path);

        Assert.Empty(config.Webhooks);
        Assert.Empty(config.Scripts);
        Assert.Equal("de", config.GameLanguage);
        Assert.Equal("en", config.UiLanguage);
    }

    [Theory]
    [InlineData("""{ "webhooks": [null] }""")]
    [InlineData("""{ "webhooks": [], "scripts": [null] }""")]
    [InlineData("""{ "webhooks": [], "scripts": [""] }""")]
    [InlineData("""{ "webhooks": [], "scripts": ["  "] }""")]
    public void Null_or_empty_webhook_or_script_is_rejected(string json)
    {
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json", json);

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    [Fact]
    public void Hud_lost_timeout_defaults_to_120_s_and_is_loaded_from_the_file()
    {
        Assert.Equal(120, Config.LoadOrDefault(_path).HudLostAfterSeconds);
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            """{ "webhooks": [], "hudLostAfterSeconds": 300 }""");

        Assert.Equal(300, Config.Load(_path).HudLostAfterSeconds);
    }

    [Fact]
    public void Unknown_game_language_is_rejected()
    {
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            """{ "webhooks": [], "gameLanguage": "fr" }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    [Fact]
    public void Kill_Marker_colour_defaults_to_red_and_is_loaded_from_the_file()
    {
        Assert.Equal("#FF0000", Config.LoadOrDefault(_path).KillMarkerColor);
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            """{ "webhooks": [], "killMarkerColor": "#00ff00" }""");

        Assert.Equal("#00ff00", Config.Load(_path).KillMarkerColor);
    }

    [Fact]
    public void Picture_source_defaults_to_windows_and_is_loaded_from_the_file()
    {
        Assert.Equal("windows", Config.LoadOrDefault(_path).CaptureSource);
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            """{ "webhooks": [], "captureSource": "obsVirtualCamera" }""");

        Assert.Equal("obsVirtualCamera", Config.Load(_path).CaptureSource);
    }

    [Theory]
    [InlineData("gameCapture")]
    [InlineData("webcam")]
    public void Unknown_picture_source_is_rejected_with_the_allowed_values(string source)
    {
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            $$"""{ "webhooks": [], "captureSource": "{{source}}" }""");

        var e = Assert.Throws<InvalidDataException>(() => Config.Load(_path));
        Assert.Contains("\"captureSource\" must be one of windows, obsVirtualCamera", e.Message);
    }

    [Theory]
    [InlineData("red")]
    [InlineData("FF0000")]
    [InlineData("#FF00")]
    [InlineData("#GG0000")]
    public void Kill_Marker_colour_that_is_not_a_hex_RGB_value_is_rejected(string color)
    {
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            $$"""{ "webhooks": [], "killMarkerColor": "{{color}}" }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }
    [Fact]
    public void Match_Recording_is_off_by_default_for_both_games_and_keeps_every_recording()
    {
        var obs = Config.LoadOrDefault(_path).Obs;

        Assert.False(obs.RecordMatches);
        Assert.Equal("both", obs.RecordGames);
        Assert.Equal(5, obs.KillThreshold);
        Assert.Equal(15, obs.VictorySeconds);
        Assert.All([obs.Victory, obs.Kills, obs.Otherwise], o => Assert.Equal(new ObsOutcome("matchpulse", "keep", "", ""), o));
    }

    [Fact]
    public void Existing_delete_rules_default_to_the_full_match_recording()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, """
            { "webhooks": [], "obs": { "otherwise": { "fileAction": "delete" }, "deleteTooBig": false } }
            """);

        Assert.Equal(new ObsOutcome(FileAction: "delete"), Config.Load(_path).Obs.Otherwise);
    }

    [Fact]
    public void Outcomes_are_loaded_back_after_a_restart()
    {
        var saved = new Config([], Obs: new ObsSettings(RecordMatches: true, RecordGames: "redsec", KillThreshold: 3,
            Victory: new("matchpulse", "move", "Wins/{date}"),
            Otherwise: new("matchpulse", "delete", DeleteRecording: false, DeleteReplays: true, DeleteHighlight: true)));

        saved.Save(_path);
        var obs = Config.Load(_path).Obs;

        Assert.Equal((true, "redsec", 3), (obs.RecordMatches, obs.RecordGames, obs.KillThreshold));
        Assert.Equal(new ObsOutcome("matchpulse", "move", "Wins/{date}"), obs.Victory);
        Assert.Equal(new ObsOutcome(), obs.Kills);
        Assert.Equal(saved.Obs.Otherwise, obs.Otherwise);
    }

    [Theory]
    [InlineData("""{ "recordGames": "battlefield" }""")]
    [InlineData("""{ "killThreshold": 0 }""")]
    [InlineData("""{ "victorySeconds": 121 }""")]
    [InlineData("""{ "victory": { "handler": "script" } }""")]
    [InlineData("""{ "kills": { "fileAction": "copy" } }""")]
    [InlineData("""{ "otherwise": { "handler": "obs", "shortcut": "Ctrl+Banana" } }""")]
    [InlineData("""{ "otherwise": { "folder": null } }""")]
    public void Invalid_Match_Recording_settings_are_rejected(string obs)
    {
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            $$"""{ "webhooks": [], "obs": {{obs}} }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }
}
