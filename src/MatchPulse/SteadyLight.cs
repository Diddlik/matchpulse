namespace MatchPulse;

/// <summary>
/// The steady light of a WLED controller or a Hue Bridge during a REDSEC Match: one colour for the Player's own status, shown from
/// the start of the Match until its end, while the rules' flashes still run on top of it. <c>off</c> (the default, and
/// what a config of before has) shows nothing; <c>spectrum</c> takes the colour of the health level and the armour
/// plates, <c>health</c> only of the health level.
/// </summary>
public sealed record SteadyLightSettings
{
    public static readonly string[] Modes = ["off", "spectrum", "health"];

    /// <summary>The health levels, in the order <see cref="Spectrum"/> and <see cref="Health"/> list their colours.</summary>
    public static readonly string[] HealthLevels = ["full", "middle", "critical"];

    /// <summary>What a device or bridge without these settings has: no steady light.</summary>
    public static readonly SteadyLightSettings Default = new();

    public string Mode { get; init; } = "off";

    /// <summary>Nine colours, one per health level and plate count: full with no plate, full with one, full with two,
    /// then middle and critical. The fewer the plates, the warmer and darker the colour.</summary>
    public IReadOnlyList<string> Spectrum { get; init; } =
        ["#0F5C24", "#178A36", "#22C55E", "#7A5C00", "#B38F00", "#EAB308", "#7A1010", "#B81C1C", "#FF3030"];

    /// <summary>Three colours, one per health level, whatever the plates are: full, middle, critical.</summary>
    public IReadOnlyList<string> Health { get; init; } = ["#22C55E", "#EAB308", "#FF3030"];

    public string DeadColor { get; init; } = "#FFFFFF";

    /// <summary>Brightness of <see cref="DeadColor"/> (1-255), dimmer than the rest so the end reads at a glance.</summary>
    public int DeadBrightness { get; init; } = 40;

    /// <summary>The colour and brightness for <paramref name="state"/>, or null when nothing should be shown: with
    /// <see cref="Mode"/> off, and while no health level is known, so the lights keep the colour of the last one.
    /// Unknown plates count as none.</summary>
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
}
