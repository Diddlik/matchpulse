namespace MatchPulse.Tests;

public class CaptureProtectionLogTests
{
    [Fact]
    public void Logs_changes_and_first_observation_per_window_with_match_context()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var log = new FileLog(path);
            var lines = new List<string>();
            log.Written += (_, _, message) => lines.Add(message);
            var monitor = new CaptureProtectionLog(log.CreateLogger("test"));
            const string off = "off (0x00)", on = "excluded from capture (0x11)", unknown = "unknown (Win32 error 5)";
            var ended = new GameEvent("match_ended", "round", 5, DateTimeOffset.UtcNow, new Dictionary<string, string>());
            monitor.Observe(1, off, true, true, true, null);
            monitor.Observe(1, off, false, true, false, ended);
            monitor.Observe(1, on, true, true, false, ended);
            monitor.Observe(1, unknown, true, true, false, ended);
            monitor.Observe(1, off, true, true, false, ended);
            monitor.Observe(2, off, true, true, false, ended);

            Assert.Equal(5, lines.Count);
            Assert.Contains($"first observation -> {off}", lines[0]);
            Assert.Contains($"{off} -> {on}", lines[1]);
            Assert.Contains("match detected False, last game event match_ended", lines[1]);
            Assert.Contains($"{on} -> {unknown}", lines[2]);
            Assert.Contains($"{unknown} -> {off}", lines[3]);
            Assert.Contains($"first observation -> {off}", lines[4]);
        }
        finally { File.Delete(path); }
    }
}
