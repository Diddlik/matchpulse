namespace MatchPulse;

/// <summary>
/// The steady light of a WLED controller or a Hue Bridge during a REDSEC Match: one colour for the Player's own status, shown from
/// the start of the Match until its end, while the rules' flashes still run on top of it. <c>off</c> (the default, and
/// what a config of before has) shows nothing; <c>spectrum</c> takes the colour of the health level and the armour
/// plates, <c>health</c> only of the health level and <c>sectors</c> shows the health, the first plate and the second
/// plate on separate sectors (<see cref="Sectors"/>), each with its own range of LEDs or its own lamps.
/// </summary>
public sealed record SteadyLightSettings
{
    public static readonly string[] Modes = ["off", "spectrum", "health", "sectors"];

    /// <summary>How long a status update stays on the lights: for the whole REDSEC Match or briefly on each change.</summary>
    public static readonly string[] Behaviors = ["continuous", "brief"];

    /// <summary>Flash effects available when <see cref="FlashOnChange"/> is enabled.</summary>
    public static readonly string[] WledFlashEffects = ["blink", "strobe"];
    public static readonly string[] HueFlashEffects = ["blink"];

    /// <summary>The health levels, in the order <see cref="Spectrum"/> and <see cref="Health"/> list their colours.</summary>
    public static readonly string[] HealthLevels = ["full", "middle", "critical"];

    /// <summary>What a device or bridge without these settings has: no steady light.</summary>
    public static readonly SteadyLightSettings Default = new();

    public string Mode { get; init; } = "off";

    /// <summary><c>continuous</c> (default): stays lit for the whole REDSEC Match. <c>brief</c>: shows each state
    /// change for <see cref="DisplaySeconds"/> and restores the previous lights afterwards.</summary>
    public string Behavior { get; init; } = "continuous";

    /// <summary>Duration in seconds (0.5–30) used when <see cref="Behavior"/> is <c>brief</c>.</summary>
    public double DisplaySeconds { get; init; } = 3.0;

    /// <summary>When true, flashes briefly (<see cref="FlashEffect"/> for <see cref="FlashSeconds"/>) whenever the
    /// status colour changes before settling to solid.</summary>
    public bool FlashOnChange { get; init; } = false;

    /// <summary>Effect used for <see cref="FlashOnChange"/> (<c>blink</c> or <c>strobe</c> on WLED; <c>blink</c> on Hue).</summary>
    public string FlashEffect { get; init; } = "blink";

    /// <summary>Duration in seconds (0.1–10) of the brief flash when <see cref="FlashOnChange"/> is enabled.</summary>
    public double FlashSeconds { get; init; } = 1.0;

    /// <summary>Nine colours, one per health level and plate count: full with no plate, full with one, full with two,
    /// then middle and critical. The fewer the plates, the warmer and darker the colour.</summary>
    public IReadOnlyList<string> Spectrum { get; init; } =
        ["#0F5C24", "#178A36", "#22C55E", "#7A5C00", "#B38F00", "#EAB308", "#7A1010", "#B81C1C", "#FF3030"];

    /// <summary>Three colours, one per health level, whatever the plates are: full, middle, critical.</summary>
    public IReadOnlyList<string> Health { get; init; } = ["#22C55E", "#EAB308", "#FF3030"];

    /// <summary>The colour the plate sectors show when their plate is worn: purple unless set.</summary>
    public string PlateColor { get; init; } = "#A020F0";

    /// <summary>The sectors of the <c>sectors</c> mode, empty in the other modes and in a config of before.</summary>
    public IReadOnlyList<SteadySector> Sectors { get; init; } = [];

    public string DeadColor { get; init; } = "#FFFFFF";

    /// <summary>Brightness of <see cref="DeadColor"/> (1-255), dimmer than the rest so the end reads at a glance.</summary>
    public int DeadBrightness { get; init; } = 40;

