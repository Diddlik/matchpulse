using System.Text.Json.Nodes;

namespace MatchPulse;

/// <summary>
/// One segment of a WLED state with the values a flash has to restore: id, colours and effect.
/// Colours keep every channel, including white on RGBW strips. A colour entry whose channels are not all numbers
/// counts as missing colour data and stays in <see cref="Colors"/> as null, so the remaining colours keep their
/// slots (slot 0 is the primary colour) and a restore never moves a colour into another slot or sends made-up zeros.
/// The record is immutable: the colour lists are copied on assignment, so later changes to a caller's lists are not visible.
/// </summary>
public sealed record WledSegment
{
    IReadOnlyList<IReadOnlyList<int>?> _colors = [];

    public int? Id { get; init; }
    public IReadOnlyList<IReadOnlyList<int>?> Colors
    {
        get => _colors;
        init => _colors = [.. (value ?? []).Select(CopyColor)];
    }
    public int? Fx { get; init; }
    public int? Sx { get; init; }
    public int? Pal { get; init; }

    // Copied into an array, so a caller who keeps a mutable list cannot change the record afterwards.
    static IReadOnlyList<int>? CopyColor(IReadOnlyList<int>? color) => color is null ? null : [.. color];
}

/// <summary>
/// A snapshot of a WLED state, read tolerantly: a field that is missing, null or of the wrong type stays null
/// (or an empty list) instead of throwing, so controller answers of any shape can be parsed. <see cref="Color"/> and
/// <see cref="Effect"/> come from the main segment, or the first segment when there is no main one.
/// The record is immutable: the colour and segment lists are copied on assignment, so later changes to a caller's
/// lists are not visible.
/// </summary>
public sealed record WledState
{
    IReadOnlyList<int>? _color;
    IReadOnlyList<WledSegment> _segments = [];

    public bool? On { get; init; }
    public int? Brightness { get; init; }
    public int? Preset { get; init; }
    public IReadOnlyList<int>? Color
    {
        get => _color;
        init => _color = value is null ? null : [.. value];
    }
    public int? Effect { get; init; }
    public IReadOnlyList<WledSegment> Segments
    {
        get => _segments;
        init => _segments = [.. value ?? []];
    }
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
            Color = main?.Colors.FirstOrDefault(), // the primary colour is slot 0; an invalid one stays null instead of taking a later slot
            Effect = main?.Fx,
            Segments = segments,
            UpdatedAt = updatedAt,
        };
    }

    static bool? ReadBool(JsonObject o, string key) =>
        o[key] is JsonValue jv && jv.TryGetValue(out bool b) ? b : null;

    static int? ReadInt(JsonObject o, string key) =>
        o[key] is JsonValue jv && jv.TryGetValue(out int i) ? i : null;

    // A colour entry that is not an array, or whose channels are not all numbers, counts as missing colour data
    // and stays in the list as null, so valid colours keep their slots and a restore never sends zeros made up
    // from invalid values or a colour in the wrong slot.
    static IReadOnlyList<IReadOnlyList<int>?> ReadColors(JsonNode? col)
    {
        if (col is not JsonArray array) return [];
        var colors = new List<IReadOnlyList<int>?>(array.Count);
        foreach (var v in array) colors.Add(ReadColor(v));
        return colors;
    }

    static IReadOnlyList<int>? ReadColor(JsonNode? color)
    {
        if (color is not JsonArray array) return null;
        var channels = new List<int>(array.Count);
        foreach (var v in array)
        {
            if (v is not JsonValue jv || !jv.TryGetValue(out int channel)) return null;
            channels.Add(channel);
        }
        return channels;
    }
}