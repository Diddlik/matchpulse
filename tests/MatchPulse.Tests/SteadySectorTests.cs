namespace MatchPulse.Tests;

// The pure logic of the steady light's sectors mode: the colour of one sector and the takeover of the areas a
// running flash holds.
public sealed class SteadySectorTests
{
    static PlayerState State(int? plates = null, string? health = null, bool dead = false) => new("m1", plates, health, dead);

    static readonly SteadySector Health = new("health", "health");
    static readonly SteadySector Plate1 = new("plate1", "plate1");
    static readonly SteadySector Plate2 = new("plate2", "plate2");

    static SteadyLightSettings Sectors() => new() { Mode = "sectors" };

    [Theory]
    [InlineData("full", "#22C55E")]
    [InlineData("middle", "#EAB308")]
    [InlineData("critical", "#FF3030")]
    public void The_health_sector_takes_the_colour_of_its_level(string level, string colour)
    {
        var steady = Sectors();

        Assert.Equal((colour, 255), steady.ShowSector(Health, State(0, level))!.Value);
    }

    [Fact]
    public void The_health_sector_is_dark_while_no_health_is_known()
    {
        Assert.Null(Sectors().ShowSector(Health, State(1, null)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Plate_one_lights_from_one_plate_on(int plates)
    {
        var steady = Sectors();
        (string Color, int Brightness)? expected = plates >= 1 ? (steady.PlateColor, 255) : null;

        Assert.Equal(expected, steady.ShowSector(Plate1, State(plates, "full")));
        Assert.Equal(expected, steady.ShowSector(Plate1, State(plates, null))); // the health makes no difference
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Plate_two_lights_from_two_plates_on(int plates)
    {
        var steady = Sectors();

        Assert.Equal(plates >= 2 ? (steady.PlateColor, 255) : null, steady.ShowSector(Plate2, State(plates, "middle")));
    }

    [Fact]
    public void Unknown_plates_leave_the_plate_sectors_dark()
    {
        var steady = Sectors();

        Assert.Null(steady.ShowSector(Plate1, State(null, "full")));
        Assert.Null(steady.ShowSector(Plate2, State(null, null)));
    }

    [Fact]
    public void Death_colours_every_sector_with_the_dead_colour_and_its_brightness()
    {
        var steady = Sectors() with { DeadBrightness = 30 };
        var dead = State(2, "critical", dead: true);

        Assert.Equal(("#FFFFFF", 30), steady.ShowSector(Health, dead));
        Assert.Equal(("#FFFFFF", 30), steady.ShowSector(Plate1, dead));
        Assert.Equal(("#FFFFFF", 30), steady.ShowSector(Plate2, dead));
    }

    [Fact]
    public void An_unknown_role_stays_dark()
    {
        Assert.Null(Sectors().ShowSector(new SteadySector("x", "rain"), State(2, "full")));
    }

    [Fact]
    public void The_show_of_the_settings_stays_null_in_the_sectors_mode()
    {
        Assert.Null(Sectors().Show(State(2, "full"))); // each sector shows its own colour
    }

    [Fact]
    public void A_new_event_takes_its_areas_over_from_the_older_one()
    {
        var claims = new AreaClaims();
        claims.Claim("a", ["1", "2", "3"]);
        claims.Claim("b", ["2"]);

        Assert.Equal(["1", "3"], claims.Expired("a").Order()); // b holds area 2 now
        Assert.Equal(["2"], claims.Expired("b").Order());
        Assert.Empty(claims.Expired("a")); // it is over
    }

    [Fact]
    public void An_event_that_ends_without_being_replaced_keeps_all_its_areas()
    {
        var claims = new AreaClaims();
        claims.Claim("a", ["1", "2"]);

        Assert.Equal(["1", "2"], claims.Expired("a").Order());
        Assert.False(claims.Holds("1"));
    }

    [Fact]
    public void Release_lets_one_area_go_while_the_event_keeps_the_rest()
    {
        var claims = new AreaClaims();
        claims.Claim("a", ["1", "2"]);
        claims.Claim("b", ["3"]);

        claims.Release("a", "1"); // a newer preview took this segment over for good
        claims.Release("a", "9"); // an area it does not hold changes nothing
        claims.Release("c", "3"); // an event that never claimed changes nothing

        Assert.False(claims.Holds("1"));
        Assert.True(claims.Holds("2"));
        Assert.Equal(["2"], claims.Expired("a").Order());
        Assert.Equal(["3"], claims.Expired("b").Order());
    }

    [Fact]
    public void Holds_answers_for_every_running_event_and_Clear_lets_go()
    {
        var claims = new AreaClaims();
        claims.Claim("a", ["1"]);
        claims.Claim("b", ["2"]);
        Assert.True(claims.Holds("1") && claims.Holds("2"));
        Assert.False(claims.Holds("3"));

        claims.Clear();
        Assert.False(claims.Holds("1"));
        Assert.Empty(claims.Expired("a"));
        Assert.Empty(claims.Expired("b"));
    }
}
