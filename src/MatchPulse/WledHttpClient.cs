using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace MatchPulse;

/// <summary>
/// The WLED JSON API over HTTP: states go to <c>/json/state</c>, and state, info, effects, palettes and presets
/// are read from <c>/json</c>, <c>/json/state</c>, <c>/json/info</c>, <c>/json/effects</c>, <c>/json/palettes</c>
/// and <c>/presets.json</c> (which sits at the root, like on the controller's file system).
/// </summary>
public sealed class WledHttpClient(HttpClient http, string host) : IWledTransport
{
    /// <summary>"192.168.1.50", "http://192.168.1.50/" or "wled.local" all become "http://host/json".</summary>
    internal static string BaseUrl(string host)
    {
        var h = host.Trim();
        if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h[7..];
        else if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];
        return $"http://{h.Split('/')[0]}/json";
    }

    /// <summary>The same address without the <c>/json</c> path, for the endpoints below it.</summary>
    internal static string RootUrl(string host) => BaseUrl(host)[..^"/json".Length];

    string Url => BaseUrl(host);

    public Task SendAsync(JsonObject state, CancellationToken cancellationToken) =>
        PostAsync($"{Url}/state", state, cancellationToken);

    public async Task<WledState?> ReadStateAsync(CancellationToken cancellationToken) =>
        WledState.Parse(await ReadRawStateAsync(cancellationToken), DateTimeOffset.UtcNow);

    public Task<JsonNode?> ReadRawStateAsync(CancellationToken cancellationToken) => ReadAsync($"{Url}/state", cancellationToken);

    /// <summary>Reads <c>/json</c>, the controller's whole status object.</summary>
    public Task<JsonNode?> ReadRootAsync(CancellationToken cancellationToken) => ReadAsync(Url, cancellationToken);

    /// <summary>Reads <c>/json/info</c>, the controller's name, version and hardware.</summary>
    public Task<JsonNode?> ReadInfoAsync(CancellationToken cancellationToken) => ReadAsync($"{Url}/info", cancellationToken);

    /// <summary>Reads <c>/json/effects</c>, a JSON array of the installed effects.</summary>
    public Task<JsonNode?> ReadEffectsAsync(CancellationToken cancellationToken) => ReadAsync($"{Url}/effects", cancellationToken);

    /// <summary>Reads <c>/json/palettes</c>, a JSON array of the installed palettes.</summary>
    public Task<JsonNode?> ReadPalettesAsync(CancellationToken cancellationToken) => ReadAsync($"{Url}/palettes", cancellationToken);

    /// <summary>Reads <c>/presets.json</c> at the controller's root, a JSON object keyed by preset number with each preset's name in <c>"n"</c>.</summary>
    public Task<JsonNode?> ReadPresetsAsync(CancellationToken cancellationToken) => ReadAsync($"{RootUrl(host)}/presets.json", cancellationToken);

    async Task<JsonNode?> ReadAsync(string url, CancellationToken cancellationToken)
    {
        // Throws on an error status or malformed JSON, and gives null only for a JSON "null" answer.
        return await http.GetFromJsonAsync<JsonNode?>(url, cancellationToken);
    }

    async Task PostAsync(string url, JsonObject state, CancellationToken cancellationToken)
    {
        // With a fixed length: WLED's web server (ESP8266/ESP32) answers 400 to a chunked request body.
        using var body = new StringContent(state.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(url, body, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"WLED answered {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
    }
}