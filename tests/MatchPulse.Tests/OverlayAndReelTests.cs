using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace MatchPulse.Tests;

public sealed class OverlayAndReelTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 24, 20, 0, 0, TimeSpan.FromHours(1));

    static HighlightReel.Replay At(string path, double seconds) => new(path, Start.AddSeconds(seconds));

    [Fact]
    public void A_program_next_to_MatchPulse_is_found()
    {
        var exe = "mp-test-" + Guid.NewGuid().ToString("N") + ".exe";
        var path = Path.Combine(AppContext.BaseDirectory, exe);
        File.WriteAllText(path, "");
        try
        {
            Assert.Equal(Path.GetFullPath(path), Path.GetFullPath(HighlightReel.FindOnPath(exe)!));
        }
        finally
        {
            File.Delete(path);
        }
    }

    const long MB = 1024L * 1024, GB = 1024 * MB;

    [Theory]
    // MaxCapacity set for the drive
    [InlineData(2 * GB, 1024, null, HighlightReel.RecycleBinFit.TooBig)]
    [InlineData(GB, 1024, null, HighlightReel.RecycleBinFit.Fits)]
    // No settings for the drive: Windows' default, 10 % of the first 40 GB and 5 % of the rest (27648 MB for 500 GB)
    [InlineData(27 * GB, null, null, HighlightReel.RecycleBinFit.Fits)]
    [InlineData(28 * GB, null, null, HighlightReel.RecycleBinFit.TooBig)]
    // Recycle Bin turned off for the drive: never "too big"
    [InlineData(MB, 1024, 1, HighlightReel.RecycleBinFit.Off)]
    [InlineData(30 * GB, null, 1, HighlightReel.RecycleBinFit.Off)]
    public void File_fits_the_Recycle_Bin_of_its_drive_by_its_settings_or_the_Windows_default(long fileBytes, int? maxCapacityMb, int? nukeOnDelete, HighlightReel.RecycleBinFit fit)
    {
        Assert.Equal(fit, HighlightReel.FitOf(fileBytes, 500 * GB, maxCapacityMb, nukeOnDelete));
    }

    [Fact]
    public void A_UNC_path_is_on_a_network_share_and_the_temporary_folder_is_not()
    {
        Assert.True(HighlightReel.OnNetworkShare(@"\\nas\videos\a.mkv"));
        Assert.False(HighlightReel.OnNetworkShare(Path.Combine(Path.GetTempPath(), "a.mkv")));
    }

    [Fact]
    public async Task Recycling_tries_every_replay_with_a_full_Windows_path_and_lists_the_failures()
    {
        var folder = Directory.CreateTempSubdirectory("mp-recycle-").FullName;
        try
        {
            foreach (var name in (string[])["a.mkv", "b.mkv", "c.mkv"]) File.WriteAllText(Path.Combine(folder, name), "");
            var tried = new List<string>();
            var obsStyle = folder.Replace('\\', '/') + "/";

            var error = await Assert.ThrowsAsync<ObsException>(() => HighlightReel.RecycleAsync(
                [new(obsStyle + "a.mkv", Start), new(obsStyle + "b.mkv", Start), new(obsStyle + "missing.mkv", Start), new(obsStyle + "c.mkv", Start)],
                path => { tried.Add(path); return path.EndsWith("a.mkv") || path.EndsWith("c.mkv") ? throw new IOException("locked") : Task.CompletedTask; }));

            Assert.Equal([Path.Combine(folder, "a.mkv"), Path.Combine(folder, "b.mkv"), Path.Combine(folder, "c.mkv")], tried);
            Assert.Contains("a.mkv", error.Message);
            Assert.Contains("c.mkv", error.Message);
            Assert.DoesNotContain("b.mkv", error.Message);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void A_program_is_found_on_the_machine_or_user_PATH_from_the_registry()
    {
        var root = Path.Combine(Path.GetTempPath(), "mp-path-" + Guid.NewGuid().ToString("N"));
        var machine = Directory.CreateDirectory(Path.Combine(root, "machine")).FullName;
        var user = Directory.CreateDirectory(Path.Combine(root, "user")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(user, "ffmpeg.exe"), "");
            Environment.SetEnvironmentVariable("MP_TEST_DIR", root);

            Assert.Equal(Path.Combine(user, "ffmpeg.exe"), HighlightReel.FindOnPath("ffmpeg.exe", machine + ";", @"%MP_TEST_DIR%\user"));
            Assert.Null(HighlightReel.FindOnPath("ffmpeg.exe", machine, null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MP_TEST_DIR", null);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Replays_far_apart_give_one_clip_each()
    {
        var cuts = HighlightReel.Cuts([At("b", 60), At("a", 0)], 10);
        Assert.Equal([("a", 10.0), ("b", 10.0)], cuts);
    }

    [Fact]
    public void Overlapping_replays_use_the_later_one_cut_to_cover_the_run()
    {
        // 0, 4 and 9 s overlap with 10 s clips; 30 s starts a new run.
        var cuts = HighlightReel.Cuts([At("a", 0), At("b", 4), At("c", 9), At("d", 30)], 10);
        Assert.Equal([("c", 19.0), ("d", 10.0)], cuts);
    }

    [Theory]
    [InlineData(".mkv")]
    [InlineData(".mp4")]
    public async Task Reel_joins_video_without_a_frame_gap_when_audio_tracks_end_at_different_times(string extension)
    {
        var folder = Directory.CreateTempSubdirectory("mp-reel-timing-");
        try
        {
            var a = Path.Combine(folder.FullName, "a" + extension);
            var b = Path.Combine(folder.FullName, "b" + extension);
            foreach (var replay in new[] { a, b })
                await MediaToolAsync("ffmpeg", "-y", "-v", "error",
                    "-f", "lavfi", "-i", "testsrc2=size=128x72:rate=60:duration=5",
                    "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=5.066",
                    "-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=4.8",
                    "-map", "0:v", "-map", "1:a", "-map", "2:a",
                    "-c:v", "libx264", "-threads:v", "2", "-g", "120", "-sc_threshold", "0", "-c:a", "aac", replay);

            var reel = await HighlightReel.BuildAsync([At(a, 0), At(b, 20)], 2.71, Start, "timing");
            using var media = JsonDocument.Parse(await MediaToolAsync("ffprobe", "-v", "error",
                "-show_streams", "-show_packets", "-show_entries", "stream=index,codec_type:packet=stream_index,pts_time", "-of", "json", reel));
            var root = media.RootElement;
            var streams = root.GetProperty("streams").EnumerateArray().ToArray();
            Assert.Equal(2, streams.Count(s => s.GetProperty("codec_type").GetString() == "audio"));
            var video = streams.Single(s => s.GetProperty("codec_type").GetString() == "video").GetProperty("index").GetInt32();
            var timestamps = root.GetProperty("packets").EnumerateArray()
                .Where(p => p.GetProperty("stream_index").GetInt32() == video)
                .Select(p => double.Parse(p.GetProperty("pts_time").GetString()!, CultureInfo.InvariantCulture)).Order().ToArray();
            Assert.InRange(timestamps.Length, 300, 400);
            Assert.All(timestamps.Zip(timestamps.Skip(1)), pair =>
                Assert.InRange(pair.Second - pair.First, 0.013, 0.020));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    static async Task<string> MediaToolAsync(string tool, params string[] args)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }

    [Fact]
    public async Task Overlay_serves_the_page_and_streams_state_and_events()
    {
        var port = FreePort();
        using var server = new OverlayServer();
        Exception? started = new();
        server.Started += e => started = e;
        server.Configure(new OverlaySettings(true, port));
        Assert.Null(started);

        using var http = new HttpClient { BaseAddress = new Uri(OverlayServer.Url(port)) };
        Assert.Contains("EventSource", await http.GetStringAsync("/"));

        await server.SendAsync(new GameEvent("match_started", "m1", 1, Start, new Dictionary<string, string>()), default);
        using var stream = await http.GetStreamAsync("/events");
        using var reader = new StreamReader(stream);
        Assert.Equal("retry: 2000", await reader.ReadLineAsync());
        Assert.Equal("event: state", await reader.ReadLineAsync());
        Assert.Contains("\"kills\":0", await reader.ReadLineAsync());

        await server.SendAsync(new GameEvent("kill", "m1", 2, Start, new Dictionary<string, string> { ["kills"] = "1" }), default);
        string? line;
        do line = await reader.ReadLineAsync(); while (line is not null && !line.StartsWith("data: {\"type\""));
        Assert.Contains("\"type\":\"kill\"", line);
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
