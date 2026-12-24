using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace MatchPulse.Tests;

// The WLED HTTP client, the tolerant state model and the sink against a fake transport.
public sealed class WledTransportTests
{
    static readonly DateTimeOffset When = new(2026, 11, 23, 20, 0, 0, TimeSpan.FromHours(1));

    [Theory]
    [InlineData("192.168.1.50", "http://192.168.1.50/json")]
    [InlineData("http://192.168.1.50/", "http://192.168.1.50/json")]
    [InlineData("https://192.168.1.50", "http://192.168.1.50/json")]
    [InlineData(" http://192.168.1.50/ ", "http://192.168.1.50/json")]
    [InlineData("wled.local", "http://wled.local/json")]
    [InlineData("192.168.1.50:8080", "http://192.168.1.50:8080/json")]
    public void Addresses_normalize_to_the_json_endpoint(string host, string expected) =>
        Assert.Equal(expected, WledHttpClient.BaseUrl(host));

    [Fact]
    public async Task Every_call_hits_its_endpoint()
    {
        var recorder = new Recorder();
        var client = new WledHttpClient(new HttpClient(recorder), "192.168.1.50");

        await client.ReadRootAsync(default);
        await client.ReadStateAsync(default);
        await client.ReadInfoAsync(default);
        await client.ReadEffectsAsync(default);
        await client.ReadPalettesAsync(default);
        await client.ReadPresetsAsync(default);
        await client.SendAsync(new JsonObject { ["on"] = true }, default);

        Assert.Equal(
        [
            ("http://192.168.1.50/json", HttpMethod.Get),
            ("http://192.168.1.50/json/state", HttpMethod.Get),
            ("http://192.168.1.50/json/info", HttpMethod.Get),
            ("http://192.168.1.50/json/effects", HttpMethod.Get),
            ("http://192.168.1.50/json/palettes", HttpMethod.Get),
            ("http://192.168.1.50/presets.json", HttpMethod.Get),
            ("http://192.168.1.50/json/state", HttpMethod.Post),
        ], recorder.Requests.Select(r => (r.RequestUri!.ToString(), r.Method)));
    }

