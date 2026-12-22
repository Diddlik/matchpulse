using System.Drawing;

namespace MatchPulse.Tests;

// The main window's opening size: the wanted 1640x1020 client size, clamped to the working area.
public sealed class MainWindowSizeTests
{
    // Border on both sides plus the title bar, as the outer Size adds to the ClientSize.
    static readonly Size Chrome = new(16, 39);

    [Fact]
    public void Enough_room_keeps_the_wanted_size()
    {
        Assert.Equal(new Size(1640, 1020), MainWindow.FitClientSize(new Size(1640, 1020), Chrome, new Size(2560, 1440)));
    }

    [Fact]
    public void Exactly_enough_room_keeps_the_wanted_size()
    {
        Assert.Equal(new Size(1640, 1020), MainWindow.FitClientSize(new Size(1640, 1020), Chrome, new Size(1640 + 16, 1020 + 39)));
    }

    [Fact]
    public void Too_little_height_clamps_only_the_height()
    {
        Assert.Equal(new Size(1640, 1040 - 39), MainWindow.FitClientSize(new Size(1640, 1020), Chrome, new Size(1920, 1040)));
    }

    [Fact]
    public void Too_little_width_clamps_only_the_width()
    {
        Assert.Equal(new Size(1280 - 16, 1020), MainWindow.FitClientSize(new Size(1640, 1020), Chrome, new Size(1280, 1200)));
    }

    [Fact]
    public void A_frame_larger_than_the_working_area_yields_zero_not_negative()
    {
        Assert.Equal(new Size(0, 0), MainWindow.FitClientSize(new Size(1640, 1020), Chrome, new Size(8, 20)));
    }
}
