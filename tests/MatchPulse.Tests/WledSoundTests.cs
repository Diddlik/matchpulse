using System.Net;
using System.Text.Json.Nodes;

namespace MatchPulse.Tests;

// WLED against an in-memory controller, and the sound plugin with a recording player.
public sealed class WledSoundTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 23, 20, 0, 0, TimeSpan.FromHours(1));
    static GameEvent Event(string type) => new(type, "m1", 2, Start, new Dictionary<string, string>());

    static WledDevice Wled(params WledRule[] rules) => new("d1", "Desk", "192.168.1.50", rules);

    [Fact]
    public async Task Flash_shows_the_colour_and_restores_the_lights_afterwards()
    {
        var controller = new Controller();
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), Wled(new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.2)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);

        var flash = controller.Posted.Single();
        Assert.Equal(("[0,255,0]", 23, 255), (flash["seg"]![0]!["col"]![0]!.ToJsonString(), (int)flash["seg"]![0]!["fx"]!, (int)flash["bri"]!));
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        Assert.Null(Assert.Single(later));
        var restore = controller.Posted.Last();
        Assert.Equal((true, 80, "[255,160,40]", 9), ((bool)restore["on"]!, (int)restore["bri"]!, restore["seg"]![0]!["col"]![0]!.ToJsonString(), (int)restore["seg"]![0]!["fx"]!));
    }

    [Fact]
    public async Task Back_to_back_flashes_restore_the_lights_from_before_the_first()
    {
        var controller = new Controller();
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), Wled(new WledRule("r1", "kill", "flash", DurationSeconds: 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("kill"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(100);

        Assert.Equal(1, controller.StateReads);
        Assert.Single(later);
        Assert.Equal(80, (int)controller.Posted.Last()["bri"]!);
    }

    [Fact]
    public async Task A_flash_from_a_new_sink_during_a_flash_still_restores_the_lights_from_before()
    {
        // Sinks are rebuilt on every settings change, and the ▶ button makes its own.
        var controller = new Controller();
        var later = new List<Exception?>();
        WledSink Sink() => new(new HttpClient(controller), Wled(new WledRule("r1", "kill", "flash", DurationSeconds: 0.3)), (_, e) => later.Add(e));

        await Sink().SendAsync(Event("kill"), default);
        await Sink().SendAsync(Event("kill"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(400);

        Assert.Equal(1, controller.StateReads);
        Assert.Single(later);
        Assert.Equal(80, (int)controller.Posted.Last()["bri"]!);
    }

    [Fact]
    public async Task A_flash_of_another_event_replaces_the_running_one_and_then_the_first_state_returns()
    {
        // Plates flash first, health flash lands while it runs: the newer flash takes over, the older one is not resumed.
        var controller = new Controller();
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), Wled(
            new WledRule("r1", "plates_zero", "flash", "#FF0000", "blink", 1.0),
            new WledRule("r2", "health_middle", "flash", "#FFFF00", "solid", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("plates_zero"), default);
        await sink.SendAsync(Event("health_middle"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(100); // the replaced flash must not post anything more

        Assert.Equal(1, controller.StateReads);
        Assert.Single(later);
        Assert.Equal(3, controller.Posted.Count);
        Assert.Equal(("[255,0,0]", 1), (controller.Posted[0]["seg"]![0]!["col"]![0]!.ToJsonString(), (int)controller.Posted[0]["seg"]![0]!["fx"]!));
        Assert.Equal(("[255,255,0]", 0), (controller.Posted[1]["seg"]![0]!["col"]![0]!.ToJsonString(), (int)controller.Posted[1]["seg"]![0]!["fx"]!));
        var restore = controller.Posted[2];
        Assert.Equal((true, 80, "[255,160,40]", 9), ((bool)restore["on"]!, (int)restore["bri"]!, restore["seg"]![0]!["col"]![0]!.ToJsonString(), (int)restore["seg"]![0]!["fx"]!));
    }

    [Fact]
    public async Task Two_flash_rules_for_the_same_event_run_in_list_order_and_the_last_stays_visible()
    {
        var controller = new Controller();
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), Wled(
            new WledRule("r1", "kill", "flash", "#00FF00", "solid", 0.3),
            new WledRule("r2", "kill", "flash", "#0000FF", "blink", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(100); // the first flash's replaced restore must not post anything more

        Assert.Equal(1, controller.StateReads);
        Assert.Single(later);
        Assert.Equal(3, controller.Posted.Count);
        Assert.Equal(("[0,255,0]", 0), (controller.Posted[0]["seg"]![0]!["col"]![0]!.ToJsonString(), (int)controller.Posted[0]["seg"]![0]!["fx"]!));
        Assert.Equal(("[0,0,255]", 1), (controller.Posted[1]["seg"]![0]!["col"]![0]!.ToJsonString(), (int)controller.Posted[1]["seg"]![0]!["fx"]!));
        Assert.Equal(80, (int)controller.Posted.Last()["bri"]!);
    }

    [Fact]
    public async Task Preset_and_off_and_events_without_a_rule()
    {
        var controller = new Controller();
        var sink = new WledSink(new HttpClient(controller), Wled(new WledRule("r1", "match_ended", "preset", Preset: 3), new WledRule("r2", "death", "off")));

        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("match_ended"), default);
        await sink.SendAsync(Event("death"), default);

        Assert.Equal(["""{"on":true,"ps":3}""", """{"on":false}"""], controller.Posted.Select(p => p.ToJsonString()));
    }

    [Fact]
    public async Task A_rule_on_a_health_event_runs_for_that_event_alone()
    {
        var controller = new Controller();
        var sink = new WledSink(new HttpClient(controller), Wled(new WledRule("r1", "health_critical", "on")));

        await sink.SendAsync(Event("health_middle"), default);
        await sink.SendAsync(Event("health_critical"), default);

        Assert.Equal("""{"on":true}""", controller.Posted.Single().ToJsonString());
    }

    [Fact]
    public async Task Address_with_scheme_and_slash_is_accepted()
    {
        var controller = new Controller();
        var sink = new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", " http://192.168.1.50/ ", [new WledRule("r1", "kill", "on")]));

        await sink.SendAsync(Event("kill"), default);

        Assert.Single(controller.Posted);
    }

    [Fact]
    public async Task Unreachable_controller_fails_the_delivery()
    {
        var sink = new WledSink(new HttpClient(new Controller { Down = true }), Wled(new WledRule("r1", "kill", "on")));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Event("kill"), default));
    }

    [Fact]
    public async Task Sound_rules_play_their_sound_at_their_volume()
    {
        var played = new List<(string Sound, float Volume)>();
        var sink = new SoundSink(new SoundSettings(true, [new("s1", "kill", "ding", 70), new("s2", "kill", @"C:\Sounds\kill.wav", 100), new("s3", "death", "low", 50)]),
            (sound, volume) => played.Add((sound, volume)));

        await sink.SendAsync(Event("kill"), default);

        Assert.Equal([("ding", 0.7f), (@"C:\Sounds\kill.wav", 1f)], played);
    }

    [Fact]
    public void Built_in_sounds_are_rendered_as_audible_PCM()
    {
        foreach (var name in SoundSettings.BuiltIn)
        {
            var pcm = Tones.Render(name);
            Assert.True(pcm.Length > Tones.Format.AverageBytesPerSecond / 10, name);
            Assert.Contains(pcm, b => b != 0);
        }
    }

    [Fact]
    public void Plugins_from_the_window_map_to_their_settings()
    {
        var wled = JsonNode.Parse("""{"id":"wled","enabled":true,"config":{},"devices":[{"id":"d1","name":" Desk ","host":" 192.168.1.50 ","rules":[{"id":"r1","event":"kill","action":"flash","color":"#ff0000","effect":"blink","durationSeconds":1.5,"preset":1}]}],"rules":[]}""")!.AsObject();
        var sound = JsonNode.Parse("""{"id":"sound","enabled":true,"config":{},"rules":[{"id":"s1","event":"death","sound":" \"C:\\Sounds\\x.mp3\" ","volume":40}]}""")!.AsObject();

        var device = Assert.Single(UiHub.WledFrom(wled).Devices);
        Assert.Equal(("d1", "Desk", "192.168.1.50"), (device.Id, device.Name, device.Host));
        Assert.Equal(new WledRule("r1", "kill", "flash", "#FF0000", "blink", 1.5, 1), Assert.Single(device.Rules));
        Assert.Equal(new SoundRule("s1", "death", @"C:\Sounds\x.mp3", 40), Assert.Single(UiHub.SoundFrom(sound).Rules));
    }

    [Fact]
    public void Old_config_with_one_controller_loads_as_the_first_device_and_saves_as_devices()
    {
        var path = Path.Combine(Path.GetTempPath(), $"matchpulse-wled-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"webhooks":[],"wled":{"enabled":true,"host":"192.168.1.50","rules":[{"id":"r1","event":"kill","action":"on"}]}}""");
            var device = Assert.Single(Config.Load(path).Wled.Devices);
            Assert.Equal(("192.168.1.50", "r1"), (device.Host, Assert.Single(device.Rules).Id));

            Config.Load(path).Save(path);
            var wled = JsonNode.Parse(File.ReadAllText(path))!["wled"]!.AsObject();
            Assert.False(wled.ContainsKey("host") || wled.ContainsKey("rules"));
            Assert.Equal("192.168.1.50", Assert.Single(Config.Load(path).Wled.Devices).Host);
        }
        finally { File.Delete(path); }
    }

    // ---------- The steady light: the Player's own status during a REDSEC Match ----------

    static int _hosts = 8;

    /// <summary>The steady light of a controller is kept per address, so every test has one of its own.</summary>
    internal static string NewHost() => $"10.0.{++_hosts}.{_hosts}";

    static WledDevice SteadyDevice(string host, string mode = "spectrum", params WledRule[] rules) =>
        new("d1", "Desk", host, rules, new SteadyLightSettings { Mode = mode });

    static GameEvent Match(string type, string game) => new(type, "m1", 2, Start, new Dictionary<string, string> { ["game"] = game });

    /// <summary>The Player's state, as the Event Dispatcher sends it to a sink that shows it.</summary>
    internal static Task Show(WledSink sink, int? plates, string health, bool dead = false) =>
        ((IPlayerStateSink)sink).SendStateAsync(new PlayerState("m1", plates, health, dead), default);

    static PlayerState State(int? plates, string health, bool dead = false) => new("m1", plates, health, dead);

    /// <summary>The colour, brightness and effect of a POST.</summary>
    static (string Col, int Bri, int Fx) Light(JsonNode post) =>
        (post["seg"]![0]!["col"]![0]!.ToJsonString(), (int)post["bri"]!, (int)post["seg"]![0]!["fx"]!);

    /// <summary>The warm white the test controller starts with.</summary>
    static readonly (string Col, int Bri, int Fx) Warm = ("[255,160,40]", 80, 9);

    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
    }

    [Theory]
    [InlineData("full", 0)]
    [InlineData("full", 1)]
    [InlineData("full", 2)]
    [InlineData("middle", 0)]
    [InlineData("middle", 1)]
    [InlineData("middle", 2)]
    [InlineData("critical", 0)]
    [InlineData("critical", 1)]
    [InlineData("critical", 2)]
    public void Every_health_and_plate_combination_has_its_own_spectrum_colour(string health, int plates)
    {
        var steady = new SteadyLightSettings { Mode = "spectrum" };
        var index = Array.IndexOf(SteadyLightSettings.HealthLevels, health);

        Assert.Equal(steady.Spectrum[index * 3 + plates], steady.Show(State(plates, health))!.Value.Color);
    }

    [Fact]
    public void The_spectrum_and_the_health_colours_are_all_different()
    {
        var steady = SteadyLightSettings.Default;

        Assert.Equal(9, steady.Spectrum.Distinct().Count());
        Assert.Equal(3, steady.Health.Distinct().Count());
    }

    [Fact]
    public void The_health_mode_ignores_the_plates()
    {
        var steady = new SteadyLightSettings { Mode = "health" };

        Assert.All(new[] { 0, 1, 2 }, plates => Assert.Equal(steady.Health[1], steady.Show(State(plates, "middle"))!.Value.Color));
    }

    [Fact]
    public void The_steady_light_is_off_unless_it_is_set()
    {
        Assert.Equal("off", SteadyLightSettings.Default.Mode);
        Assert.Null(new WledDevice("d1", "Desk", "10.0.9.1").Steady.Show(State(2, "full")));
        Assert.Null(new SteadyLightSettings { Mode = "spectrum", Spectrum = [] }.Show(State(2, "full")));
    }

    [Fact]
    public void Death_shows_the_dead_colour_dimmed_and_unknown_health_shows_nothing()
    {
        var steady = new SteadyLightSettings { Mode = "spectrum" };

        Assert.Equal(("#FFFFFF", 40), steady.Show(State(null, null, dead: true))!.Value);
        Assert.Null(steady.Show(State(null, null)));  // nothing known yet
        Assert.Null(steady.Show(State(1, null)));     // plates only: the colour from before stays
    }

    [Fact]
    public async Task The_steady_light_shows_the_state_and_the_end_of_the_Match_returns_the_lights()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        Assert.Empty(controller.Posted); // the lights are only saved, nothing is painted before the first state
        await Show(sink, 2, "full");
        await Show(sink, 0, "critical");
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        Assert.Equal([("[34,197,94]", 255, 0), ("[122,16,16]", 255, 0), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_state_during_a_flash_is_shown_after_the_flash()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await Show(sink, 0, "critical"); // during the flash: remembered, not shown
        await Until(() => later.Count > 0);
        await Task.Delay(100);

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,0,0]", 255, 1), ("[122,16,16]", 255, 0)], controller.Posted.Select(Light));
        Assert.Null(Assert.Single(later));
    }

    [Fact]
    public async Task A_flash_before_the_first_colour_returns_the_lights_from_before_the_Match()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await sink.SendAsync(Event("kill"), default);
        await Until(() => later.Count > 0);

        Assert.Equal([("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_Match_that_starts_during_a_flash_uses_the_lights_that_flash_saved()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.5)));

        await sink.SendAsync(Event("kill"), default); // outside a Match: the warm white is saved
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full"); // during the flash: remembered
        await Task.Delay(700);
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        Assert.Equal(1, controller.StateReads); // the Match took over the save of the flash, it did not read again
        Assert.Equal([("[255,0,0]", 255, 1), ("[34,197,94]", 255, 0), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_save_that_failed_is_read_again_before_the_first_colour_is_shown()
    {
        var host = NewHost();
        var controller = new Controller(host) { ReadFails = true };
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        Assert.Empty(controller.Posted);
        controller.ReadFails = false;
        await Show(sink, 2, "full");

        Assert.Equal(2, controller.StateReads); // read again before anything is painted
        Assert.Equal(("[34,197,94]", 255, 0), Light(Assert.Single(controller.Posted)));
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal(Warm, Light(controller.Posted.Last())); // the lights before the Match, not the steady colour
    }

    [Fact]
    public async Task The_end_of_the_Match_during_a_flash_restores_and_no_late_send_comes()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.5)));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(700); // the flash is over by now

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task After_a_death_the_lights_stay_dimmed_until_the_health_is_read_again()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await Show(sink, null, null, dead: true);
        await Show(sink, 1, null);   // the plates are known again, the health is not: no new colour
        await Show(sink, 1, "middle");

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,255,255]", 40, 0), ("[179,143,0]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_sink_built_during_a_Match_ends_it_with_the_lights_from_before()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var first = new WledSink(new HttpClient(controller), SteadyDevice(host));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        var second = new WledSink(new HttpClient(controller), SteadyDevice(host));

        await second.SendAsync(Match("match_ended", "redsec"), default);

        Assert.Equal([("[34,197,94]", 255, 0), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Preset_color_on_and_off_are_skipped_while_the_steady_light_runs()
    {
        var host = NewHost();
        var controller = new Controller(host);
        WledDevice Device() => SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "preset", Preset: 3),
            new WledRule("r2", "death", "off"), new WledRule("r3", "health_full", "color", "#00FF00"));

        var sink = new WledSink(new HttpClient(controller), Device());
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("death"), default);
        await sink.SendAsync(Event("health_full"), default);

        Assert.Equal([("[34,197,94]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Outside_a_Match_the_same_rules_run_as_before()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum",
            new WledRule("r1", "match_ended", "preset", Preset: 3), new WledRule("r2", "death", "off")));

        await sink.SendAsync(Event("match_ended"), default); // no REDSEC Match was running
        await sink.SendAsync(Event("death"), default);

        Assert.Equal(["""{"on":true,"ps":3}""", """{"on":false}"""], controller.Posted.Select(p => p.ToJsonString()));
    }

    [Fact]
    public async Task A_multiplayer_Match_keeps_the_rules_and_sends_no_steady_colour()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum", new WledRule("r1", "match_started", "color", "#00FF00")));

        await sink.SendAsync(Match("match_started", "multiplayer"), default);

        Assert.Equal(0, controller.StateReads);
        Assert.Equal(("[0,255,0]", 255, 0), Light(Assert.Single(controller.Posted)));
    }

    [Fact]
    public async Task A_new_sink_during_a_Match_shows_the_state_that_is_current_then()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var first = new WledSink(new HttpClient(controller), SteadyDevice(host));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        var second = new WledSink(new HttpClient(controller), SteadyDevice(host)); // rebuilt by a settings change

        await Show(second, 0, "middle");

        Assert.Equal([("[34,197,94]", 255, 0), ("[122,92,0]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task After_a_Match_ends_during_a_flash_the_next_Match_shows_its_first_colour_right_away()
    {
        // The end of a Match resets the running flash completely, so neither a late send nor a held-back colour remains.
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.5)));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default); // the flash runs while the Match ends
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await sink.SendAsync(Match("match_started", "redsec"), default); // a new Match starts while the old flash still runs
        await Show(sink, 0, "critical");             // shown right away, not held back by the old flash
        await Task.Delay(600);                       // the old flash is over by now and must not send anything more

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,0,0]", 255, 1), Warm, ("[122,16,16]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Switching_the_steady_light_off_during_a_flash_restores_the_lights_and_the_next_Match_shows_right_away()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var first = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.5)));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        await first.SendAsync(Event("kill"), default); // the flash runs when the light is switched off

        await first.ReplacedAsync([]); // the dispatcher hands over once the queue is empty: no sink takes over

        var second = new WledSink(new HttpClient(controller), SteadyDevice(host)); // a Match later, with a sink that shows the state
        await second.SendAsync(Match("match_started", "redsec"), default);
        await Show(second, 0, "critical");

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,0,0]", 255, 1), Warm, ("[122,16,16]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task The_end_of_the_Match_uses_the_flash_save_when_the_Match_save_failed()
    {
        // The save at the start of the Match failed; the flash that ran in between holds the only record of the lights.
        var host = NewHost();
        var controller = new Controller(host) { ReadFails = true };
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.3)));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        controller.ReadFails = false;
        await sink.SendAsync(Event("kill"), default); // the flash's read is the only save of the lights from before the Match
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(500); // the flash's own restore must not come after

        Assert.Equal([("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Switching_off_after_a_failed_Match_save_restores_with_the_flash_save()
    {
        var host = NewHost();
        var controller = new Controller(host) { ReadFails = true };
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.3)));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        controller.ReadFails = false;
        await sink.SendAsync(Event("kill"), default);

        await sink.ReplacedAsync([]); // no sink takes over: the flash's save brings the lights back
        await Task.Delay(500);

        Assert.Equal([("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task The_end_of_the_Match_restores_with_the_flash_save_when_the_send_back_after_the_flash_failed()
    {
        // The Match save failed and the flash's save is the only record of the lights from before it; the send back
        // after the flash fails, but the end of the Match still restores once the controller answers again.
        var host = NewHost();
        var controller = new Controller(host) { ReadFails = true, WriteFailsWhen = n => n == 2 }; // write 2 sends the lights back
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.3)), (_, e) => later.Add(e));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        controller.ReadFails = false;
        await sink.SendAsync(Event("kill"), default); // write 1: the flash saves the warm white as the only record
        await Until(() => later.Count > 0);
        Assert.NotNull(Assert.Single(later));         // write 2: the send back fails

        await sink.SendAsync(Match("match_ended", "redsec"), default); // write 3: the end of the Match still restores

        Assert.Equal([("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Switching_off_after_a_failed_send_back_restores_with_the_flash_save()
    {
        var host = NewHost();
        var controller = new Controller(host) { ReadFails = true, WriteFailsWhen = n => n == 2 };
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", DurationSeconds: 0.3)), (_, e) => later.Add(e));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        controller.ReadFails = false;
        await sink.SendAsync(Event("kill"), default);
        await Until(() => later.Count > 0);
        Assert.NotNull(Assert.Single(later));

        await sink.ReplacedAsync([]); // no sink takes over: the flash's save, kept as the Match's, brings the lights back

        Assert.Equal([("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_successor_whose_address_differs_only_in_case_keeps_the_lights()
    {
        var controller = new Controller("wled-desk.local");
        var sink = new WledSink(new HttpClient(controller), SteadyDevice("wled-desk.local"));
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");

        var successor = new WledSink(new HttpClient(controller),
            new WledDevice("d1", "Desk", "WLED-Desk.Local", null, new SteadyLightSettings { Mode = "health" }));

        await sink.ReplacedAsync([successor]); // the retyped address is the same controller: no restore

        Assert.Equal([("[34,197,94]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_successor_with_the_steady_light_off_restores_whatever_the_address_case_is()
    {
        var controller = new Controller("wled-desk.local");
        var sink = new WledSink(new HttpClient(controller), SteadyDevice("wled-desk.local"));
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");

        var successor = new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", "WLED-Desk.Local"));

        await sink.ReplacedAsync([successor]); // the steady light is off in the successor: the lights come back

        Assert.Equal([("[34,197,94]", 255, 0), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task While_the_save_is_missing_no_colour_is_sent_and_no_other_rule_changes_the_lights()
    {
        var host = NewHost();
        var controller = new Controller(host) { ReadFails = true };
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "preset", Preset: 3)));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        await sink.SendAsync(Event("kill"), default); // the preset is skipped, so it cannot change what has to be saved
        await Assert.ThrowsAsync<HttpRequestException>(() => Show(sink, 2, "full")); // no colour without the save

        Assert.Empty(controller.Posted);
        controller.ReadFails = false;
        await Show(sink, 2, "full");
        Assert.Equal(("[34,197,94]", 255, 0), Light(Assert.Single(controller.Posted)));
    }

    [Fact]
    public async Task A_slow_controller_does_not_shorten_the_flash()
    {
        var host = NewHost();
        var controller = new Controller(host) { PostDelay = TimeSpan.FromMilliseconds(800) };
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", host, [new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.4)]), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        await Until(() => later.Count > 0);

        // The restore comes its full duration after the flash send was answered, not from when the flash arrived.
        var afterSend = controller.PostStarts[1] - controller.PostEnds[0];
        Assert.True(afterSend >= TimeSpan.FromMilliseconds(250), $"the restore came {afterSend.TotalMilliseconds:N0} ms after the flash send ended");
    }

    [Fact]
    public async Task A_play_button_action_waits_for_the_state_that_is_being_shown_and_is_then_skipped()
    {
        var host = NewHost();
        var controller = new Controller(host) { PostBlocker = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "preset", Preset: 3)));
        await sink.SendAsync(Match("match_started", "redsec"), default);

        var showing = Show(sink, 2, "full"); // the POST of the steady colour is held mid-flight
        var playing = sink.RunAsync(sink.Device.Rules[0], default);
        await Task.Delay(100);
        Assert.False(playing.IsCompleted); // the play button waits for the controller's gate
        controller.PostBlocker!.SetResult(true);
        await showing;
        await playing;

        Assert.Equal([("[34,197,94]", 255, 0)], controller.Posted.Select(Light)); // behind the colour the preset is skipped
    }

    [Fact]
    public void A_device_without_rules_gets_a_sink_only_when_its_steady_light_is_on()
    {
        var wled = new WledSettings(true,
        [
            new WledDevice("d1", "Desk", "10.0.9.1"),
            new WledDevice("d2", "Room", "10.0.9.2", null, new SteadyLightSettings { Mode = "health" }),
        ]);
        using var http = new HttpClient();

        Assert.Equal(["WLED Room (10.0.9.2)"], Program.Sinks(new Config([], Wled: wled), http).Select(s => s.ToString()));
        Assert.Empty(Program.Sinks(new Config([], Wled: wled with { Devices = [.. wled.Devices.Take(1)] }), http));
        Assert.Empty(Program.Sinks(new Config([], Wled: wled with { Enabled = false }), http));
    }

    /// <summary>A WLED controller: GET /json/state returns a warm white state, POSTs are recorded. Reads and writes can
    /// be told to fail, a write can be held back or slowed down, and the address is free, because the steady light of a
    /// controller is kept per address.</summary>
    internal sealed class Controller(string host = "192.168.1.50") : HttpMessageHandler
    {
        public string Host { get; } = host;
        public bool Down { get; init; }
        public bool ReadFails { get; set; }
        public bool WriteFails { get; set; }

        /// <summary>Set, only the writes it returns true for fail, by their 1-based number, so a test can fail one send.</summary>
        public Func<int, bool>? WriteFailsWhen { get; set; }

        public int Writes { get; private set; }

        /// <summary>Every POST waits for this before it is answered, so a send can be held mid-flight.</summary>
        public TaskCompletionSource<bool>? PostBlocker { get; init; }

        /// <summary>Every POST takes this long to be answered.</summary>
        public TimeSpan PostDelay { get; init; }

        public List<JsonNode> Posted { get; } = [];

        /// <summary>When each POST arrived and when it was answered.</summary>
        public List<DateTime> PostStarts { get; } = [];
        public List<DateTime> PostEnds { get; } = [];

        public int StateReads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down) throw new HttpRequestException("No route to host.");
            Assert.StartsWith($"http://{Host}/json", request.RequestUri!.ToString());
            if (request.Method == HttpMethod.Get)
            {
                StateReads++;
                if (ReadFails) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"on":true,"bri":80,"ps":-1,"seg":[{"id":0,"col":[[255,160,40],[0,0,0],[0,0,0]],"fx":9,"sx":128,"pal":0}]}"""),
                };
            }
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            PostStarts.Add(DateTime.UtcNow);
            if (PostBlocker is { } blocker) await blocker.Task;
            if (PostDelay > TimeSpan.Zero) await Task.Delay(PostDelay, cancellationToken);
            PostEnds.Add(DateTime.UtcNow);
            if (request.Content.Headers.ContentLength is null) // like WLED on an ESP8266: no chunked bodies
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            var write = ++Writes;
            if (WriteFailsWhen?.Invoke(write) ?? WriteFails) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            lock (Posted) Posted.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") };
        }
    }
}