    [Fact]
    public async Task Post_sends_a_fixed_length_body_and_reports_an_error_status()
    {
        var recorder = new Recorder();
        var client = new WledHttpClient(new HttpClient(recorder), "192.168.1.50");

        await client.SendAsync(new JsonObject { ["on"] = true }, default);

        Assert.NotNull(recorder.LastPostLength);
        recorder.Status = HttpStatusCode.BadRequest;
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(new JsonObject { ["on"] = false }, default));
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [Fact]
    public async Task Reads_pass_their_cancellation_token_on()
    {
        var recorder = new Recorder { Delay = TimeSpan.FromSeconds(5) };
        var client = new WledHttpClient(new HttpClient(recorder), "192.168.1.50");
        using var cts = new CancellationTokenSource();

        var pending = client.ReadInfoAsync(cts.Token);
        await Task.Delay(100);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Test_reads_the_info_endpoint_and_names_the_controller()
    {
        var recorder = new Recorder { Response = """{"name":"Desk","ver":"ESPEasy esp8266_12"}""" };

        Assert.Equal("Desk ESPEasy esp8266_12", await WledSink.TestAsync(new HttpClient(recorder), "192.168.1.50", default));
        Assert.Equal("http://192.168.1.50/json/info", Assert.Single(recorder.Requests).RequestUri!.ToString());
    }

    [Fact]
    public void State_parses_the_same_from_a_full_answer_and_from_the_state_alone()
    {
        const string state = """{"on":true,"bri":80,"ps":-1,"seg":[{"id":0,"col":[[255,160,40],[0,0,0],[0,0,0]],"fx":9,"sx":128,"pal":0}]}""";
        var full = WledState.Parse(JsonNode.Parse($$$"""{"success":true,"state":{{{state}}},"info":{"name":"Desk"}}"""), When);
        var bare = WledState.Parse(JsonNode.Parse(state), When);

        Assert.NotNull(full);
        Assert.Equal((bare!.On, bare.Brightness, bare.Preset, bare.Effect, bare.Segments.Count),
            (full!.On, full.Brightness, full.Preset, full.Effect, full.Segments.Count));
        Assert.Equal(bare.Segments[0].Colors, full.Segments[0].Colors);
        Assert.Equal((true, 80, -1), (full.On, full.Brightness, full.Preset));
        Assert.Equal(new[] { 255, 160, 40 }, full.Color);
        Assert.Equal(9, full.Effect);
        Assert.Equal(When, full.UpdatedAt);
    }

    [Fact]
    public void State_takes_colour_and_effect_from_the_main_segment_and_keeps_every_channel()
    {
        var state = WledState.Parse(JsonNode.Parse(
            """{"mainseg":1,"seg":[{"id":0,"col":[[1,2,3]],"fx":0},{"id":1,"col":[[10,20,30,255],[40,50,60,0]],"fx":3,"sx":64,"pal":7}]}"""), When);

        Assert.NotNull(state);
        Assert.Equal(new[] { 10, 20, 30, 255 }, state!.Color);
        Assert.Equal(3, state.Effect);
        Assert.Equal(2, state.Segments.Count);
        Assert.Equal(new[] { 10, 20, 30, 255 }, state.Segments[1].Colors[0]); // the white channel survives
    }

    [Fact]
    public void State_parses_odd_answers_without_throwing()
    {
        Assert.Null(WledState.Parse(null, When));

        // A null "state" falls back to the root, which holds nothing: every field stays null.
        var wrapped = WledState.Parse(JsonNode.Parse("""{"state":null}"""), When);
        Assert.NotNull(wrapped);
        Assert.Null(wrapped!.On);

        var empty = WledState.Parse(JsonNode.Parse("{}"), When);
        Assert.NotNull(empty);
        Assert.Null(empty!.On);
        Assert.Null(empty.Brightness);
        Assert.Null(empty.Preset);
        Assert.Null(empty.Color);
        Assert.Empty(empty.Segments);

        var odd = WledState.Parse(JsonNode.Parse("""{"on":"yes","bri":"hot","seg":[null,{"col":"red"},{"id":"zero","fx":null},[1,2]]}"""), When);
        Assert.NotNull(odd);
        Assert.Null(odd!.On);
        Assert.Null(odd.Brightness);
        Assert.Null(odd.Color);
        Assert.Equal(4, odd.Segments.Count); // null and array entries stay as empty segments, wrong types are ignored
        Assert.All(odd.Segments, s =>
        {
            Assert.Null(s.Id);
            Assert.Null(s.Fx);
            Assert.Null(s.Sx);
            Assert.Null(s.Pal);
            Assert.Empty(s.Colors);
        });
    }

    [Fact]
    public void State_keeps_the_slot_of_invalid_colours_instead_of_making_zeros_or_shifting()
    {
        // The first colour has a string channel, the second a null one: both count as missing colour data and
        // stay as null, so the valid RGBW colour keeps slot 2 with every channel instead of moving to slot 0.
        var state = WledState.Parse(JsonNode.Parse(
            """{"seg":[{"id":0,"col":[["r",2,3],[null,5,6],[10,20,30,255]]}]}"""), When);

        Assert.NotNull(state);
        Assert.Equal(3, state!.Segments[0].Colors.Count);
        Assert.Null(state.Segments[0].Colors[0]);
        Assert.Null(state.Segments[0].Colors[1]);
        Assert.Equal(new[] { 10, 20, 30, 255 }, state.Segments[0].Colors[2]);
        // An invalid first entry must not hand out a later colour as the (wrong) primary colour.
        Assert.Null(state.Color);
    }

    [Fact]
    public async Task A_flash_restores_invalid_colour_slots_as_null_and_moves_nothing()
    {
        var saved = WledState.Parse(JsonNode.Parse(
            """{"seg":[{"id":0,"col":[[null,2,3],[10,20,30,255]],"fx":9,"sx":128,"pal":0}]}"""), When);
        var transport = new FakeTransport { State = saved };
        var later = new List<Exception?>();
        var sink = new WledSink(transport, $"http://fake-{Guid.NewGuid():N}/json", new WledDevice("d1", "Desk", "192.168.1.50",
            [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.2)]), (_, e) => later.Add(e));

        await sink.SendAsync(new GameEvent("kill", "m1", 2, When, new Dictionary<string, string>()), default);

        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        Assert.Null(Assert.Single(later));
        // The invalid colour stays a null in slot 0; the valid colour stays in slot 1, not in slot 0.
        Assert.Equal(
            """[{"id":0,"col":[null,[10,20,30,255]],"fx":9,"sx":128,"pal":0}]""",
            transport.Sent.Last()["seg"]!.ToJsonString());
    }

