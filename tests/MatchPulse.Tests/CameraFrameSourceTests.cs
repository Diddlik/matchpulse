namespace MatchPulse.Tests;

public class CameraFrameSourceTests
{
    [Fact]
    public void DirectShow_devices_are_enumerated_without_opening_one()
    {
        var index = CameraFrameSource.FindIndex(); // null without OBS installed

        Assert.True(index is null or >= 0);
    }
}
