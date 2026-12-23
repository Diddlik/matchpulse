using System.Text.Json.Nodes;

namespace MatchPulse;

/// <summary>
/// One segment of a WLED state with the values a flash has to restore: id, colours and effect.
/// Colours keep every channel, including white on RGBW strips.
/// </summary>
public sealed record WledSegment
{
    public int? Id { get; init; }
    public IReadOnlyList<IReadOnlyList<int>> Colors { get; init; } = [];
    public int? Fx { get; init; }
    public int? Sx { get; init; }
    public int? Pal { get; init; }
}

/// <summary>
/// A snapshot of a WLED state, read tolerantly: a field that is missing, null or of the wrong type stays null
/// (or an empty list) instead of throwing, so controller answers of any shape can be parsed. <see cref="Color"/> and
/// <see cref="Effect"/> come from the main segment, or the first segment when there is no main one.
/// </summary>
public sealed record WledState
{
    public bool? On { get; init; }
    public int? Brightness { get; init; }
    public int? Preset { get; init; }
    public IReadOnlyList<int>? Color { get; init; }
    public int? Effect { get; init; }
    public IReadOnlyList<WledSegment> Segments { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Parses a <c>/json/state</c> answer: the object under "state" when there is one, otherwise the node itself.
    /// Never throws on missing, null or wrongly typed fields; a null node gives null.</summary>
    public static WledState? Parse(JsonNode? node, DateTimeOffset updatedAt)
    {
        if (node is not JsonObject root) return null;
        var state = root["state"] is JsonObject wrapped ? wrapped : root;

        var segments = new List<WledSegment>();
        if (state["seg"] is JsonArray segs)
            foreach (var s in segs)
                segments.Add(s is JsonObject o
                    ? new WledSegment { Id = ReadInt(o, "id"), Colors = ReadColors(o["col"]), Fx = ReadInt(o, "fx"), Sx = ReadInt(o, "sx"), Pal = ReadInt(o, "pal") }
                    : new WledSegment());

        var main = ReadInt(state, "mainseg") is { } mainId
            ? segments.FirstOrDefault(s => s.Id == mainId) ?? segments.FirstOrDefault()
            : segments.FirstOrDefault();

        return new WledState
        {
            On = ReadBool(state, "on"),
            Brightness = ReadInt(state, "bri"),
            Preset = ReadInt(state, "ps"),
            Color = main is { Colors.Count: > 0 } ? main.Colors[0] : null,
            Effect = main?.Fx,
            Segments = segments,
            UpdatedAt = updatedAt,
        };
    }

    static bool? ReadBool(JsonObject o, string key) =>
        o[key] is JsonValue jv && jv.TryGetValue(out bool b) ? b : null;

    static int? ReadInt(JsonObject o, string key) =>
        o[key] is JsonValue jv && jv.TryGetValue(out int i) ? i : null;

    static IReadOnlyList<IReadOnlyList<int>> ReadColors(JsonNode? col) =>
        col is not JsonArray array ? [] : [.. array.Select(ReadColor)];

    static IReadOnlyList<int> ReadColor(JsonNode? color) =>
        color is not JsonArray array ? [] : [.. array.Select(v => v is JsonValue { } jv && jv.TryGetValue(out int i) ? i : 0)];
}