    [Fact]
    public void State_is_immutable_even_when_it_is_built_from_mutable_lists()
    {
        var colors = new List<int> { 1, 2, 3 };
        var segmentColors = new List<List<int>> { colors };
        var segments = new List<WledSegment> { new() { Id = 0, Colors = segmentColors } };

        var state = new WledState { Color = colors, Segments = segments };
        colors.Add(4);
        colors[0] = 99;
        segmentColors.Clear();
        segments.Clear();

        Assert.Equal(new[] { 1, 2, 3 }, state.Color);
        Assert.Single(state.Segments);
        Assert.Equal(new[] { 1, 2, 3 }, state.Segments[0].Colors[0]);

        // A parsed state is copied too: changing the node afterwards does not reach into the record.
        var node = JsonNode.Parse("""{"seg":[{"col":[[7,8,9]]}]}""")!.AsObject();
        var parsed = WledState.Parse(node, When);
        node["seg"]!.AsArray().Add(new JsonObject { ["col"] = new JsonArray(new JsonArray(1, 2, 3)) });

        Assert.Single(parsed!.Segments);
        Assert.Equal(new[] { 7, 8, 9 }, parsed.Segments[0].Colors[0]);
    }

    [Fact]
    public async Task A_flash_restores_every_saved_segment_field()
    {
        var transport = new FakeTransport
        {
            State = new WledState
            {
                On = true,
                Brightness = 80,
                Segments =
                [
                    new WledSegment { Id = 0, Colors = [[255, 160, 40]], Fx = 9, Sx = 128, Pal = 0 },
                    new WledSegment { Id = 1, Colors = [[10, 20, 30, 255]], Fx = 3, Sx = 64, Pal = 7 },
                ],
            },
        };
        var later = new List<Exception?>();
        // A slot key no other test uses: WledSink keeps flash slots per controller, shared across tests in parallel.
        var sink = new WledSink(transport, $"http://fake-{Guid.NewGuid():N}/json", new WledDevice("d1", "Desk", "192.168.1.50",
            [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.2)]), (_, e) => later.Add(e));

