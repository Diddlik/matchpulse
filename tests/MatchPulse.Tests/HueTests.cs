using System.Net;
using System.Text.Json.Nodes;

namespace MatchPulse.Tests;

// The Hue plugin against an in-memory bridge.
public sealed class HueTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 4, 20, 0, 0, TimeSpan.FromHours(1));
    static GameEvent Event(string type) => new(type, "m1", 2, Start, new Dictionary<string, string>());

    static HueBridge Bridge(params HueRule[] rules) => new("b1", "Bridge", "192.168.1.60", "key", rules);

    [Fact]
    public async Task Flash_colours_the_room_and_restores_each_light_afterwards()
    {
        var bridge = new FakeBridge();
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), Bridge(new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.2)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);

        Assert.Null(Assert.Single(later));
        var (path, flash) = bridge.Put[0];
        Assert.Equal("groups/1/action", path);
        Assert.Equal((true, 254, "lselect"), ((bool)flash["on"]!, (int)flash["bri"]!, (string)flash["alert"]!));
        Assert.True((double)flash["xy"]![0]! > 0.6); // red
        Assert.Equal(
            ["lights/1/state " + """{"transitiontime":0,"alert":"none","on":true,"bri":120,"ct":366}""",
             "lights/2/state " + """{"transitiontime":0,"alert":"none","on":false,"bri":254,"xy":[0.3,0.3]}"""],
            bridge.Put.Skip(1).Select(p => $"{p.Path} {p.Body.ToJsonString()}").Order());
    }

    [Fact]
    public async Task A_flash_from_a_new_sink_during_a_flash_still_restores_the_lights_from_before()
    {
        // Sinks are rebuilt on every settings change, and the ▶ button makes its own.
        var bridge = new FakeBridge();
        var later = new List<Exception?>();
        HueSink Sink() => new(new HttpClient(bridge), Bridge(new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await Sink().SendAsync(Event("kill"), default);
        await Sink().SendAsync(Event("kill"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(400);

        Assert.Single(later);
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
    }

    [Fact]
    public async Task Scene_and_off_and_events_without_a_rule()
    {
        var bridge = new FakeBridge();
        var sink = new HueSink(new HttpClient(bridge), Bridge(new HueRule("r1", "match_ended", "scene", Scene: "abc"), new HueRule("r2", "death", "off", "2")));

        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("match_ended"), default);
        await sink.SendAsync(Event("death"), default);

        Assert.Equal(["groups/0/action {\"scene\":\"abc\"}", "groups/2/action {\"on\":false}"], bridge.Put.Select(p => $"{p.Path} {p.Body.ToJsonString()}"));
    }

    [Fact]
    public async Task Pairing_without_the_link_button_says_to_press_it()
    {
        var e = await Assert.ThrowsAsync<HueException>(() => HueSink.PairAsync(new HttpClient(new FakeBridge()), "192.168.1.60", default));
        Assert.Equal(101, e.Type);

        Assert.Equal("new-key", await HueSink.PairAsync(new HttpClient(new FakeBridge { LinkPressed = true }), "http://192.168.1.60/", default));
    }

    [Fact]
    public async Task Test_lists_rooms_and_their_scenes()
    {
        var (name, rooms, scenes) = await HueSink.TestAsync(new HttpClient(new FakeBridge()), Bridge(), default);

        Assert.Equal("Hue 1.70", name);
        Assert.Equal(["0", "1", "2"], rooms.Select(r => (string)r!["id"]!));
        Assert.Equal("Desk · Bright", (string)Assert.Single(scenes)!["name"]!);
    }

    [Fact]
    public void The_window_never_sees_the_app_key_and_a_new_address_drops_it()
    {
        var current = new HueSettings(true, [Bridge()]);
        JsonObject From(string host) => JsonNode.Parse($$"""{"id":"hue","enabled":true,"devices":[{"id":"b1","name":" Bridge ","host":" {{host}} ","paired":true,"rules":[{"id":"r1","event":"kill","action":"flash","group":"1","color":"#ff0000","effect":"blink","durationSeconds":1.5,"scene":""}]}]}""")!.AsObject();

        var same = Assert.Single(UiHub.HueFrom(From("192.168.1.60"), current).Bridges);
        Assert.Equal(("Bridge", "key"), (same.Name, same.AppKey));
        Assert.Equal(new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 1.5, ""), Assert.Single(same.Rules));
        Assert.Equal("", Assert.Single(UiHub.HueFrom(From("192.168.1.61"), current).Bridges).AppKey);
    }

    /// <summary>A bridge with room 1 (lights 1 and 2) and room 2; PUTs are recorded.</summary>
    sealed class FakeBridge : HttpMessageHandler
    {
        public bool LinkPressed { get; init; }
        public List<(string Path, JsonNode Body)> Put { get; } = [];
        bool _flashing; // light 1 shows the flash until it is restored

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Assert.StartsWith("http://192.168.1.60/api", url);
            if (request.Method == HttpMethod.Post)
                return Json(LinkPressed ? """[{"success":{"username":"new-key"}}]""" : """[{"error":{"type":101,"address":"","description":"link button not pressed"}}]""");
            if (request.Method == HttpMethod.Put)
            {
                Assert.NotNull(request.Content!.Headers.ContentLength);
                var body = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!;
                var path = url["http://192.168.1.60/api/key/".Length..];
                lock (Put) Put.Add((path, body));
                if (path == "groups/1/action" && body["alert"] is not null) _flashing = true;
                if (path == "lights/1/state") _flashing = false;
                return Json("""[{"success":{}}]""");
            }
            return Json(url[url.IndexOf("/api", StringComparison.Ordinal)..] switch
            {
                "/api/config" => """{"name":"Hue","apiversion":"1.70"}""",
                "/api/key/groups/1" => """{"name":"Desk","lights":["1","2"],"type":"Room"}""",
                "/api/key/groups" => """{"1":{"name":"Desk","type":"Room"},"2":{"name":"Living","type":"Room"},"3":{"name":"Entertainment","type":"Entertainment"}}""",
                "/api/key/scenes" => """{"abc":{"name":"Bright","group":"1"},"x":{"name":"Old","type":"LightScene"}}""",
                "/api/key/lights" => """{"1":{"state":{"on":true,"bri":""" + (_flashing ? 254 : 120) + ""","ct":366,"xy":[0.4,0.4],"colormode":"ct"}},"2":{"state":{"on":false,"bri":254,"xy":[0.3,0.3],"colormode":"xy"}},"3":{"state":{"on":true,"bri":1}}}""",
                var other => throw new InvalidOperationException(other),
            });
        }

        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