    /// <summary>The colour and brightness for <paramref name="state"/>, or null when nothing should be shown: with
    /// <see cref="Mode"/> off and with <c>sectors</c> (each sector shows its own colour, see <see cref="ShowSector"/>),
    /// and while no health level is known, so the lights keep the colour of the last one. Unknown plates count as none.</summary>
    internal (string Color, int Brightness)? Show(PlayerState state)
    {
        if (Mode is not ("spectrum" or "health")) return null;
        if (state.Dead) return (DeadColor, DeadBrightness);
        if (state.Health is not { } level) return null;
        var index = Array.IndexOf(HealthLevels, level);
        var plates = state.Plates ?? 0;
        return Mode switch
        {
            "health" when index >= 0 && index < Health.Count => (Health[index], 255),
            "spectrum" when index >= 0 && plates is >= 0 and <= 2 && plates + index * 3 < Spectrum.Count => (Spectrum[plates + index * 3], 255),
            _ => null,
        };
    }

    /// <summary>The roles a sector can show, in the order the settings list them.</summary>
    public static readonly string[] SectorRoles = ["health", "plate1", "plate2"];

    /// <summary>What one sector of the <c>sectors</c> mode shows: the colour, or null when the sector is dark because
    /// its part of the status is unknown or not reached. Death colours every sector with the dead colour and its
    /// brightness; a health sector takes the health colour of its level; the plate sectors take <see cref="PlateColor"/>
    /// from one plate (<c>plate1</c>) and from two (<c>plate2</c>) on. For WLED, <see cref="From"/> and <see cref="To"/>
    /// are the LED range (1-based, inclusive); for Hue, <see cref="Lights"/> are the lamp ids.</summary>
    internal (string Color, int Brightness)? ShowSector(SteadySector sector, PlayerState state)
    {
        if (state.Dead) return (DeadColor, DeadBrightness);
        if (sector.Role == "health" && state.Health is { } level)
        {
            var index = Array.IndexOf(HealthLevels, level);
            return index >= 0 && index < Health.Count ? (Health[index], 255) : null;
        }
        if (sector.Role == "plate1") return (state.Plates ?? 0) >= 1 ? (PlateColor, 255) : null;
        if (sector.Role == "plate2") return (state.Plates ?? 0) >= 2 ? (PlateColor, 255) : null;
        return null;
    }
}

/// <summary>One sector of the steady light's <c>sectors</c> mode: <paramref name="Role"/> is what it shows
/// (<c>health</c>, <c>plate1</c> or <c>plate2</c>), <paramref name="From"/> and <paramref name="To"/> its range of LEDs
/// on a WLED controller (1-based, both inclusive) and <paramref name="Lights"/> the ids of its lamps on a Hue Bridge.</summary>
public sealed record SteadySector(string Id, string Role, int From = 0, int To = 0, IReadOnlyList<string>? Lights = null)
{
    public IReadOnlyList<string> Lights { get; init; } = Lights ?? [];
}

/// <summary>
/// Which areas (LED segments or lamps) each running flash holds, for the steady light's sector mode: a new event takes
/// its areas over from the events before it, and when an event ends only the areas that still belong to it come back —
/// an area a newer event took over is left to that one. Pure state, kept under the controller's or bridge's gate.
/// </summary>
internal sealed class AreaClaims
{
    readonly Dictionary<string, HashSet<string>> _held = new(StringComparer.Ordinal);

    /// <summary>A new event takes its areas over from every older event that held them.</summary>
    public void Claim(string owner, IEnumerable<string> areas)
    {
        foreach (var older in _held.Values)
            foreach (var area in areas) older.Remove(area);
        _held[owner] = areas.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>When an event ends: the areas that still belong to it, empty when a newer event took them over.</summary>
    public HashSet<string> Expired(string owner) => _held.Remove(owner, out var areas) ? areas : [];

    /// <summary>One area leaves an event without ending it — a newer event took this area over for good — while the
    /// areas the event still holds stay its own.</summary>
    public void Release(string owner, string area)
    {
        if (_held.TryGetValue(owner, out var areas)) areas.Remove(area);
    }

    /// <summary>Whether this event is held here and did not end yet, even when newer ones took all its areas.</summary>
    public bool Has(string owner) => _held.ContainsKey(owner);

    /// <summary>Whether any running event holds this area.</summary>
    public bool Holds(string area) => _held.Values.Any(areas => areas.Contains(area));

    /// <summary>Whether a running event holds any area at all.</summary>
    public bool Any => _held.Values.Any(areas => areas.Count > 0);

    /// <summary>Every event lets go: what is running restores nothing more.</summary>
    public void Clear() => _held.Clear();
}