        await sink.SendAsync(new GameEvent("kill", "m1", 2, When, new Dictionary<string, string>()), default);

        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        Assert.Null(Assert.Single(later));
        Assert.Equal(1, transport.Reads);
        Assert.Equal(2, transport.Sent.Count);
        var restore = transport.Sent.Last();
        Assert.Equal((true, 80), ((bool)restore["on"]!, (int)restore["bri"]!));
        Assert.False(restore.AsObject().ContainsKey("ps"));
        Assert.Equal(
            """[{"id":0,"col":[[255,160,40]],"fx":9,"sx":128,"pal":0},{"id":1,"col":[[10,20,30,255]],"fx":3,"sx":64,"pal":7}]""",
            restore["seg"]!.ToJsonString());
    }

    [Fact]
    public async Task Sinks_of_the_same_controller_share_the_slot_so_back_to_back_flashes_read_once()
    {
        var transport = new FakeTransport { State = new WledState { On = true, Brightness = 80 } };
        var key = $"http://fake-{Guid.NewGuid():N}/json";
        WledSink Sink() => new(transport, key, new WledDevice("d1", "Desk", "wled.local",
            [new WledRule("r1", "kill", "flash", DurationSeconds: 0.2)]), (_, _) => { });

        await Sink().SendAsync(new GameEvent("kill", "m1", 2, When, new Dictionary<string, string>()), default);
        await Sink().SendAsync(new GameEvent("kill", "m1", 2, When, new Dictionary<string, string>()), default);
        await Task.Delay(400);

        Assert.Equal(1, transport.Reads);
        Assert.Equal(3, transport.Sent.Count); // two flashes and one restore
        Assert.Equal(80, (int)transport.Sent.Last()["bri"]!);
    }

    [Fact]
    public async Task The_sector_light_runs_over_the_transport_and_the_Match_end_sends_the_whole_state_back()
    {
        const string before = """{"on":true,"bri":80,"seg":[{"id":0,"start":0,"stop":30,"grp":2,"col":[[1,2,3]],"fx":9}]}""";
        var transport = new FakeTransport
        {
            RawState = JsonNode.Parse(before),
            Info = JsonNode.Parse("""{"leds":{"count":30,"maxseg":16}}"""),
        };
        var sink = new WledSink(transport, $"http://fake-{Guid.NewGuid():N}/json", new WledDevice("d1", "Desk", "wled.local", null,
            new SteadyLightSettings { Mode = "sectors", Sectors = [new SteadySector("s1", "health", 1, 10)] }));

        await sink.SendAsync(new GameEvent("match_started", "m1", 2, When, new Dictionary<string, string> { ["game"] = "redsec" }), default);
        Assert.Equal(3, transport.Sent[0]["seg"]!.AsArray().Count); // the old segment out, the sector and the gap in
        await sink.SendAsync(new GameEvent("match_ended", "m1", 2, When, new Dictionary<string, string>()), default);

        // Borders and grouping are not part of WledState and have to come back all the same.
        Assert.Single(transport.Sent, s => s.ToJsonString() == before);
    }

    [Theory]
    [InlineData("spectrum")]
    [InlineData("sectors")]
    public async Task A_Match_whose_controller_answers_without_a_state_changes_nothing(string mode)
    {
        var transport = new FakeTransport { RawState = new JsonArray(), Info = JsonNode.Parse("""{"leds":{"count":30}}""") };
        var sink = new WledSink(transport, $"http://fake-{Guid.NewGuid():N}/json", new WledDevice("d1", "Desk", "wled.local", null,
            new SteadyLightSettings { Mode = mode, Sectors = [new SteadySector("s1", "health", 1, 10)] }));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            sink.SendAsync(new GameEvent("match_started", "m1", 2, When, new Dictionary<string, string> { ["game"] = "redsec" }), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => WledSoundTests.Show(sink, 2, "full"));

        Assert.Empty(transport.Sent);
    }

    /// <summary>An in-memory WLED: records the requests and answers with a fixed JSON object.</summary>
    sealed class Recorder : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Response { get; init; } = """{"success":true}""";
        public TimeSpan? Delay { get; init; }
        public List<HttpRequestMessage> Requests { get; } = [];
        public long? LastPostLength { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Content is { } content && request.Method == HttpMethod.Post) LastPostLength = content.Headers.ContentLength;
            if (Delay is { } delay) await Task.Delay(delay, cancellationToken); // the caller's token must reach here
            return new HttpResponseMessage(Status) { Content = new StringContent(Response, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>A transport without HTTP: records what the sink sends and answers with a fixed state.</summary>
    sealed class FakeTransport : IWledTransport
    {
        public WledState? State { get; init; }
        public List<JsonObject> Sent { get; } = [];
        public int Reads { get; private set; }

        public Task SendAsync(JsonObject state, CancellationToken cancellationToken)
        {
            lock (Sent) Sent.Add(state);
            return Task.CompletedTask;
        }

        public Task<WledState?> ReadStateAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(State);
        }

        public JsonNode? RawState { get; init; }
        public JsonNode? Info { get; init; }

        public Task<JsonNode?> ReadRawStateAsync(CancellationToken cancellationToken) => Task.FromResult(RawState?.DeepClone());

        public Task<JsonNode?> ReadInfoAsync(CancellationToken cancellationToken) => Task.FromResult(Info?.DeepClone());
    }
}