using System.ComponentModel;

namespace MatchPulse.Tests;

public sealed class HighlightReelTests
{
    static readonly DateTimeOffset MatchEnded = new(2026, 12, 25, 21, 0, 0, TimeSpan.FromHours(1));

    const uint VendorNvidia = 0x10DE;
    const uint VendorAmd = 0x1002;
    const uint VendorIntel = 0x8086;
    const uint VendorUnknown = 0x1414;

    const ulong GB = 1024UL * 1024 * 1024;

    sealed record Invocation(string FfmpegPath, string[] Args, TimeSpan? Timeout);

    static bool IsProbe(IReadOnlyList<string> args) => args.Contains("lavfi") && args.Contains("null");
    static bool IsConcat(IReadOnlyList<string> args) => args.Contains("concat");
    static string? ArgAfter(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == flag) return args[i + 1];
        return null;
    }

    static string CreateReplay(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, "replay");
        return path;
    }

    static async Task<HighlightReel.FfmpegRunResult> WriteOutputIfNotProbeAsync(IReadOnlyList<string> args)
    {
        if (!IsProbe(args))
            await File.WriteAllBytesAsync(args[^1], [1, 2, 3, 4]);
        return new(0, "");
    }

    [Theory]
    [InlineData(VendorNvidia, "h264_nvenc", "yuv420p")]
    [InlineData(VendorAmd, "h264_amf", "yuv420p")]
    [InlineData(VendorIntel, "h264_qsv", "nv12")]
    public async Task Selects_and_runs_supported_hardware_encoder_with_exact_flags(uint vendorId, string expectedEncoder, string expectedPixFmt)
    {
        var folder = Directory.CreateTempSubdirectory("mp-hw-encoder-");
        try
        {
            var replay = CreateReplay(folder.FullName, "a.mkv");
            var calls = new List<Invocation>();
            var cache = new HighlightReel.EncoderCache();

            var result = await HighlightReel.BuildWithResultAsync(
                [new(replay, MatchEnded)],
                clipSeconds: 10,
                MatchEnded,
                "match1234",
                findFfmpeg: () => @"C:\tools\ffmpeg.exe",
                enumerateAdapters: () => [new(vendorId, 8 * GB, IsSoftware: false, "GPU")],
                runner: async (ffmpeg, args, timeout) =>
                {
                    calls.Add(new(ffmpeg, [.. args], timeout));
                    return await WriteOutputIfNotProbeAsync(args);
                },
                cache: cache);

            Assert.Equal(expectedEncoder, result.Encoder);
            Assert.False(result.UsedCpuFallback);
            Assert.Null(result.FallbackFrom);
            Assert.Null(result.FallbackReason);
            Assert.True(File.Exists(result.Path));

            Assert.Equal(3, calls.Count);
            var probe = calls[0];
            Assert.True(IsProbe(probe.Args));
            Assert.Equal(HighlightReel.DefaultProbeTimeout, probe.Timeout);
            Assert.Contains("color=c=black:s=256x256:r=30:d=0.1", probe.Args);
            Assert.Equal(expectedEncoder, ArgAfter(probe.Args, "-c:v"));
            Assert.Equal(expectedPixFmt, ArgAfter(probe.Args, "-pix_fmt"));
            Assert.Equal("0", ArgAfter(probe.Args, "-bf"));

            var cut = calls[1];
            Assert.Null(cut.Timeout);
            Assert.Equal("cfr", ArgAfter(cut.Args, "-fps_mode"));
            Assert.Equal(expectedEncoder, ArgAfter(cut.Args, "-c:v"));
            Assert.Equal(expectedPixFmt, ArgAfter(cut.Args, "-pix_fmt"));
            Assert.Equal("0", ArgAfter(cut.Args, "-bf"));
            Assert.Equal("aresample=48000:async=1:first_pts=0,asetnsamples=n=240:p=0,apad=packet_size=240", ArgAfter(cut.Args, "-af"));
            Assert.Equal("pcm_s16le", ArgAfter(cut.Args, "-c:a"));
            Assert.DoesNotContain("libx264", cut.Args);
            Assert.DoesNotContain("-crf", cut.Args);
            Assert.DoesNotContain("-threads:v", cut.Args);
            Assert.DoesNotContain("veryfast", cut.Args);

            var concat = calls[2];
            Assert.True(IsConcat(concat.Args));
            Assert.Equal("copy", ArgAfter(concat.Args, "-c:v"));
            Assert.Equal("aac", ArgAfter(concat.Args, "-c:a"));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void Candidate_ordering_prefers_dedicated_gpu_then_vendor_priority_and_skips_software_or_unknown()
    {
        HighlightReel.GpuAdapter[] adapters =
        [
            new(VendorUnknown, 64 * GB, IsSoftware: false, "Unknown"),
            new(VendorNvidia, 32 * GB, IsSoftware: true, "Software NV"),
            new(VendorIntel, 1 * GB, IsSoftware: false, "Intel iGPU"),
            new(VendorAmd, 16 * GB, IsSoftware: false, "AMD dGPU"),
            new(VendorNvidia, 16 * GB, IsSoftware: false, "NVIDIA dGPU"),
            new(VendorNvidia, 8 * GB, IsSoftware: false, "NVIDIA 2nd"),
            new(VendorIntel, 16 * GB, IsSoftware: false, "Intel dGPU"),
        ];

        var candidates = HighlightReel.CandidateEncoders(adapters);

        Assert.Equal(["h264_nvenc", "h264_amf", "h264_qsv"], candidates.Select(c => c.Name));
    }

    [Fact]
    public async Task Probe_timeout_and_failure_fall_through_to_next_candidate_then_cpu()
    {
        var folder = Directory.CreateTempSubdirectory("mp-hw-probe-");
        try
        {
            var replay = CreateReplay(folder.FullName, "a.mkv");
            var probed = new List<string>();
            var cache1 = new HighlightReel.EncoderCache();

            // First candidate times out, second succeeds.
            var pickedSecond = await HighlightReel.BuildWithResultAsync(
                [new(replay, MatchEnded)], 10, MatchEnded, "m1",
                findFfmpeg: () => "ffmpeg",
                enumerateAdapters: () =>
                [
                    new(VendorNvidia, 12 * GB, IsSoftware: false),
                    new(VendorAmd, 8 * GB, IsSoftware: false),
                ],
                runner: async (_, args, _) =>
                {
                    if (IsProbe(args))
                    {
                        var enc = ArgAfter(args, "-c:v")!;
                        probed.Add(enc);
                        return enc == "h264_nvenc"
                            ? new HighlightReel.FfmpegRunResult(-1, "timed out", TimedOut: true)
                            : new HighlightReel.FfmpegRunResult(0, "");
                    }
                    return await WriteOutputIfNotProbeAsync(args);
                },
                cache: cache1);

            Assert.Equal(["h264_nvenc", "h264_amf"], probed);
            Assert.Equal("h264_amf", pickedSecond.Encoder);
            Assert.False(pickedSecond.UsedCpuFallback);

            // All candidates fail -> CPU fallback with no-hardware-encoder reason.
            probed.Clear();
            var cache2 = new HighlightReel.EncoderCache();
            var pickedCpu = await HighlightReel.BuildWithResultAsync(
                [new(replay, MatchEnded)], 10, MatchEnded, "m2",
                findFfmpeg: () => "ffmpeg",
                enumerateAdapters: () =>
                [
                    new(VendorNvidia, 12 * GB, IsSoftware: false),
                    new(VendorIntel, 2 * GB, IsSoftware: false),
                ],
                runner: async (_, args, _) =>
                {
                    if (IsProbe(args))
                    {
                        probed.Add(ArgAfter(args, "-c:v")!);
                        return new HighlightReel.FfmpegRunResult(1, "encoder unavailable");
                    }
                    return await WriteOutputIfNotProbeAsync(args);
                },
                cache: cache2);

            Assert.Equal(["h264_nvenc", "h264_qsv"], probed);
            Assert.Equal("libx264", pickedCpu.Encoder);
            Assert.True(pickedCpu.UsedCpuFallback);
            Assert.Null(pickedCpu.FallbackFrom);
            Assert.Equal("no supported hardware encoder available", pickedCpu.FallbackReason);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task Encoder_probe_is_cached_per_ffmpeg_path_and_invalidated_when_path_changes()
    {
        var folder = Directory.CreateTempSubdirectory("mp-hw-cache-");
        try
        {
            var replay = CreateReplay(folder.FullName, "a.mkv");
            var cache = new HighlightReel.EncoderCache();
            var probeCount = 0;
            var currentPath = @"C:\ffmpeg-a\ffmpeg.exe";

            Task<HighlightReel.BuildResult> BuildAsync() => HighlightReel.BuildWithResultAsync(
                [new(replay, MatchEnded)], 10, MatchEnded, "m1",
                findFfmpeg: () => currentPath,
                enumerateAdapters: () => [new(VendorNvidia, 8 * GB, IsSoftware: false)],
                runner: async (_, args, _) =>
                {
                    if (IsProbe(args)) probeCount++;
                    return await WriteOutputIfNotProbeAsync(args);
                },
                cache: cache);

            await BuildAsync();
            Assert.Equal(1, probeCount);

            // Same path (different case) reuses cache.
            currentPath = @"c:\FFMPEG-A\ffmpeg.exe";
            await BuildAsync();
            Assert.Equal(1, probeCount);

            // New ffmpeg path invalidates cache and re-probes.
            currentPath = @"C:\ffmpeg-b\ffmpeg.exe";
            await BuildAsync();
            Assert.Equal(2, probeCount);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task Runtime_failure_on_first_cut_falls_back_to_cpu_cleanly()
    {
        var folder = Directory.CreateTempSubdirectory("mp-hw-fallback-1-");
        try
        {
            var replay = CreateReplay(folder.FullName, "a.mkv");
            var cache = new HighlightReel.EncoderCache();
            var cuts = new List<string>();

            var result = await HighlightReel.BuildWithResultAsync(
                [new(replay, MatchEnded)], 10, MatchEnded, "m1",
                findFfmpeg: () => "ffmpeg",
                enumerateAdapters: () => [new(VendorNvidia, 8 * GB, IsSoftware: false)],
                runner: async (_, args, _) =>
                {
                    if (IsProbe(args)) return new(0, "");
                    if (!IsConcat(args))
                    {
                        var enc = ArgAfter(args, "-c:v")!;
                        cuts.Add(enc);
                        if (enc == "h264_nvenc") return new(1, "NVENC session limit\nreached");
                    }
                    return await WriteOutputIfNotProbeAsync(args);
                },
                cache: cache);

            Assert.Equal(["h264_nvenc", "libx264"], cuts);
            Assert.Equal("libx264", result.Encoder);
            Assert.True(result.UsedCpuFallback);
            Assert.Equal("h264_nvenc", result.FallbackFrom);
            Assert.Equal("ffmpeg failed: NVENC session limit reached", result.FallbackReason);
            Assert.True(File.Exists(result.Path));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)] // fails on part1 (mid-series)
    [InlineData(true)]  // fails during concat after both parts encoded with HW
    public async Task Runtime_failure_mid_series_or_in_concat_discards_hw_parts_and_reencodes_all_cuts_with_cpu(bool failOnConcat)
    {
        var folder = Directory.CreateTempSubdirectory("mp-hw-fallback-multi-");
        try
        {
            var r1 = CreateReplay(folder.FullName, "a.mkv");
            var r2 = CreateReplay(folder.FullName, "b.mkv");
            var cache = new HighlightReel.EncoderCache();
            var hwParts = new List<string>();
            var cpuParts = new List<string>();
            string? concatListContent = null;
            string? hwTempDir = null;

            var result = await HighlightReel.BuildWithResultAsync(
                [new(r1, MatchEnded), new(r2, MatchEnded.AddSeconds(30))], 10, MatchEnded.AddSeconds(30), "m1",
                findFfmpeg: () => "ffmpeg",
                enumerateAdapters: () => [new(VendorNvidia, 8 * GB, IsSoftware: false)],
                runner: async (_, args, _) =>
                {
                    if (IsProbe(args)) return new(0, "");
                    if (IsConcat(args))
                    {
                        var listPath = ArgAfter(args, "-i")!;
                        var content = await File.ReadAllTextAsync(listPath);
                        if (failOnConcat && Path.GetDirectoryName(listPath) == hwTempDir)
                            return new(1, "concat failed on hw parts");
                        concatListContent = content;
                        return await WriteOutputIfNotProbeAsync(args);
                    }

                    var enc = ArgAfter(args, "-c:v")!;
                    var outPath = args[^1];
                    if (enc == "h264_nvenc")
                    {
                        hwTempDir ??= Path.GetDirectoryName(outPath);
                        hwParts.Add(outPath);
                        if (!failOnConcat && hwParts.Count == 2)
                            return new(1, "No capable devices found");
                        await File.WriteAllBytesAsync(outPath, [9, 9]);
                        return new(0, "");
                    }

                    // Before CPU encodes, the failed HW temp dir and partial parts must already be cleaned up.
                    if (hwTempDir is not null) Assert.False(Directory.Exists(hwTempDir));
                    cpuParts.Add(outPath);
                    await File.WriteAllBytesAsync(outPath, [1, 2]);
                    return new(0, "");
                },
                cache: cache);

            Assert.Equal(2, hwParts.Count);
            Assert.Equal(2, cpuParts.Count);
            Assert.NotNull(concatListContent);
            foreach (var cpuPart in cpuParts) Assert.Contains(cpuPart, concatListContent);
            foreach (var hwPart in hwParts) Assert.DoesNotContain(hwPart, concatListContent);
            Assert.Equal("libx264", result.Encoder);
            Assert.True(result.UsedCpuFallback);
            Assert.Equal("h264_nvenc", result.FallbackFrom);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData(true)]  // missing during probe
    [InlineData(false)] // missing during encode
    public async Task Missing_ffmpeg_throws_ObsException_immediately_without_fallback(bool duringProbe)
    {
        var folder = Directory.CreateTempSubdirectory("mp-hw-missing-ffmpeg-");
        try
        {
            var replay = CreateReplay(folder.FullName, "a.mkv");
            var cache = new HighlightReel.EncoderCache();
            var calls = 0;

            var error = await Assert.ThrowsAsync<ObsException>(() => HighlightReel.BuildWithResultAsync(
                [new(replay, MatchEnded)], 10, MatchEnded, "m1",
                findFfmpeg: () => @"C:\missing\ffmpeg.exe",
                enumerateAdapters: () =>
                [
                    new(VendorNvidia, 12 * GB, IsSoftware: false),
                    new(VendorAmd, 8 * GB, IsSoftware: false),
                ],
                runner: (_, args, _) =>
                {
                    calls++;
                    if (duringProbe == IsProbe(args))
                        throw new Win32Exception("The system cannot find the file specified.");
                    return Task.FromResult(new HighlightReel.FfmpegRunResult(0, ""));
                },
                cache: cache));

            Assert.Contains("ffmpeg was not found", error.Message);
            Assert.Equal(duringProbe ? 1 : 2, calls);
            Assert.True(File.Exists(replay));
            Assert.Empty(Directory.GetFiles(folder.FullName, ".matchpulse-*"));

            // Cache must not be poisoned when probe threw Win32Exception.
            if (duringProbe)
            {
                var probeAfter = 0;
                var recovered = await HighlightReel.BuildWithResultAsync(
                    [new(replay, MatchEnded)], 10, MatchEnded, "m1",
                    findFfmpeg: () => @"C:\missing\ffmpeg.exe",
                    enumerateAdapters: () => [new(VendorNvidia, 12 * GB, IsSoftware: false)],
                    runner: async (_, args, _) =>
                    {
                        if (IsProbe(args)) probeAfter++;
                        return await WriteOutputIfNotProbeAsync(args);
                    },
                    cache: cache);
                Assert.Equal(1, probeAfter);
                Assert.Equal("h264_nvenc", recovered.Encoder);
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task When_both_hardware_and_cpu_fail_replays_stay_and_no_staged_or_temp_files_remain()
    {
        var folder = Directory.CreateTempSubdirectory("mp-hw-both-fail-");
        try
        {
            var replay = CreateReplay(folder.FullName, "a.mkv");
            var cache = new HighlightReel.EncoderCache();
            var tempDirs = new List<string>();

            var error = await Assert.ThrowsAsync<ObsException>(() => HighlightReel.BuildWithResultAsync(
                [new(replay, MatchEnded)], 10, MatchEnded, "m1",
                findFfmpeg: () => "ffmpeg",
                enumerateAdapters: () => [new(VendorNvidia, 8 * GB, IsSoftware: false)],
                runner: (_, args, _) =>
                {
                    if (IsProbe(args)) return Task.FromResult(new HighlightReel.FfmpegRunResult(0, ""));
                    tempDirs.Add(Path.GetDirectoryName(args[^1])!);
                    return Task.FromResult(new HighlightReel.FfmpegRunResult(1, $"failed with {ArgAfter(args, "-c:v")}"));
                },
                cache: cache));

            Assert.Contains("libx264", error.Message);
            Assert.Equal(["a.mkv"], Directory.GetFiles(folder.FullName).Select(Path.GetFileName));
            Assert.All(tempDirs, dir => Assert.False(Directory.Exists(dir)));
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void FormatHighlightLog_formats_hw_success_runtime_fallback_and_no_hw_fallback()
    {
        Assert.Equal(
            @"Highlight video C:\out\Highlights.mkv (encoder: h264_nvenc)",
            ObsSink.FormatHighlightLog(new(@"C:\out\Highlights.mkv", "h264_nvenc")));

        Assert.Equal(
            @"Highlight video C:\out\Highlights.mkv (encoder: libx264, CPU fallback after h264_nvenc failed: ffmpeg failed: out of sessions)",
            ObsSink.FormatHighlightLog(new(@"C:\out\Highlights.mkv", "libx264", true, "h264_nvenc", "ffmpeg failed: out of sessions")));

        Assert.Equal(
            @"Highlight video C:\out\Highlights.mkv (encoder: libx264, CPU fallback: no supported hardware encoder available)",
            ObsSink.FormatHighlightLog(new(@"C:\out\Highlights.mkv", "libx264", true, null, "no supported hardware encoder available")));
    }
}
