namespace MatchPulse.Tests;

public class CameraFrameSourceTests
{
    [Fact]
    public void DirectShow_devices_are_enumerated_without_opening_one()
    {
        var index = CameraFrameSource.FindIndex(); // null without OBS installed

        Assert.True(index is null or >= 0);
    }

    [Theory]
    [InlineData(640, 480, false)]   // DirectShow's default: 4:3 and too small for the HUD
    [InlineData(1024, 576, false)]
    [InlineData(1920, 1440, false)]
    [InlineData(1280, 720, true)]
    [InlineData(1920, 1080, true)]
    [InlineData(2560, 1440, true)]
    public void Only_16_9_pictures_of_1280x720_or_more_are_usable(int width, int height, bool usable)
    {
        Assert.Equal(usable, CameraFrameSource.Usable(new OpenCvSharp.Size(width, height)));
    }
}
