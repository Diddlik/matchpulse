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
        await Task.Delay(1200); // past the replaced flash's own end at 1.0 s: it must not post anything more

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

    // ---------- The steady light's sectors mode: health and plates on their own segments ----------

    /// <summary>A device whose steady light shows health on LEDs 1-10, plate one on 15-20 and plate two on 21-30;
    /// LEDs 11-14 stay between two sectors and dark.</summary>
    static WledDevice SectorDevice(string host, params WledRule[] rules) =>
        new("d1", "Desk", host, rules, new SteadyLightSettings
        {
            Mode = "sectors",
            Sectors = [new("health", "health", 1, 10), new("p1", "plate1", 15, 20), new("p2", "plate2", 21, 30)],
        });

    /// <summary>The segment of the controller with this id, or null.</summary>
    static JsonObject? Seg(Controller controller, int id) => controller.Segments.FirstOrDefault(s => (int?)s["id"] == id);

    /// <summary>The colour a segment shows now as "[r,g,b]", or null when it has none.</summary>
    static string? Col(Controller controller, int id) => Seg(controller, id)?["col"]?[0]?.ToJsonString();

    [Fact]
    public async Task The_sectors_show_health_and_plates_on_their_own_segments()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        // The layout: the old segment is gone, three sector segments and the dark gap 11-14 are there, all dark.
        Assert.Null(Seg(controller, 0));
        var layout = controller.Segments;
        Assert.Equal(4, layout.Count);
        Assert.Equal((0, 10, "[0,0,0]"), ((int)Seg(controller, 1)!["start"]!, (int)Seg(controller, 1)!["stop"]!, Col(controller, 1)));
        Assert.Equal((10, 14, 14, 20, 20, 30), ((int)Seg(controller, 2)!["start"]!, (int)Seg(controller, 2)!["stop"]!, (int)Seg(controller, 3)!["start"]!, (int)Seg(controller, 3)!["stop"]!, (int)Seg(controller, 4)!["start"]!, (int)Seg(controller, 4)!["stop"]!));
        Assert.All(layout, s => Assert.Equal("[0,0,0]", Col(controller, (int)s["id"]!)));

        await Show(sink, 1, "middle");
        Assert.Equal(("[234,179,8]", "[160,32,240]", "[0,0,0]", "[0,0,0]"),
            (Col(controller, 1), Col(controller, 3), Col(controller, 4), Col(controller, 2))); // health, p1 dark, p2 dark, gap

        await Show(sink, 2, "middle");
        Assert.Equal(("[234,179,8]", "[160,32,240]", "[160,32,240]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));

        await Show(sink, 0, "middle");
        Assert.Equal(("[234,179,8]", "[0,0,0]", "[0,0,0]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));
    }

    [Fact]
    public async Task Only_health_or_only_plates_kown_lights_only_those_sectors()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, null, "critical"); // health only: the plate sectors stay dark
        Assert.Equal(("[255,48,48]", "[0,0,0]", "[0,0,0]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));

        await Show(sink, 1, null);          // plates only: the health sector is dark
        Assert.Equal(("[0,0,0]", "[160,32,240]", "[0,0,0]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));
    }

    [Fact]
    public async Task Death_colours_every_sector_with_the_dead_colour_dimmed_by_its_own_brightness()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", host, null,
            new SteadyLightSettings { Mode = "sectors", DeadBrightness = 30, Sectors = [new("all", "plate2", 1, 30)] }));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full", dead: true);

        Assert.Equal(("[255,255,255]", 30), (Col(controller, 1), (int)Seg(controller, 1)!["bri"]!));
    }

    [Fact]
    public async Task A_sector_flash_changes_no_other_segment_and_brings_its_own_back()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SectorDevice(host, new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.3, Target: "p2")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "middle");
        await sink.SendAsync(Event("kill"), default);

        Assert.Equal(("[234,179,8]", "[160,32,240]", "[255,0,0]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4))); // only p2 flashed
        await Until(() => later.Count > 0);
        await Task.Delay(100);

        Assert.Null(Assert.Single(later));
        Assert.Equal(("[234,179,8]", "[160,32,240]", "[160,32,240]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));
    }

    [Fact]
    public async Task A_state_during_a_sector_flash_updates_the_other_segments_and_the_flash_gets_the_current_one()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SectorDevice(host, new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.3, Target: "p1")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 1, "middle");
        await sink.SendAsync(Event("kill"), default);
        await Show(sink, 2, "critical"); // during the flash: p1 is held by it, the others change right away
        Assert.Equal(("[255,48,48]", "[255,0,0]", "[160,32,240]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));

        await Until(() => later.Count > 0);
        Assert.Equal(("[255,48,48]", "[160,32,240]", "[160,32,240]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));
    }

    [Fact]
    public async Task A_sector_flash_outside_a_Match_shows_as_a_temporary_segment_and_is_removed()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SectorDevice(host, new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.3, Target: "health")), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        // The user's segment stays, the flash shows on a temporary one over LEDs 1-10.
        Assert.NotNull(Seg(controller, 0));
        var temp = Assert.Single(controller.Segments, s => (int?)s["id"] != 0);
        Assert.Equal(("[0,255,0]", 23, 0, 10), (Col(controller, (int)temp["id"]!), (int)temp["fx"]!, (int)temp["start"]!, (int)temp["stop"]!));

        await Until(() => later.Count > 0);
        await Task.Delay(50);

        Assert.Null(Assert.Single(later));
        var back = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]", 9), ((int)back["id"]!, Col(controller, 0), (int)back["fx"]!));
    }

    [Fact]
    public async Task Two_sector_flashes_run_side_by_side_and_each_brings_its_own_segment_back()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host,
            new WledRule("r1", "kill", "flash", "#FF0000", "solid", 0.5, Target: "p1"),
            new WledRule("r2", "death", "flash", "#0000FF", "solid", 0.2, Target: "p2")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "middle");
        await sink.SendAsync(Event("kill"), default);    // p1 red for half a second
        await Task.Delay(50);
        await sink.SendAsync(Event("death"), default);  // p2 blue for a fifth of a second

        await Until(() => later.Count > 0);             // the short flash is over ...
        await Task.Delay(50);
        Assert.Equal(("[234,179,8]", "[255,0,0]", "[160,32,240]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4))); // ... p2 is steady again, p1 still flashes

        await Until(() => later.Count > 1);
        await Task.Delay(50);
        Assert.Equal(("[234,179,8]", "[160,32,240]", "[160,32,240]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));
        Assert.All(later, e => Assert.Null(e));
    }

    [Fact]
    public async Task A_sector_flash_takes_its_segment_over_from_a_total_flash_and_back_it_is_not_sent_twice()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host,
            new WledRule("r1", "kill", "flash", "#FF0000", "solid", 0.2),                 // every segment
            new WledRule("r2", "death", "flash", "#0000FF", "solid", 0.5, Target: "p2")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "middle");
        await sink.SendAsync(Event("kill"), default);   // the total flash runs ...
        await sink.SendAsync(Event("death"), default); // ... the sector flash takes p2 over from it
        await Until(() => later.Count > 1);
        await Task.Delay(50);

        Assert.Equal(("[234,179,8]", "[160,32,240]", "[160,32,240]"), (Col(controller, 1), Col(controller, 3), Col(controller, 4)));
        Assert.All(later, e => Assert.Null(e)); // the total flash's end did not touch p2 twice, both ends were clean
    }

    [Fact]
    public async Task The_sectors_power_a_strip_that_was_off_on_and_the_Match_puts_it_back_off()
    {
        var host = NewHost();
        var controller = new Controller(host) { On = false };
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        Assert.True(controller.On); // the layout powers the strip on, the steady light is visible from the Match on
        await Show(sink, 2, "full");
        Assert.Equal("[160,32,240]", Col(controller, 4)); // plate two shows its colour

        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.False(controller.On); // the strip is off again, as it was before the Match
        var back = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]", 9), ((int)back["id"]!, Col(controller, 0), (int)back["fx"]!));
    }

    [Fact]
    public async Task A_sector_flash_before_any_state_brings_its_segment_back_dark()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SectorDevice(host, new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.3, Target: "p2")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default); // no Player state came yet
        await sink.SendAsync(Event("kill"), default);
        Assert.Equal("[255,0,0]", Col(controller, 4));

        await Until(() => later.Count > 0);
        await Task.Delay(50);

        Assert.Null(Assert.Single(later));
        Assert.Equal("[0,0,0]", Col(controller, 4)); // dark: no state is known, so the sector shows nothing
    }

    [Fact]
    public async Task A_preview_flash_gives_the_LEDs_it_shares_to_a_newer_one_which_does_not_bring_the_older_back()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host,
            new WledRule("r1", "kill", "flash", "#FF0000", "solid", 1.0),                  // the whole strip, long
            new WledRule("r2", "death", "flash", "#0000FF", "solid", 0.3, Target: "p2")), (_, e) => later.Add(e)); // LEDs 21-30, short

        await sink.SendAsync(Event("kill"), default); // outside a Match: a temporary segment over all LEDs
        var older = (int)Assert.Single(controller.Segments, s => (int?)s["id"] != 0)!["id"]!;
        await sink.SendAsync(Event("death"), default); // takes LEDs 21-30 over

        Assert.Equal(20, (int)Seg(controller, older)!["stop"]!); // the older one gave LEDs 21-30 up
        await Until(() => later.Count > 0);            // the short one is over ...
        Assert.Equal(20, (int)Seg(controller, older)!["stop"]!); // ... and the older one does not cover 21-30 again
        await Until(() => later.Count > 1);
        await Task.Delay(50);

        Assert.All(later, e => Assert.Null(e));
        Assert.Single(controller.Segments);            // only the user's segment is left
    }

    [Fact]
    public async Task A_preview_flash_splits_the_older_around_what_it_takes_and_removes_all_of_it_at_its_end()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host,
            new WledRule("r1", "kill", "flash", "#FF0000", "solid", 1.0),                 // the whole strip, long
            new WledRule("r2", "death", "flash", "#0000FF", "solid", 0.3, Target: "p1")), (_, e) => later.Add(e)); // LEDs 15-20, short

        await sink.SendAsync(Event("kill"), default); // a temporary segment over all LEDs
        var older = (int)Assert.Single(controller.Segments, s => (int?)s["id"] != 0)!["id"]!;
        await sink.SendAsync(Event("death"), default); // takes LEDs 15-20 out of the middle

        Assert.Equal((0, 14), ((int)Seg(controller, older)!["start"]!, (int)Seg(controller, older)!["stop"]!));
        var parts = controller.Segments.Where(s => (int?)s["id"] is { } id && id != 0 && id != older).ToList();
        Assert.Equal([(14, 20), (20, 30)], parts.Select(s => ((int)s["start"]!, (int)s["stop"]!)).Order().ToList());
        // The parts of the older preview still show what it showed: red, solid — also the one split into a new segment.
        Assert.Equal("[255,0,0]", Col(controller, older));
        var split = Assert.Single(parts, s => (int)s["start"]! == 20);
        Assert.Equal(("[255,0,0]", 0), (Col(controller, (int)split["id"]!), (int)split["fx"]!));
        await Until(() => later.Count > 1); // both previews are over
        await Task.Delay(50);

        Assert.All(later, e => Assert.Null(e));
        Assert.Single(controller.Segments); // every part of both previews is gone, the user's segment stays
    }

    [Fact]
    public async Task An_older_preview_ending_late_does_not_delete_the_segment_a_newer_one_reused()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host,
            new WledRule("r1", "kill", "flash", "#FF0000", "solid", 0.6, Target: "p1"),   // LEDs 15-20, long
            new WledRule("r2", "death", "flash", "#0000FF", "solid", 0.1, Target: "p1"),  // the same sector, short
            new WledRule("r3", "redsec_victory", "flash", "#00FF00", "solid", 0.8, Target: "p1")));

        await sink.SendAsync(Event("kill"), default);      // the long red one on a temporary segment
        await sink.SendAsync(Event("death"), default);     // the short blue one takes the sector over; the red segment goes with it
        await Until(() => later.Count > 0);                // the short one is over; the long red one's timer still runs
        await sink.SendAsync(Event("redsec_victory"), default); // the green one reuses the segment id the red one gave up
        await Task.Delay(700);                             // the red one's time is up by now, the green one still runs

        Assert.Equal("[0,255,0]", Col(controller, 1));     // the reused segment was not deleted by the older one's end
        await Until(() => later.Count > 1);
        await Task.Delay(50);

        Assert.All(later, e => Assert.Null(e));
        Assert.Single(controller.Segments);                // only the user's segment is left
    }

    [Fact]
    public async Task A_third_preview_trimming_a_split_older_preview_still_removes_every_part_of_the_older_preview()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host,
            [
                new WledRule("r1", "kill", "flash", "#FF0000", "solid", 0.45),                  // A: LEDs 1-30
                new WledRule("r2", "death", "flash", "#0000FF", "solid", 0.15, Target: "p1"),   // B: LEDs 15-20 (splits A into 0..14 and 20..30)
                new WledRule("r3", "redsec_victory", "flash", "#00FF00", "solid", 0.85, Target: "head"), // C: LEDs 1-5 (trims A's left part to 5..14)
            ],
            new SteadyLightSettings
            {
                Mode = "sectors",
                Sectors = [new("head", "health", 1, 5), new("p1", "plate1", 15, 20), new("p2", "plate2", 21, 30)],
            });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("death"), default);
        await sink.SendAsync(Event("redsec_victory"), default);

        var temp = controller.Segments.Where(s => (int?)s["id"] != 0).ToList();
        Assert.Equal([(0, 5, "[0,255,0]"), (5, 14, "[255,0,0]"), (14, 20, "[0,0,255]"), (20, 30, "[255,0,0]")],
            temp.Select(s => ((int)s["start"]!, (int)s["stop"]!, s["col"]![0]!.ToJsonString())).OrderBy(x => x.Item1).ToList());

        await Until(() => later.Count >= 2); // B and A have both ended; C is still running
        await Task.Delay(50);

        var remaining = controller.Segments.Where(s => (int?)s["id"] != 0).ToList();
        Assert.DoesNotContain(remaining, s => s["col"]![0]!.ToJsonString() == "[255,0,0]");
        Assert.DoesNotContain(remaining, s => (int)s["start"]! == 5 && (int)s["stop"]! == 14);
        Assert.DoesNotContain(remaining, s => (int)s["start"]! == 20 && (int)s["stop"]! == 30);

        await Until(() => later.Count >= 3); // C ends too
        await Task.Delay(50);

        Assert.All(later, e => Assert.Null(e));
        var back = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]", 9), ((int)back["id"]!, Col(controller, 0), (int)back["fx"]!));
    }

    [Fact]
    public async Task A_sector_flash_ending_after_a_colour_change_uses_the_colour_that_is_set_by_now()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var first = new WledSink(new HttpClient(controller),
            SectorDevice(host, new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.5, Target: "p1")), (_, e) => later.Add(e));

        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 1, "middle");          // p1 shows purple
        await first.SendAsync(Event("kill"), default); // p1 flashes red

        var second = new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", host, null,
            new SteadyLightSettings
            {
                Mode = "sectors",
                PlateColor = "#00FF00",
                Sectors = [new("health", "health", 1, 10), new("p1", "plate1", 15, 20), new("p2", "plate2", 21, 30)],
            }));
        await first.ReplacedAsync([second]);

        await Until(() => later.Count > 0);
        await Task.Delay(50);

        Assert.Null(Assert.Single(later));
        Assert.Equal("[0,255,0]", Col(controller, 3)); // p1 shows green, not the old purple
    }

    [Fact]
    public async Task A_Match_whose_state_cannot_be_read_sends_no_sector_layout()
    {
        var host = NewHost();
        var controller = new Controller(host) { ReadFails = true };
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));

        var untouched = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]"), ((int)untouched["id"]!, Col(controller, 0)));
    }

    [Fact]
    public async Task The_end_of_the_Match_puts_the_segments_back_with_their_borders_colours_and_effects()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        var back = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]", 9, 128, 0), ((int)back["id"]!, Col(controller, 0), (int)back["fx"]!, (int)back["sx"]!, (int)back["pal"]!));
        Assert.Null(back["start"]); // the borders of before are back, too
    }

    [Fact]
    public async Task The_end_of_the_Match_during_a_sector_flash_still_puts_everything_back()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller),
            SectorDevice(host, new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.5, Target: "p1")));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default); // the flash runs while the Match ends
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(700); // the flash is over by now and must not send anything more

        var back = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]", 9), ((int)back["id"]!, Col(controller, 0), (int)back["fx"]!));
    }

    [Fact]
    public async Task A_mode_change_during_a_Match_puts_the_sector_layout_back_first()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var first = new WledSink(new HttpClient(controller), SectorDevice(host));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");

        var second = new WledSink(new HttpClient(controller), SteadyDevice(host, "health")); // the steady light changed its mode
        await first.ReplacedAsync([second]);

        var back = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]", 9), ((int)back["id"]!, Col(controller, 0), (int)back["fx"]!));
    }

    [Theory]
    [InlineData(false)] // the Match ends before the next state
    [InlineData(true)]  // the next state writes the layout after all
    public async Task A_layout_change_that_failed_leaves_no_segment_behind_after_the_Match(bool stateAfterFailure)
    {
        var host = NewHost();
        var controller = new Controller(host);
        var first = new WledSink(new HttpClient(controller), SectorDevice(host));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");

        // The border of the health sector moves during the Match, and the controller refuses the new layout once.
        var second = new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", host, null, new SteadyLightSettings
        {
            Mode = "sectors",
            Sectors = [new("health", "health", 1, 8), new("p1", "plate1", 15, 20), new("p2", "plate2", 21, 30)],
        }));
        await first.ReplacedAsync([second]);
        controller.WriteFails = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Show(second, 2, "full"));
        controller.WriteFails = false;
        Assert.Equal(4, controller.Segments.Count); // the layout of before is still on the controller
        if (stateAfterFailure)
        {
            await Show(second, 2, "full");
            Assert.Equal([8, 14, 20, 30], controller.Segments.Select(s => (int)s["stop"]!).Order());
        }

        await second.SendAsync(Match("match_ended", "redsec"), default);

        var back = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]", 9), ((int)back["id"]!, Col(controller, 0), (int)back["fx"]!));
    }

    [Fact]
    public async Task A_sector_that_reaches_beyond_the_LEDs_is_a_clear_error_and_changes_nothing()
    {
        var host = NewHost();
        var controller = new Controller(host) { LedCount = 20 }; // p2 (21-30) does not fit
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => sink.SendAsync(Match("match_started", "redsec"), default));

        Assert.Contains("p2", error.Message);  // the sector that does not fit is named
        Assert.Contains("20", error.Message);  // and so is what the controller has
        var untouched = Assert.Single(controller.Segments);
        Assert.Equal((0, "[255,160,40]"), ((int)untouched["id"]!, Col(controller, 0)));
    }

    [Fact]
    public async Task Too_many_segments_for_the_controller_is_a_clear_error()
    {
        var host = NewHost();
        var controller = new Controller(host) { MaxSeg = 2 }; // health, gap, p1, p2 need four
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => sink.SendAsync(Match("match_started", "redsec"), default));

        Assert.Contains("4", error.Message);
        Assert.Contains("2", error.Message);
        Assert.Equal(1, controller.Segments.Count); // nothing was changed
    }

    [Fact]
    public async Task Steady_preview_shows_spectrum_colour_and_dead_brightness_and_restores_lights()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var device = SteadyDevice(host, "spectrum");
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await sink.PreviewSteadyAsync(new PlayerState("m1", 2, "full", false), 0.15, default);
        Assert.Equal(("[34,197,94]", 255, 0), Light(controller.Posted[0])); // #22C55E
        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal(Warm, Light(controller.Posted.Last()));

        await sink.PreviewSteadyAsync(new PlayerState("m1", null, null, Dead: true), 0.15, default);
        Assert.Equal(("[255,255,255]", 40, 0), Light(controller.Posted[2])); // dead colour & brightness
        await Until(() => later.Count >= 2);
        Assert.Null(later[1]);
        Assert.Equal(Warm, Light(controller.Posted.Last()));
    }

    [Fact]
    public async Task Back_to_back_steady_previews_restore_the_state_from_before_the_first()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum"), (_, e) => later.Add(e));

        await sink.PreviewSteadyAsync(new PlayerState("m1", 2, "full", false), 0.3, default);
        await sink.PreviewSteadyAsync(new PlayerState("m1", 0, "critical", false), 0.15, default);
        await Until(() => later.Count >= 1);
        await Task.Delay(250);

        Assert.Single(later);
        Assert.Null(later[0]);
        Assert.Equal(("[122,16,16]", 255, 0), Light(controller.Posted[1])); // #7A1010
        Assert.Equal(Warm, Light(controller.Posted.Last()));
    }

    [Fact]
    public async Task Steady_preview_in_sectors_mode_shows_sectors_and_restores_power_and_segments()
    {
        var host = NewHost();
        var controller = new Controller(host) { On = false };
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host), (_, e) => later.Add(e));

        await sink.PreviewSteadyAsync(new PlayerState("m1", 1, "middle", false), 0.15, default);
        Assert.True(controller.On);
        var previewSegs = controller.Segments.Where(s => (int?)s["id"] != 0).ToList();
        Assert.Equal(4, previewSegs.Count); // health, gap, p1, p2
        Assert.Contains(previewSegs, s => s["col"]?[0]?.ToJsonString() == "[234,179,8]"); // middle #EAB308
        Assert.Contains(previewSegs, s => s["col"]?[0]?.ToJsonString() == "[160,32,240]"); // plate1 #A020F0

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.False(controller.On); // power restored
        Assert.Single(controller.Segments); // only original segment 0 remains
        Assert.Equal(0, (int)controller.Segments[0]["id"]!);
    }

    [Fact]
    public async Task Steady_preview_in_sectors_mode_during_a_match_returns_to_live_match_state()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full"); // health green, p1 & p2 purple

        await sink.PreviewSteadyAsync(new PlayerState("m1", 0, "critical", false), 0.15, default);
        var during = controller.Segments;
        Assert.Contains(during, s => s["col"]?[0]?.ToJsonString() == "[255,48,48]"); // critical #FF3030

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        var after = controller.Segments;
        Assert.Contains(after, s => s["col"]?[0]?.ToJsonString() == "[34,197,94]"); // back to full #22C55E
        Assert.Equal(2, after.Count(s => s["col"]?[0]?.ToJsonString() == "[160,32,240]")); // both plates purple again
    }

    [Fact]
    public async Task Command_during_steady_sector_preview_is_not_overwritten_when_preview_ends()
    {
        var host = NewHost();
        var controller = new Controller(host) { On = false };
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller), SectorDevice(host), (_, e) => later.Add(e));

        await sink.PreviewSteadyAsync(new PlayerState("m1", 1, "full", false), 0.25, default);
        var writesAfterPreview = controller.Writes;
        await sink.RunAsync(new WledRule("r1", "kill", "color", Color: "#0000FF"), default);
        Assert.True(controller.On);
        Assert.Equal(writesAfterPreview + 1, controller.Writes);

        await Until(() => later.Count >= 1);
        await Task.Delay(50);
        Assert.True(controller.On); // preview restore did NOT turn it back off over the newer command
        Assert.Single(controller.Segments);
    }

    [Fact]
    public async Task Brief_steady_mode_shows_status_for_configured_duration_and_restores_without_blocking_other_rules()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host, [new WledRule("r1", "kill", "preset", Preset: 5)],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "brief", DisplaySeconds = 0.2 });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full"); // #22C55E
        Assert.Equal(("[34,197,94]", 255, 0), Light(controller.Posted[0]));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal(Warm, Light(controller.Posted.Last()));

        // Brief mode does not block non-flash rules during a Match.
        await sink.RunAsync(device.Rules[0], default);
        Assert.Equal(5, (int)controller.Posted.Last()["ps"]!);
    }

    [Fact]
    public async Task Continuous_steady_mode_with_flash_on_change_flashes_then_settles_solid()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host, [],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "continuous", FlashOnChange = true, FlashEffect = "strobe", FlashSeconds = 0.15 });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal(("[34,197,94]", 255, 23), Light(controller.Posted[0])); // strobe fx = 23

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal(("[34,197,94]", 255, 0), Light(controller.Posted.Last())); // settled solid
    }

    [Fact]
    public async Task Brief_steady_mode_with_flash_on_change_flashes_then_holds_solid_then_restores()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host, [],
            new SteadyLightSettings { Mode = "health", Behavior = "brief", DisplaySeconds = 0.35, FlashOnChange = true, FlashEffect = "blink", FlashSeconds = 0.12 });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await Show(sink, 2, "middle"); // #EAB308
        Assert.Equal(("[234,179,8]", 255, 1), Light(controller.Posted[0])); // blink fx = 1

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.True(controller.Posted.Count >= 3);
        Assert.Equal(("[234,179,8]", 255, 0), Light(controller.Posted[1])); // phase 2 solid
        Assert.Equal(Warm, Light(controller.Posted.Last())); // restored
    }

    [Fact]
    public async Task Brief_sectors_mode_shows_temporarily_and_restores_original_state()
    {
        var host = NewHost();
        var controller = new Controller(host) { On = false };
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host, [],
            new SteadyLightSettings
            {
                Mode = "sectors", Behavior = "brief", DisplaySeconds = 0.15,
                Sectors = [new("health", "health", 1, 10), new("p1", "plate1", 15, 20)],
            });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        Assert.False(controller.On); // match_started does not lock strip in brief mode

        await Show(sink, 1, "full");
        Assert.True(controller.On);
        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.False(controller.On);
        Assert.Single(controller.Segments);
    }

    [Fact]
    public async Task Switching_from_continuous_to_brief_during_match_restores_pre_match_lights()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var continuous = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum"));
        await continuous.SendAsync(Match("match_started", "redsec"), default);
        await Show(continuous, 2, "full");
        Assert.Equal(("[34,197,94]", 255, 0), Light(controller.Posted.Last()));

        var brief = new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", host, [],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "brief", DisplaySeconds = 1.0 }));
        await continuous.ReplacedAsync([brief]);
        Assert.Equal(Warm, Light(controller.Posted.Last()));
    }

    static Task Withdraw(WledSink sink) => ((IPlayerStateSink)sink).SendStateAsync(new PlayerState("m1", null, null, false), default);

    [Theory]
    [InlineData("spectrum")]
    [InlineData("health")]
    public async Task Withdrawing_state_in_continuous_mode_restores_pre_match_lights_and_keeps_match_active(string mode)
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, mode));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal(("[34,197,94]", 255, 0), Light(controller.Posted.Last()));

        await Withdraw(sink);
        Assert.Equal([("[34,197,94]", 255, 0), Warm], controller.Posted.Select(Light));

        // The Match is still active and slot.Saved is intact: the same colour paints again and match_ended restores.
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal([("[34,197,94]", 255, 0), Warm, ("[34,197,94]", 255, 0), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Withdrawing_state_before_any_colour_is_a_noop()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum"));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Withdraw(sink);

        Assert.Empty(controller.Posted);
    }

    [Fact]
    public async Task Partial_plates_only_state_keeps_previous_steady_colour()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var sink = new WledSink(new HttpClient(controller), SteadyDevice(host, "spectrum"));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await ((IPlayerStateSink)sink).SendStateAsync(new PlayerState("m1", 1, null, false), default);

        Assert.Single(controller.Posted);
        Assert.Equal(("[34,197,94]", 255, 0), Light(controller.Posted[0]));
    }

    [Fact]
    public async Task Withdrawing_state_during_rule_flash_lets_flash_finish_then_restores_pre_match_lights()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var sink = new WledSink(new HttpClient(controller),
            SteadyDevice(host, "spectrum", new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.35)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await Withdraw(sink);

        // The rule flash must not be cut short.
        Assert.Equal(2, controller.Posted.Count);
        Assert.Equal(("[255,0,0]", 255, 1), Light(controller.Posted.Last()));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal([("[34,197,94]", 255, 0), ("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));

        // The Match is still active: a later confirmed state paints and match_ended restores.
        await Show(sink, 0, "critical");
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal([("[34,197,94]", 255, 0), ("[255,0,0]", 255, 1), Warm, ("[122,16,16]", 255, 0), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Withdrawing_state_during_flash_on_change_cancels_it_and_restores_immediately()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host, [],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "continuous", FlashOnChange = true, FlashEffect = "strobe", FlashSeconds = 0.4 });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal(("[34,197,94]", 255, 23), Light(controller.Posted[0]));

        await Withdraw(sink);
        Assert.Equal([("[34,197,94]", 255, 23), Warm], controller.Posted.Select(Light));

        await Task.Delay(550);
        Assert.Equal(2, controller.Posted.Count); // no stale timer send after FlashSeconds

        await Show(sink, 2, "full");
        Assert.Equal(("[34,197,94]", 255, 23), Light(controller.Posted.Last()));
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal(Warm, Light(controller.Posted.Last()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Withdrawing_state_in_brief_mode_cancels_active_display_immediately(bool flashOnChange)
    {
        var host = NewHost();
        var controller = new Controller(host);
        var device = new WledDevice("d1", "Desk", host, [],
            new SteadyLightSettings { Mode = "health", Behavior = "brief", DisplaySeconds = 0.6, FlashOnChange = flashOnChange, FlashEffect = "blink", FlashSeconds = 0.2 });
        var sink = new WledSink(new HttpClient(controller), device);

        await Show(sink, 2, "middle");
        Assert.Single(controller.Posted);

        await Withdraw(sink);
        Assert.Equal(2, controller.Posted.Count);
        Assert.Equal(Warm, Light(controller.Posted.Last()));

        await Task.Delay(750);
        Assert.Equal(2, controller.Posted.Count);
    }

    [Fact]
    public async Task Withdrawing_state_in_brief_mode_when_idle_or_during_rule_flash_is_safe()
    {
        var host = NewHost();
        var controller = new Controller(host);
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host, [new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.3)],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "brief", DisplaySeconds = 0.6 });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await Withdraw(sink);
        Assert.Empty(controller.Posted);

        await sink.SendAsync(Event("kill"), default);
        await Withdraw(sink);
        Assert.Single(controller.Posted); // rule flash not cut short

        await Until(() => later.Count >= 1);
        Assert.Equal([("[255,0,0]", 255, 1), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Withdrawing_state_in_brief_sectors_mode_cancels_display_and_ignores_idle()
    {
        var host = NewHost();
        var controller = new Controller(host) { On = false };
        var device = new WledDevice("d1", "Desk", host, [],
            new SteadyLightSettings
            {
                Mode = "sectors", Behavior = "brief", DisplaySeconds = 0.6,
                Sectors = [new("health", "health", 1, 10), new("p1", "plate1", 15, 20)],
            });
        var sink = new WledSink(new HttpClient(controller), device);

        await Withdraw(sink);
        Assert.Empty(controller.Posted);
        Assert.False(controller.On);

        await Show(sink, 1, "full");
        Assert.True(controller.On);
        Assert.True(controller.Segments.Count > 1);

        await Withdraw(sink);
        Assert.False(controller.On);
        Assert.Single(controller.Segments);
        var countAfterWithdraw = controller.Posted.Count;

        await Task.Delay(750);
        Assert.Equal(countAfterWithdraw, controller.Posted.Count);
    }

    [Fact]
    public async Task Withdrawing_state_in_brief_sectors_mode_keeps_overlapping_rule_flash_running()
    {
        var host = NewHost();
        var controller = new Controller(host) { On = false };
        var later = new List<Exception?>();
        var device = new WledDevice("d1", "Desk", host,
            [new WledRule("r1", "kill", "flash", "#FF0000", "blink", 0.35, Target: "p1")],
            new SteadyLightSettings
            {
                Mode = "sectors", Behavior = "brief", DisplaySeconds = 0.8,
                Sectors = [new("health", "health", 1, 10), new("p1", "plate1", 15, 20)],
            });
        var sink = new WledSink(new HttpClient(controller), device, (_, e) => later.Add(e));

        await Show(sink, 1, "full");
        await sink.SendAsync(Event("kill"), default);
        await Withdraw(sink);

        // Rule flash on p1 is still active, so the strip must remain on until it finishes.
        Assert.True(controller.On);
        await Until(() => later.Count >= 2);
        Assert.False(controller.On);
        Assert.Single(controller.Segments);
    }

    [Theory]
    [InlineData("invalid", 3.0, "blink", 1.0)]
    [InlineData("brief", 0.2, "blink", 1.0)]
    [InlineData("brief", 31.0, "blink", 1.0)]
    [InlineData("continuous", 3.0, "rainbow", 1.0)]
    [InlineData("continuous", 3.0, "blink", 0.05)]
    [InlineData("continuous", 3.0, "blink", 11.0)]
    public void Invalid_steady_behavior_or_flash_settings_are_rejected(string behavior, double displaySec, string flashEffect, double flashSec)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mp-steady-{Guid.NewGuid():N}.json");
        try
        {
            var cfg = new Config([]) with
            {
                Wled = new WledSettings(true, [new WledDevice("d1", "Desk", "wled.lan", [],
                    new SteadyLightSettings { Mode = "spectrum", Behavior = behavior, DisplaySeconds = displaySec, FlashEffect = flashEffect, FlashSeconds = flashSec })]),
            };
            Assert.Throws<InvalidDataException>(() => cfg.Save(path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    /// <summary>A WLED controller: GET /json/state returns a warm white state and GET /json/info its LED count, POSTs
    /// are recorded and carried out on the segments they carry, so the end state can be compared. Reads and writes can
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

        /// <summary>What /json/info reports about the strip and the segment limit.</summary>
        public int LedCount { get; set; } = 30;
        public int MaxSeg { get; set; } = 8;

        public List<JsonNode> Posted { get; } = [];

        /// <summary>When each POST arrived and when it was answered.</summary>
        public List<DateTime> PostStarts { get; } = [];
        public List<DateTime> PostEnds { get; } = [];

        public int StateReads { get; private set; }

        // The segments the controller carries: one warm white one over the whole strip, like a fresh controller.
        readonly List<JsonObject> _segments =
        [
            new() { ["id"] = 0, ["col"] = new JsonArray(new JsonArray(255, 160, 40), new JsonArray(0, 0, 0), new JsonArray(0, 0, 0)), ["fx"] = 9, ["sx"] = 128, ["pal"] = 0 },
        ];
        /// <summary>Whether the strip is powered on; a POST with "on" sets it.</summary>
        public bool On { get; set; } = true;
        int _bri = 80;

        /// <summary>The segments the controller carries now, in its order.</summary>
        public List<JsonObject> Segments { get { lock (_segments) return [.. _segments.Select(s => (JsonObject)s.DeepClone())]; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down) throw new HttpRequestException("No route to host.");
            Assert.StartsWith($"http://{Host}/json", request.RequestUri!.ToString());
            if (request.Method == HttpMethod.Get)
            {
                StateReads++;
                if (ReadFails) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (request.RequestUri!.AbsolutePath.EndsWith("/info"))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"name\":\"WLED\",\"ver\":\"24.03\",\"leds\":{\"count\":" + LedCount + ",\"maxseg\":" + MaxSeg + "}}"),
                    };
                lock (_segments)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"on\":" + (On ? "true" : "false") + ",\"bri\":" + _bri + ",\"ps\":-1,\"seg\":"
                            + new JsonArray([.. _segments.Select(s => (JsonNode)s.DeepClone())]).ToJsonString() + "}"),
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
            if (body["on"] is { } on) On = (bool)on;
            if (body["bri"] is { } bri) _bri = (int)bri;
            if (body["seg"] is JsonArray segments) foreach (var segment in segments) ApplySegment((JsonObject)segment!);
            else if (body["seg"] is JsonObject single) ApplySegment(single);
            lock (Posted) Posted.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") };
        }

        /// <summary>One segment of a POST: stop 0 removes it, otherwise its fields are carried into the segment of that id.</summary>
        void ApplySegment(JsonObject segment)
        {
            var id = (int?)segment["id"] ?? 0;
            lock (_segments)
            {
                if (segment["stop"] is { } stop && (int)stop == 0) { _segments.RemoveAll(s => (int?)s["id"] == id); return; }
                var target = _segments.FirstOrDefault(s => (int?)s["id"] == id);
                if (target is null) _segments.Add(target = new JsonObject { ["id"] = id });
                foreach (var key in new[] { "start", "stop", "col", "fx", "sx", "pal", "bri", "grp", "sp", "of", "rev", "mi", "sel" })
                    if (segment[key] is { } value) target[key] = value.DeepClone();
            }
        }
    }
}
