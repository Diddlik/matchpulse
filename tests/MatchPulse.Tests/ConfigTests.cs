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

    [Fact]
    public void Auto_switch_to_the_OBS_Virtual_Camera_is_off_by_default_and_survives_a_save()
    {
        Assert.False(Config.LoadOrDefault(_path).AutoSwitchToObsCamera); // a config file of before has no such field
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            """{ "webhooks": [], "autoSwitchToObsCamera": true }""");
        var loaded = Config.Load(_path);

        Assert.True(loaded.AutoSwitchToObsCamera);
        (loaded with { AutoSwitchToObsCamera = false }).Save(_path);

        Assert.False(Config.Load(_path).AutoSwitchToObsCamera);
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
    [InlineData("""{ "killThresholdRedsec": 0 }""")]
    [InlineData("""{ "killThresholdRedsec": 100 }""")]
    [InlineData("""{ "killThresholdMultiplayer": 0 }""")]
    [InlineData("""{ "killThresholdMultiplayer": 100 }""")]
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

    [Fact]
    public void A_steady_light_is_off_unless_it_is_set_and_is_saved_as_it_is()
    {
        WriteConfig("""{ "webhooks": [], "wled": { "enabled": true, "devices": [{ "id": "w1", "name": "Desk", "host": "wled.lan", "rules": [{ "id": "r1", "event": "kill", "action": "on" }] }] } }""");
        Assert.Equal("off", Assert.Single(Config.Load(_path).Wled.Devices).Steady.Mode);

        var loaded = Config.Load(_path);
        Assert.Equal("off", Assert.Single(loaded.Wled.Devices).Steady.Mode);

        var steady = new SteadyLightSettings { Mode = "spectrum", DeadBrightness = 100 };
        var device = Assert.Single(loaded.Wled.Devices);
        loaded.Save(_path); // unchanged, still off
        Assert.Equal("off", Assert.Single(Config.Load(_path).Wled.Devices).Steady.Mode);

        loaded = loaded with { Wled = loaded.Wled with { Devices = [device with { Steady = steady }] } };
        loaded.Save(_path);
        var saved = Assert.Single(Config.Load(_path).Wled.Devices).Steady;
        Assert.Equal("spectrum", saved.Mode);
        Assert.Equal(steady.Spectrum, saved.Spectrum);
        Assert.Equal(steady.Health, saved.Health);
        Assert.Equal(("#FFFFFF", 100), (saved.DeadColor, saved.DeadBrightness));
    }

    [Fact]
    public void A_Hue_bridge_shows_no_steady_light_unless_it_is_set_and_keeps_its_room()
    {
        WriteConfig("""{ "webhooks": [], "hue": { "enabled": true, "bridges": [{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "rules": [{ "id": "r1", "event": "kill", "action": "on" }] }] } }""");
        var loaded = Config.Load(_path);
        Assert.Equal(("off", "0"), (Assert.Single(loaded.Hue.Bridges).Steady.Mode, Assert.Single(loaded.Hue.Bridges).SteadyGroup));

        var steady = new SteadyLightSettings { Mode = "health", DeadBrightness = 100 };
        loaded = loaded with { Hue = loaded.Hue with { Bridges = [Assert.Single(loaded.Hue.Bridges) with { Steady = steady, SteadyGroup = "2" }] } };
        loaded.Save(_path);
        var saved = Assert.Single(Config.Load(_path).Hue.Bridges);
        Assert.Equal(("health", "2"), (saved.Steady.Mode, saved.SteadyGroup));
        Assert.Equal(steady.Spectrum, saved.Steady.Spectrum);
        Assert.Equal(steady.Health, saved.Steady.Health);
        Assert.Equal(("#FFFFFF", 100), (saved.Steady.DeadColor, saved.Steady.DeadBrightness));
    }

    [Theory]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "steady": { "mode": "rainbow" } }""")]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "steady": { "mode": "spectrum", "deadBrightness": 0 } }""")]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "steadyGroup": "" }""")]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "steadyGroup": "  " }""")]
    public void A_Hue_bridge_with_an_unknown_steady_light_or_no_room_is_rejected(string bridge)
    {
        WriteConfig($$"""{ "webhooks": [], "hue": { "enabled": true, "bridges": [ {{bridge}} ] } }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    [Theory]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "rainbow" } }""")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "spectrum", "spectrum": ["#FF0000"] } }""")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "spectrum", "spectrum": ["#FF0000","#00FF00","#0000FF","#FF0000","#00FF00","#0000FF","#FF0000","#00FF00","#ZZ0000"] } }""")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "health", "health": ["#FF0000","#00FF00"] } }""")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "health", "deadColor": "white" } }""")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "health", "deadBrightness": 0 } }""")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "health", "deadBrightness": 256 } }""")]
    public void A_steady_light_with_an_unknown_mode_list_colour_or_brightness_is_rejected(string device)
    {
        WriteConfig($$"""{ "webhooks": [], "wled": { "enabled": true, "devices": [ {{device}} ] } }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    // ---------- The steady light's sectors mode ----------

    [Fact]
    public void Sectors_a_plate_colour_and_rule_targets_survive_saving_and_loading()
    {
        WriteConfig("""
            { "webhooks": [], "wled": { "enabled": true, "devices": [{ "id": "w1", "name": "Desk", "host": "wled.lan",
              "rules": [{ "id": "r1", "event": "kill", "action": "flash", "target": "plates" }],
              "steady": { "mode": "sectors", "plateColor": "#A020F0",
                "sectors": [{ "id": "health", "role": "health", "from": 1, "to": 10 }, { "id": "plates", "role": "plate1", "from": 11, "to": 30 }] } }] } }
            """);
        var device = Assert.Single(Config.Load(_path).Wled.Devices);
        Assert.Equal("sectors", device.Steady.Mode);
        Assert.Equal("#A020F0", device.Steady.PlateColor);
        Assert.Equal([new SteadySector("health", "health", 1, 10), new SteadySector("plates", "plate1", 11, 30)], device.Steady.Sectors);
        Assert.Equal("plates", Assert.Single(device.Rules).Target);

        Config.Load(_path).Save(_path); // unchanged, still the sectors
        var again = Assert.Single(Config.Load(_path).Wled.Devices);
        Assert.Equal("sectors", again.Steady.Mode);
        Assert.Equal(2, again.Steady.Sectors.Count);
        Assert.Equal("plates", Assert.Single(again.Rules).Target);
    }

    [Fact]
    public void A_config_of_before_loads_with_empty_sectors_and_targets()
    {
        WriteConfig("""{ "webhooks": [], "hue": { "enabled": true, "bridges": [{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "rules": [{ "id": "r1", "event": "kill", "action": "flash" }], "steady": { "mode": "health" } }] } }""");
        var bridge = Assert.Single(Config.Load(_path).Hue.Bridges);

        Assert.Empty(bridge.Steady.Sectors);
        Assert.Equal(SteadyLightSettings.Default.PlateColor, bridge.Steady.PlateColor);
        Assert.Equal("", Assert.Single(bridge.Rules).Target);
    }

    [Theory]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors" } }""", "at least one sector")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "from": 1, "to": 10 }, { "id": "a", "role": "plate1", "from": 11, "to": 20 }] } }""", "share an id")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "rain", "from": 1, "to": 10 }] } }""", "unknown role")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "from": 0, "to": 10 }] } }""", "starts at LED 1 or later")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "from": 10, "to": 5 }] } }""", "ends behind where it starts")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "from": 1, "to": 10 }, { "id": "b", "role": "plate1", "from": 5, "to": 20 }] } }""", "overlap")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "", "role": "health", "from": 1, "to": 10 }] } }""", "have no id")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "from": 1, "to": 10 }, { "id": "  ", "role": "plate1", "from": 11, "to": 20 }] } }""", "#2")]
    public void A_WLED_sectors_mode_with_unusable_sectors_is_rejected(string device, string message)
    {
        WriteConfig($$"""{ "webhooks": [], "wled": { "enabled": true, "devices": [ {{device}} ] } }""");

        var error = Assert.Throws<InvalidDataException>(() => Config.Load(_path));
        Assert.Contains(message, error.Message);
        Assert.Contains("Desk", error.Message); // the device is named
    }

    [Fact]
    public void Directly_adjacent_ranges_are_allowed()
    {
        WriteConfig("""{ "webhooks": [], "wled": { "enabled": true, "devices": [{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "from": 1, "to": 10 }, { "id": "b", "role": "plate1", "from": 11, "to": 20 }] } }] } }""");

        Assert.Equal(2, Assert.Single(Config.Load(_path).Wled.Devices).Steady.Sectors.Count);
    }

    [Theory]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "steady": { "mode": "sectors" } }""", "at least one sector")]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health" }] } }""", "at least one lamp")]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "lights": ["1"] }, { "id": "b", "role": "plate1", "lights": ["1", "2"] }] } }""", "more than one sector")]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "lights": ["1", ""] }] } }""", "without an id")]
    [InlineData("""{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "steady": { "mode": "sectors", "sectors": [{ "id": "", "role": "health", "lights": ["1"] }] } }""", "have no id")]
    public void A_Hue_sectors_mode_with_unusable_sectors_is_rejected(string bridge, string message)
    {
        WriteConfig($$"""{ "webhooks": [], "hue": { "enabled": true, "bridges": [ {{bridge}} ] } }""");

        var error = Assert.Throws<InvalidDataException>(() => Config.Load(_path));
        Assert.Contains(message, error.Message);
        Assert.Contains("Bridge", error.Message); // the bridge is named
    }

    [Theory]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "rules": [{ "id": "r1", "event": "kill", "action": "flash", "target": "nope" }], "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "from": 1, "to": 10 }] } }""")]
    [InlineData("""{ "id": "w1", "name": "Desk", "host": "wled.lan", "rules": [{ "id": "r1", "event": "kill", "action": "flash", "target": "a" }], "steady": { "mode": "health" } }""")]
    public void A_WLED_rule_with_an_unknown_target_is_rejected(string device)
    {
        WriteConfig($$"""{ "webhooks": [], "wled": { "enabled": true, "devices": [ {{device}} ] } }""");

        Assert.Contains("'r1'", Assert.Throws<InvalidDataException>(() => Config.Load(_path)).Message);
    }

    [Fact]
    public void A_Hue_rule_with_an_unknown_target_is_rejected()
    {
        WriteConfig("""{ "webhooks": [], "hue": { "enabled": true, "bridges": [{ "id": "h1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "rules": [{ "id": "r1", "event": "kill", "action": "flash", "target": "nope" }], "steady": { "mode": "sectors", "sectors": [{ "id": "a", "role": "health", "lights": ["1"] }] } }] } }""");

        Assert.Contains("'r1'", Assert.Throws<InvalidDataException>(() => Config.Load(_path)).Message);
    }

    [Fact]
    public void A_sectors_mode_without_the_plate_colour_is_checked_like_every_colour()
    {
        WriteConfig("""{ "webhooks": [], "wled": { "enabled": true, "devices": [{ "id": "w1", "name": "Desk", "host": "wled.lan", "steady": { "mode": "sectors", "plateColor": "purple", "sectors": [{ "id": "a", "role": "health", "from": 1, "to": 10 }] } }] } }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    void WriteConfig(string json) =>
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json", json);

    const string LegacyObs = """
        { "webhooks": [], "obs": { "enabled": true, "recordMatches": true, "recordGames": "redsec", "highlightReel": true, "deleteReplays": true, "killThreshold": 3,
          "victory": { "handler": "obs", "fileAction": "delete", "shortcut": "Ctrl+Alt+F9" },
          "kills": { "handler": "matchpulse", "fileAction": "move", "folder": "" },
          "otherwise": { "fileAction": "delete", "deleteRecording": true, "deleteReplays": false, "deleteHighlight": true },
          "rules": [
            { "id": "r1", "event": "kill", "action": "save_replay", "param": "{kills}", "delaySeconds": 2 },
            { "id": "r2", "event": "match_started", "action": "start_recording" },
            { "id": "r3", "event": "kill", "action": "save_replay", "param": "{kills}", "delaySeconds": 2 },
            { "id": "r4", "event": "death", "action": "save_replay" } ] } }
        """;

    [Fact]
    public void Old_OBS_settings_are_loaded_and_saved_in_the_new_schema_with_the_same_meaning()
    {
        WriteConfig(LegacyObs);

        Config.Load(_path).Save(_path);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(_path))!["obs"]!.AsObject();
        var obs = Config.Load(_path).Obs;

        Assert.DoesNotContain(ObsMigration.LegacyKeys, saved.ContainsKey);
        Assert.All(["recording", "replays", "highlight", "outcomes", "replayTriggers", "deleteReplaysAfterExport"], key => Assert.True(saved.ContainsKey(key), key));
        Assert.DoesNotContain(saved["rules"]!.AsArray(), r => (string?)r!["action"] == "save_replay");

        Assert.Equal(new ObsMedia(true, "redsec"), obs.Recording);
        Assert.Equal((true, true, true), (obs.Highlight.Enabled, obs.DeleteReplaysAfterExport, obs.Replays.Enabled));
        Assert.Equal([new ReplayTrigger("r1", "kill", 2, "{kills}"), new ReplayTrigger("r4", "death")], obs.ReplayTriggers);
        Assert.Equal("r2", Assert.Single(obs.ActionRules).Id);
        // Through the legacy view, ObsSink runs what it ran before.
        Assert.Equal(new ObsOutcome("obs", Shortcut: "Ctrl+Alt+F9"), obs.Victory);
        Assert.Equal(new ObsOutcome("matchpulse", "move", "3+ Kills"), obs.Kills);
        Assert.Equal(new ObsOutcome("matchpulse", "delete", DeleteRecording: true, DeleteReplays: false, DeleteHighlight: true), obs.Otherwise);
        Assert.Equal(["r1", "r2", "r4"], obs.Rules.Select(r => r.Id));
        Assert.Equal((true, "redsec", true, true), (obs.RecordMatches, obs.RecordGames, obs.HighlightReel, obs.DeleteReplays));
        // "delete replays" stays the cleanup after the highlight video: no Outcome deletes replays itself.
        Assert.All(obs.Outcomes, o => Assert.Equal("keep", o.Replays.Action));
    }

    [Fact]
    public void Old_rules_keep_their_order_so_the_replay_buffer_starts_before_its_replay_is_saved()
    {
        WriteConfig("""
            { "webhooks": [], "obs": { "rules": [
              { "id": "r1", "event": "kill", "action": "start_replay_buffer" },
              { "id": "r2", "event": "kill", "action": "save_replay" },
              { "id": "r3", "event": "kill", "action": "stop_replay_buffer" } ] } }
            """);

        Config.Load(_path).Save(_path);
        var obs = Config.Load(_path).Obs;

        Assert.Equal(["r1", "r2", "r3"], obs.Rules.Select(r => r.Id));
        Assert.Equal(["r2"], obs.ReplayTriggers.Select(t => t.Id));
        Assert.Equal(["r1", "r2", "r3"], obs.RuleOrder);
    }

    [Fact]
    public void Rules_in_the_default_order_need_no_rule_order()
    {
        WriteConfig("""{ "webhooks": [], "obs": { "rules": [{ "id": "r1", "event": "kill", "action": "save_replay" }, { "id": "r2", "event": "kill", "action": "switch_scene", "param": "S" }] } }""");

        Config.Load(_path).Save(_path);

        Assert.Empty(Config.Load(_path).Obs.RuleOrder);
        Assert.Equal(["r1", "r2"], Config.Load(_path).Obs.Rules.Select(r => r.Id));
    }

    [Fact]
    public void Reused_legacy_rule_ids_do_not_change_execution_order()
    {
        WriteConfig("""
            { "webhooks": [], "obs": { "rules": [
              { "id": "r1", "event": "kill", "action": "start_replay_buffer" },
              { "id": "r1", "event": "kill", "action": "save_replay" }] } }
            """);

        Config.Load(_path).Save(_path);
        var rules = Config.Load(_path).Obs.Rules;

        Assert.Equal(["start_replay_buffer", "save_replay"], rules.Select(r => r.Action));
        Assert.NotEqual(rules[0].Id, rules[1].Id);
    }

    [Fact]
    public void Old_OBS_Outcome_without_shortcut_still_lets_OBS_end_the_recording()
    {
        WriteConfig("""{ "webhooks": [], "obs": { "kills": { "handler": "obs", "fileAction": "move", "folder": "X", "shortcut": "" } } }""");

        Config.Load(_path).Save(_path);
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(_path))!["obs"]!["outcomes"]!.AsArray();
        var obs = Config.Load(_path).Obs;

        Assert.Equal(new ObsOutcomeRule("kills", 2, ObsEndsRecording: true), obs.OutcomeRule("kills"));
        Assert.Equal(new ObsOutcome("obs"), obs.Kills);
        Assert.Equal(new ObsOutcome(), obs.Victory); // the others: MatchPulse stops the recording
        Assert.True((bool?)saved.First(o => (string?)o!["condition"] == "kills")!["obsEndsRecording"]);
        Assert.Single(saved, o => o!.AsObject().ContainsKey("obsEndsRecording"));
    }

    [Fact]
    public void Outcome_with_a_shortcut_lets_OBS_end_the_recording()
    {
        WriteConfig($$"""{ "webhooks": [], "obs": { "outcomes": [{ "condition": "victory", "priority": 1, "shortcut": "Ctrl+Alt+F9" }, { "condition": "otherwise", "priority": 2 }, { "condition": "no_end", "priority": 3 }] } }""");

        var obs = Config.Load(_path).Obs;

        Assert.True(obs.OutcomeRule("victory")!.HandledByObs);
        Assert.Equal(new ObsOutcome("obs", Shortcut: "Ctrl+Alt+F9"), obs.Victory);
        Assert.Equal(new ObsOutcome(), obs.Otherwise);
    }

    [Fact]
    public void Explicit_deletion_takes_precedence_over_a_move_in_the_legacy_view()
    {
        var outcome = new ObsOutcomeRule("otherwise", 4, new("move", "Other"), new("delete"));

        Assert.Equal(new ObsOutcome(FileAction: "delete", DeleteRecording: false, DeleteReplays: true), outcome.ToLegacy());
    }

    [Fact]
    public void Old_Outcomes_become_rules_per_medium_and_defeat_and_no_end_keep_everything()
    {
        WriteConfig("""
            { "webhooks": [], "obs": { "victory": { "handler": "obs", "fileAction": "move", "folder": "X", "shortcut": "Ctrl+Alt+F9" },
              "otherwise": { "fileAction": "delete", "deleteRecording": false, "deleteReplays": true, "deleteHighlight": true } } }
            """);

        var obs = Config.Load(_path).Obs;

        Assert.Equal(new ObsOutcomeRule("victory", 1, Shortcut: "Ctrl+Alt+F9"), obs.OutcomeRule("victory"));
        Assert.Equal(new ObsOutcomeRule("otherwise", 5, new("keep"), new("delete"), new("delete")), obs.OutcomeRule("otherwise"));
        Assert.Equal(new ObsOutcomeRule("defeat", 4), obs.OutcomeRule("defeat"));
        Assert.Equal(new ObsOutcomeRule("no_end", 6), obs.OutcomeRule("no_end"));
        Assert.All(obs.OutcomeRule("defeat")!.Media.Concat(obs.OutcomeRule("no_end")!.Media), m => Assert.Equal("keep", m.Action.Action));
        Assert.Equal(["victory", "kills", "full_match", "defeat", "otherwise", "no_end"], obs.Outcomes.Select(o => o.Condition));
    }

    [Fact]
    public void Old_export_cleanup_leaves_keep_outcomes_and_explicit_replay_deletes_intact()
    {
        WriteConfig("""
            { "webhooks": [], "obs": { "highlightReel": true, "deleteReplays": true,
              "victory": { "handler": "obs" },
              "kills": { "fileAction": "delete", "deleteRecording": false, "deleteReplays": true } } }
            """);

        Config.Load(_path).Save(_path);
        var obs = Config.Load(_path).Obs;

        Assert.True(obs.DeleteReplaysAfterExport);
        Assert.All(obs.Outcomes.Where(o => o.Condition != "kills"), o =>
        {
            Assert.All(o.Media, medium => Assert.Equal("keep", medium.Action.Action));
            Assert.True(o.Replays.InheritExportCleanup);
        });
        Assert.Equal(new ObsOutcome("obs"), obs.Victory);
        Assert.True(obs.Kills.DeleteReplays);
        Assert.False(obs.OutcomeRule("kills")!.Replays.InheritExportCleanup);
    }

    const string ValidOutcomes = """[{ "condition": "victory", "priority": 1 }, { "condition": "otherwise", "priority": 2 }, { "condition": "no_end", "priority": 3 }]""";

    [Fact]
    public void New_OBS_settings_with_a_few_outcomes_are_valid()
    {
        WriteConfig($$"""{ "webhooks": [], "obs": { "outcomes": {{ValidOutcomes}}, "replayTriggers": [{ "id": "t1", "event": "kill", "delaySeconds": 1 }] } }""");

        var obs = Config.Load(_path).Obs;

        Assert.Equal(["victory", "otherwise", "no_end"], obs.Outcomes.Select(o => o.Condition));
        Assert.Equal(new ObsRule("t1", "kill", "save_replay", DelaySeconds: 1), Assert.Single(obs.Rules));
    }

    [Theory]
    [InlineData("""[{ "condition": "victory", "priority": 1 }, { "condition": "otherwise", "priority": 1 }, { "condition": "no_end", "priority": 3 }]""", "same priority")]
    [InlineData("""[{ "condition": "otherwise", "priority": 1 }, { "condition": "otherwise", "priority": 2 }, { "condition": "no_end", "priority": 3 }]""", "more than one OBS outcome 'otherwise'")]
    [InlineData("""[{ "condition": "otherwise", "priority": 1 }, { "condition": "no_end", "priority": 2 }, { "condition": "no_end", "priority": 3 }]""", "more than one OBS outcome 'no_end'")]
    [InlineData("""[{ "condition": "otherwise", "priority": 1 }]""", "'no_end' is missing")]
    [InlineData("""[{ "condition": "no_end", "priority": 1 }]""", "'otherwise' is missing")]
    [InlineData("""[{ "condition": "draw", "priority": 4 }, { "condition": "otherwise", "priority": 2 }, { "condition": "no_end", "priority": 3 }]""", "'draw' is unknown")]
    [InlineData("""[{ "condition": "otherwise", "priority": 2, "game": "battlefield" }, { "condition": "no_end", "priority": 3 }]""", "games must be redsec, multiplayer or both")]
    [InlineData("""[{ "condition": "otherwise", "priority": 2, "replays": { "action": "copy" } }, { "condition": "no_end", "priority": 3 }]""", "replays action 'copy' is unknown")]
    [InlineData("""[{ "condition": "otherwise", "priority": 2, "recording": { "action": "move", "folder": " " } }, { "condition": "no_end", "priority": 3 }]""", "moving the recording")]
    [InlineData("""[{ "condition": "otherwise", "priority": 2, "recording": { "action": "move", "folder": "Bad?Folder" } }, { "condition": "no_end", "priority": 3 }]""", "moving the recording")]
    [InlineData("""[{ "condition": "otherwise", "priority": 2, "highlight": { "action": "move", "folder": "C:x" } }, { "condition": "no_end", "priority": 3 }]""", "moving the highlight")]
    [InlineData("""[{ "condition": "otherwise", "priority": 2, "shortcut": "Ctrl+Banana" }, { "condition": "no_end", "priority": 3 }]""", "shortcut")]
    [InlineData("""[{ "condition": "otherwise", "priority": 2, "shortcut": "Ctrl+Alt+F9", "recording": { "action": "delete" } }, { "condition": "no_end", "priority": 3 }]""", "OBS ends the recording")]
    public void Invalid_OBS_outcomes_are_rejected(string outcomes, string message)
    {
        WriteConfig($$"""{ "webhooks": [], "obs": { "outcomes": {{outcomes}} } }""");

        Assert.Contains(message, Assert.Throws<InvalidDataException>(() => Config.Load(_path)).Message);
    }

    [Theory]
    [InlineData("""{ "recording": { "enabled": true, "games": "battlefield" } }""")]
    [InlineData("""{ "replayTriggers": [{ "id": "t1", "event": "jump" }] }""")]
    [InlineData("""{ "replayTriggers": [{ "id": "t1", "event": "kill", "delaySeconds": 61 }] }""")]
    public void Invalid_new_OBS_settings_are_rejected(string settings)
    {
        var obs = System.Text.Json.Nodes.JsonNode.Parse(settings)!.AsObject();
        obs["outcomes"] = System.Text.Json.Nodes.JsonNode.Parse(ValidOutcomes);
        WriteConfig($$"""{ "webhooks": [], "obs": {{obs.ToJsonString()}} }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    [Theory]
    [InlineData("plates_zero")]
    [InlineData("plates_one")]
    [InlineData("plates_two")]
    [InlineData("health_full")]
    [InlineData("health_middle")]
    [InlineData("health_critical")]
    public void A_rule_on_a_plate_or_health_event_loads_and_matches_only_that_event(string gameEvent)
    {
        WriteConfig($$"""
            { "webhooks": [],
              "obs": { "replayTriggers": [{ "id": "t1", "event": "{{gameEvent}}" }],
                       "rules": [{ "id": "r1", "event": "{{gameEvent}}", "action": "switch_scene", "param": "S" }] },
              "wled": { "devices": [{ "id": "w1", "name": "Desk", "host": "wled.lan",
                       "rules": [{ "id": "wl1", "event": "{{gameEvent}}", "action": "flash" }] }] },
              "hue": { "bridges": [{ "id": "b1", "name": "Bridge", "host": "hue.lan", "appKey": "key",
                       "rules": [{ "id": "h1", "event": "{{gameEvent}}", "action": "scene", "group": "0", "scene": "abc" }] }] },
              "sound": { "rules": [{ "id": "s1", "event": "{{gameEvent}}", "sound": "ding" }] } }
            """);

        var loaded = Config.Load(_path);
        Assert.Equal(gameEvent, Assert.Single(loaded.Obs.ReplayTriggers).Event);
        Assert.Equal(gameEvent, Assert.Single(loaded.Obs.ActionRules).Event);
        Assert.Equal(gameEvent, Assert.Single(loaded.Wled.Devices).Rules.Single().Event);
        Assert.Equal(gameEvent, Assert.Single(loaded.Hue.Bridges).Rules.Single().Event);
        Assert.Equal(gameEvent, Assert.Single(loaded.Sound.Rules).Event);

        // A rule of that event runs for that event only.
        var e = new GameEvent(gameEvent, "m1", 1, DateTimeOffset.UnixEpoch, new Dictionary<string, string>());
        Assert.True(ObsSettings.Matches(gameEvent, e));
        Assert.False(ObsSettings.Matches(gameEvent, e with { Type = "kill" }));

        loaded.Save(_path);
        var saved = Config.Load(_path);
        Assert.Equal(gameEvent, Assert.Single(saved.Obs.ReplayTriggers).Event);
        Assert.Equal(gameEvent, Assert.Single(saved.Obs.ActionRules).Event);
        Assert.Equal(gameEvent, Assert.Single(saved.Wled.Devices).Rules.Single().Event);
        Assert.Equal(gameEvent, Assert.Single(saved.Hue.Bridges).Rules.Single().Event);
        Assert.Equal(gameEvent, Assert.Single(saved.Sound.Rules).Event);
    }

    [Theory]
    [InlineData("""{ "webhooks": [], "wled": { "devices": [{ "id": "w1", "name": "Desk", "host": "wled.lan", "rules": [{ "id": "wl1", "event": "jump", "action": "flash" }] }] } }""")]
    [InlineData("""{ "webhooks": [], "hue": { "bridges": [{ "id": "b1", "name": "Bridge", "host": "hue.lan", "appKey": "key", "rules": [{ "id": "h1", "event": "jump", "action": "flash" }] }] } }""")]
    [InlineData("""{ "webhooks": [], "sound": { "rules": [{ "id": "s1", "event": "jump", "sound": "ding" }] } }""")]
    public void An_unknown_event_of_a_light_or_sound_rule_is_rejected(string config)
    {
        WriteConfig(config);

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    [Fact]
    public void Kill_threshold_is_validated_when_the_kills_outcome_exists()
    {
        WriteConfig($$"""{ "webhooks": [], "obs": { "killThreshold": 100, "outcomes": {{ValidOutcomes}} } }""");
        var config = Config.Load(_path);
        var withKills = config with { Obs = config.Obs with { Outcomes = config.Obs.WithOutcome(new("kills", 4)) } };

        Assert.Contains("1 to 99 Kills", Assert.Throws<InvalidDataException>(() => withKills.Save(_path)).Message);
    }

    [Fact]
    public void A_config_of_before_with_only_killThreshold_gives_both_games_its_value()
    {
        WriteConfig("""{ "webhooks": [], "obs": { "killThreshold": 7 } }""");

        Config.Load(_path).Save(_path);
        var obs = Config.Load(_path).Obs;

        Assert.Equal((7, 7, 7), (obs.KillThreshold, obs.KillThresholdRedsec, obs.KillThresholdMultiplayer));
        Assert.All(obs.Outcomes, o => Assert.Equal("both", o.Game));
    }

    [Fact]
    public void Per_game_kill_thresholds_are_saved_and_loaded_back()
    {
        var saved = new Config([], Obs: new ObsSettings { KillThreshold = 5, KillThresholdRedsec = 8, KillThresholdMultiplayer = 3 });

        saved.Save(_path);
        var obs = Config.Load(_path).Obs;

        Assert.Equal((5, 8, 3), (obs.KillThreshold, obs.KillThresholdRedsec, obs.KillThresholdMultiplayer));
    }

    [Fact]
    public void A_config_of_before_with_only_victorySeconds_gives_both_games_its_value()
    {
        WriteConfig("""{ "webhooks": [], "obs": { "victorySeconds": 7 } }""");

        Config.Load(_path).Save(_path);
        var obs = Config.Load(_path).Obs;

        Assert.Equal((7, 7, 7), (obs.VictorySeconds, obs.VictorySecondsRedsec, obs.VictorySecondsMultiplayer));
    }

    [Fact]
    public void Per_game_victory_seconds_are_saved_and_loaded_back()
    {
        var saved = new Config([], Obs: new ObsSettings { VictorySeconds = 5, VictorySecondsRedsec = 8, VictorySecondsMultiplayer = 3 });

        saved.Save(_path);
        var obs = Config.Load(_path).Obs;

        Assert.Equal((5, 8, 3), (obs.VictorySeconds, obs.VictorySecondsRedsec, obs.VictorySecondsMultiplayer));
    }

    [Theory]
    [InlineData("""{ "victorySecondsRedsec": -1 }""")]
    [InlineData("""{ "victorySecondsRedsec": 121 }""")]
    [InlineData("""{ "victorySecondsMultiplayer": -1 }""")]
    [InlineData("""{ "victorySecondsMultiplayer": 121 }""")]
    public void Invalid_per_game_victory_seconds_are_rejected(string obs)
    {
        File.WriteAllText(Directory.CreateDirectory(Path.GetDirectoryName(_path)!).FullName + "/config.json",
            $$"""{ "webhooks": [], "obs": {{obs}} }""");

        Assert.Throws<InvalidDataException>(() => Config.Load(_path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(120)]
    public void Per_game_victory_seconds_at_the_bounds_are_valid(int seconds)
    {
        WriteConfig($$"""{ "webhooks": [], "obs": { "victorySecondsRedsec": {{seconds}}, "victorySecondsMultiplayer": {{seconds}} } }""");

        var obs = Config.Load(_path).Obs;

        Assert.Equal((seconds, seconds), (obs.VictorySecondsRedsec, obs.VictorySecondsMultiplayer));
    }

    [Theory]
    [InlineData("redsec", "multiplayer")]
    [InlineData("multiplayer", "redsec")]
    public void An_outcome_of_one_game_does_not_run_for_the_other(string game, string otherGame)
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = game, ["result"] = "unknown", ["reason"] = "end_screen", ["kills"] = "0" });
        var other = new ObsOutcomeRule("otherwise", 1, new("delete")) { Game = otherGame };
        var settings = new ObsSettings { ModeOutcomes = [other] };

        Assert.Equal("keep", settings.OutcomeOf(ended).Recording.Action);
        Assert.Equal("delete", (settings with { ModeOutcomes = [other with { Game = game }] }).OutcomeOf(ended).Recording.Action);
    }

    [Fact]
    public void An_ended_match_without_a_game_value_keeps_its_media()
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["result"] = "victory", ["reason"] = "end_screen", ["kills"] = "0" });
        var settings = new ObsSettings { ModeOutcomes = [new ObsOutcomeRule("victory", 1, new("delete")) { Game = "redsec" }] };

        Assert.Equal("keep", settings.OutcomeOf(ended).Recording.Action);
    }

    [Theory]
    [InlineData("victory", "victory", "move")]
    [InlineData("defeat", "otherwise", "keep")]
    [InlineData("unknown", "otherwise", "keep")]
    public void Old_full_match_cannot_override_the_new_redsec_outcome(string result, string condition, string action)
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = "redsec", ["result"] = result, ["reason"] = "end_screen", ["kills"] = "0" });
        var interrupted = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = "redsec", ["result"] = result, ["reason"] = "game_exited", ["kills"] = "0" });
        var settings = new ObsSettings
        {
            Outcomes = [new("full_match", 1, new("delete")), new("no_end", 2), new("otherwise", 3), new("victory", 4, new("move", "Wins"))],
        };

        Assert.Equal(condition, settings.OutcomeOf(ended).Condition);
        Assert.Equal(action, settings.OutcomeOf(ended).Recording.Action);
        Assert.Equal("no_end", settings.OutcomeOf(interrupted).Condition);
    }

    [Theory]
    [InlineData("5", "kills")]
    [InlineData("0", "otherwise")]
    public void Multiplayer_uses_kills_or_otherwise(string kills, string expected)
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = "multiplayer", ["result"] = "unknown", ["reason"] = "end_screen", ["kills"] = kills });

        Assert.Equal(expected, new ObsSettings().OutcomeOf(ended).Condition);
    }

    [Theory]
    [InlineData("redsec", 9, "otherwise")]
    [InlineData("redsec", 5, "kills")]
    [InlineData("multiplayer", 9, "otherwise")]
    [InlineData("multiplayer", 5, "kills")]
    public void The_kills_condition_uses_each_modes_inclusive_threshold(string game, int threshold, string expected)
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = game, ["result"] = "unknown", ["reason"] = "end_screen", ["kills"] = "5" });
        var settings = new ObsSettings { Outcomes = [new("kills", 1), new("otherwise", 2), new("no_end", 3)] };

        settings = game == "redsec" ? settings with { KillThresholdRedsec = threshold } : settings with { KillThresholdMultiplayer = threshold };

        Assert.Equal(expected, settings.OutcomeOf(ended).Condition);
    }

    [Theory]
    [InlineData("replays", "move", true)]
    [InlineData("replays", "delete", true)]
    [InlineData("highlight", "move", true)]
    [InlineData("highlight", "delete", true)]
    [InlineData("recording", "move", false)]
    [InlineData("recording", "delete", false)]
    public void Outcome_with_a_shortcut_keeps_only_the_recording(string medium, string action, bool valid)
    {
        var obs = new ObsSettings();
        var media = new ObsMediaAction(action, action == "move" ? "Archive" : "");
        var rule = new ObsOutcomeRule("victory", 1, Shortcut: "Ctrl+Alt+F9") with
        {
            Recording = medium == "recording" ? media : new(),
            Replays = medium == "replays" ? media : new(),
            Highlight = medium == "highlight" ? media : new(),
        };
        var config = new Config([], Obs: obs with { Outcomes = obs.WithOutcome(rule) });

        if (valid)
        {
            config.Save(_path);
            Assert.Equal(rule, Config.Load(_path).Obs.OutcomeRule("victory"));
        }
        else
            Assert.Contains("recording must be kept", Assert.Throws<InvalidDataException>(() => config.Save(_path)).Message);
    }

    [Theory]
    [InlineData("redsec",      "victory", "end_screen", "0",  "victory")]
    [InlineData("redsec",      "victory", "end_screen", "15", "victory")]
    [InlineData("multiplayer", "victory", "end_screen", "15", "kills")]
    [InlineData("redsec",      "defeat",  "end_screen", "0",  "otherwise")]
    [InlineData("multiplayer", "defeat",  "end_screen", "0",  "otherwise")]
    [InlineData("multiplayer", "defeat",  "hud_lost",   "0",  "otherwise")]
    [InlineData("redsec",      "victory", "hud_lost",   "0",  "victory")]
    [InlineData("redsec",      "unknown", "end_screen", "4",  "otherwise")]
    [InlineData("redsec",      "unknown", "end_screen", "5",  "kills")]
    [InlineData("multiplayer", "unknown", "end_screen", "",   "otherwise")]
    [InlineData("redsec",      "victory", "game_exited","15", "no_end")]
    [InlineData("multiplayer", "defeat",  "stopped",    "15", "no_end")]
    [InlineData("multiplayer", "unknown", "hud_lost",   "15", "no_end")]
    [InlineData("redsec",      "unknown", ObsSettings.SupersededMatchReason, "15", "no_end")]
    public void Outcome_uses_no_end_precedence_then_matching_rules_then_otherwise(
        string game, string result, string reason, string kills, string expected)
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = game, ["result"] = result, ["reason"] = reason, ["kills"] = kills });
        var settings = new ObsSettings { Outcomes = [new("otherwise", 1), new("defeat", 4), new("kills", 3), new("victory", 2), new("no_end", 5)] };

        Assert.Equal(expected, settings.OutcomeOf(ended).Condition);
        Assert.Equal(expected, (settings with { Outcomes = [.. settings.Outcomes.Reverse()] }).OutcomeOf(ended).Condition);
    }

    [Theory]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public void Defeat_with_fifteen_kills_uses_the_kills_row_regardless_of_legacy_priority(int defeatPriority, int killsPriority)
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = "multiplayer", ["result"] = "defeat", ["reason"] = "end_screen", ["kills"] = "15" });
        var settings = new ObsSettings { Outcomes = [new("kills", killsPriority), new("otherwise", 1), new("no_end", 4), new("defeat", defeatPriority)] };

        Assert.Equal("kills", settings.OutcomeOf(ended).Condition);
    }

    [Theory]
    [InlineData("victory", "victory")]
    [InlineData("defeat", "kills")]
    public void Missing_specific_mode_rows_default_to_keep_instead_of_falling_through(string result, string expected)
    {
        var ended = new GameEvent("match_ended", "m1", 2, DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["game"] = "redsec", ["result"] = result, ["reason"] = "end_screen", ["kills"] = "15" });
        var settings = new ObsSettings { Outcomes = [new("otherwise", 1, new("delete")), new("no_end", 2)] };

        Assert.Equal(expected, settings.OutcomeOf(ended).Condition);
        Assert.Equal("keep", settings.OutcomeOf(ended).Recording.Action);
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("move")]
    public void Export_cleanup_can_coexist_with_a_replay_action_for_non_exports(string action)
    {
        WriteConfig($$"""
            { "webhooks": [], "obs": { "highlight": { "enabled": true }, "deleteReplaysAfterExport": true, "outcomes": [
              { "condition": "victory", "priority": 1, "replays": { "action": "delete" } },
              { "condition": "otherwise", "priority": 2, "replays": { "action": "{{action}}", "folder": "Kept" } },
              { "condition": "no_end", "priority": 3, "highlight": { "action": "delete" } } ] } }
            """);

        var obs = Config.Load(_path).Obs;
        Assert.True(obs.DeleteReplaysAfterExport);
        Assert.Equal(action, obs.ModeOutcome("redsec", "otherwise").Replays.Action);
    }

    [Fact]
    public void Delete_permanently_is_off_by_default_and_loaded_back_after_a_restart()
    {
        // A config of before, and a new one, both without the key: the Recycle Bin stays in charge.
        Assert.False(Config.LoadOrDefault(_path).Obs.DeletePermanently);
        WriteConfig("""{ "webhooks": [], "obs": { "deleteReplaysAfterExport": true } }""");
        Assert.False(Config.Load(_path).Obs.DeletePermanently);

        var saved = new Config([], Obs: new ObsSettings { DeletePermanently = true });
        saved.Save(_path);

        Assert.True(Config.Load(_path).Obs.DeletePermanently);
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("delete")]
    public void No_end_can_keep_replays_when_it_skips_highlight_export(string highlightAction)
    {
        WriteConfig($$"""
            { "webhooks": [], "obs": { "highlight": { "enabled": true }, "deleteReplaysAfterExport": true, "outcomes": [
              { "condition": "otherwise", "priority": 1, "replays": { "action": "delete" } },
              { "condition": "no_end", "priority": 2, "highlight": { "action": "{{highlightAction}}" } } ] } }
            """);

        var obs = Config.Load(_path).Obs;
        Assert.True(obs.DeleteReplaysAfterExport);
        Assert.Equal(highlightAction, obs.ModeOutcome("redsec", "no_end").Highlight.Action);
    }
}
