using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.DXGI;

namespace MatchPulse;

/// <summary>
/// Highlight video of a Match: the last <c>clipSeconds</c> of each replay saved in it, cut and joined with ffmpeg.
/// Replays closer together than a clip overlap; only the later one of
/// such a run is used, cut long enough to cover all of them.
/// </summary>
public static class HighlightReel
{
    public sealed record Replay(string Path, DateTimeOffset SavedAt);

    public sealed record BuildResult(
        string Path,
        string Encoder,
        bool UsedCpuFallback = false,
        string? FallbackFrom = null,
        string? FallbackReason = null);

    internal sealed record EncoderProfile(string Name, string[] VideoArgs, bool IsHardware);
    internal sealed record GpuAdapter(uint VendorId, ulong DedicatedVideoMemory, bool IsSoftware, string Description = "");
    internal sealed record FfmpegRunResult(int ExitCode, string StdErr, bool TimedOut = false);
    internal delegate Task<FfmpegRunResult> FfmpegRunner(string ffmpegPath, IReadOnlyList<string> args, TimeSpan? timeout);

    internal static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(5);
    const string NoHardwareEncoderReason = "no supported hardware encoder available";
    const string FfmpegNotFoundMessage = "Highlight video: ffmpeg was not found. Install it in the OBS plugin's settings (Install ffmpeg).";
    const int MaxFallbackReasonLength = 240;

    internal static readonly EncoderProfile Nvenc = new(
        "h264_nvenc",
        ["-pix_fmt", "yuv420p", "-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0", "-bf", "0"],
        IsHardware: true);

    internal static readonly EncoderProfile Amf = new(
        "h264_amf",
        ["-pix_fmt", "yuv420p", "-c:v", "h264_amf", "-quality", "balanced", "-rc", "cqp", "-qp_i", "18", "-qp_p", "18", "-bf", "0"],
        IsHardware: true);

    internal static readonly EncoderProfile Qsv = new(
        "h264_qsv",
        ["-pix_fmt", "nv12", "-c:v", "h264_qsv", "-preset", "medium", "-global_quality", "19", "-bf", "0"],
        IsHardware: true);

    internal static readonly EncoderProfile Cpu = new(
        "libx264",
        ["-pix_fmt", "yuv420p", "-c:v", "libx264", "-threads:v", "4", "-preset", "veryfast", "-crf", "18", "-bf", "0"],
        IsHardware: false);

    internal sealed class EncoderCache
    {
        readonly SemaphoreSlim _gate = new(1, 1);
        (string FfmpegPath, EncoderProfile Profile)? _cached;

        public async Task<EncoderProfile> GetOrSelectAsync(string ffmpegPath, Func<Task<EncoderProfile>> probe)
        {
            await _gate.WaitAsync();
            try
            {
                if (_cached is { } cached && string.Equals(cached.FfmpegPath, ffmpegPath, StringComparison.OrdinalIgnoreCase))
                    return cached.Profile;
                var selected = await probe();
                _cached = (ffmpegPath, selected);
                return selected;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    static readonly EncoderCache DefaultEncoderCache = new();

    /// <summary>The cuts: which file, and how many seconds before its end to start.</summary>
    public static List<(string Path, double Seconds)> Cuts(IEnumerable<Replay> replays, double clipSeconds)
    {
        List<(string Path, double Seconds)> cuts = [];
        DateTimeOffset? runStart = null;
        Replay? last = null;
        foreach (var replay in replays.OrderBy(r => r.SavedAt))
        {
            if (last is not null && replay.SavedAt - last.SavedAt >= TimeSpan.FromSeconds(clipSeconds))
            {
                cuts.Add(Cut(last, runStart!.Value, clipSeconds));
                runStart = null;
            }
            runStart ??= replay.SavedAt;
            last = replay;
        }
        if (last is not null) cuts.Add(Cut(last, runStart!.Value, clipSeconds));
        return cuts;
    }

    static (string, double) Cut(Replay last, DateTimeOffset runStart, double clipSeconds) =>
        (last.Path, (last.SavedAt - runStart).TotalSeconds + clipSeconds);

    /// <summary>Writes the highlight video into <paramref name="folder"/> (relative to the first replay's folder, or absolute;
    /// "" for that folder itself) and returns its path; its name ends with the first 8 characters of the
    /// <paramref name="matchId"/>, like <c>{match}</c> in OBS rules.</summary>
    public static async Task<string> BuildAsync(IReadOnlyList<Replay> replays, double clipSeconds, DateTimeOffset matchEnded, string matchId, string folder = "") =>
        (await BuildWithResultAsync(replays, clipSeconds, matchEnded, matchId, folder)).Path;

    /// <summary>Writes the highlight video into <paramref name="folder"/> and reports the encoder that produced it
    /// (including any automatic CPU fallback and its reason).</summary>
    public static Task<BuildResult> BuildWithResultAsync(IReadOnlyList<Replay> replays, double clipSeconds, DateTimeOffset matchEnded, string matchId, string folder = "") =>
        BuildWithResultAsync(replays, clipSeconds, matchEnded, matchId, folder, findFfmpeg: null, enumerateAdapters: null, runner: null, cache: null, probeTimeout: null);

    internal static async Task<BuildResult> BuildWithResultAsync(
        IReadOnlyList<Replay> replays, double clipSeconds, DateTimeOffset matchEnded, string matchId, string folder = "",
        Func<string?>? findFfmpeg = null,
        Func<IReadOnlyList<GpuAdapter>>? enumerateAdapters = null,
        FfmpegRunner? runner = null,
        EncoderCache? cache = null,
        TimeSpan? probeTimeout = null)
    {
        var existing = replays.Where(r => File.Exists(r.Path)).ToList();
        if (existing.Count == 0) throw new ObsException("Highlight video: the saved replays are not on this PC.");
        var ext = System.IO.Path.GetExtension(existing[0].Path);
        var directory = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(existing[0].Path)!, folder)).FullName;
        var name = $"Highlights {matchEnded.ToLocalTime().ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture)} {matchId[..Math.Min(8, matchId.Length)]}{ext}";
        var cuts = Cuts(existing, clipSeconds);
        var ffmpegPath = (findFfmpeg ?? FindFfmpeg)() ?? "ffmpeg";
        var run = runner ?? RunFfmpegProcessAsync;
        var encoderCache = cache ?? DefaultEncoderCache;
        var adapters = enumerateAdapters ?? EnumerateGpuAdapters;
        var timeout = probeTimeout ?? DefaultProbeTimeout;

        try
        {
            var selected = await encoderCache.GetOrSelectAsync(ffmpegPath,
                () => ProbeCandidatesAsync(ffmpegPath, adapters(), run, timeout));
            if (!selected.IsHardware)
            {
                var cpuOutput = await EncodeAttemptAsync(cuts, Cpu, directory, name, ext, ffmpegPath, run);
                return new BuildResult(cpuOutput, Cpu.Name, UsedCpuFallback: true, FallbackFrom: null, FallbackReason: NoHardwareEncoderReason);
            }

            try
            {
                var hwOutput = await EncodeAttemptAsync(cuts, selected, directory, name, ext, ffmpegPath, run);
                return new BuildResult(hwOutput, selected.Name);
            }
            catch (ObsException hwError)
            {
                // EncodeAttemptAsync has already removed all partial hardware parts, list.txt and staged file in its finally block.
                var cpuOutput = await EncodeAttemptAsync(cuts, Cpu, directory, name, ext, ffmpegPath, run);
                return new BuildResult(cpuOutput, Cpu.Name, UsedCpuFallback: true, FallbackFrom: selected.Name, FallbackReason: FormatFallbackReason(hwError.Message));
            }
        }
        catch (Win32Exception)
        {
            throw new ObsException(FfmpegNotFoundMessage);
        }
    }

    static async Task<string> EncodeAttemptAsync(IReadOnlyList<(string Path, double Seconds)> cuts, EncoderProfile encoder,
        string directory, string name, string ext, string ffmpegPath, FfmpegRunner runner)
    {
        // Stage in the destination directory so publishing can use a rename that never overwrites an existing video.
        var staged = System.IO.Path.Combine(directory, $".matchpulse-{Guid.NewGuid():N}{ext}");
        var temp = Directory.CreateTempSubdirectory("MatchPulse-reel-").FullName;
        try
        {
            var parts = new List<string>();
            foreach (var (path, seconds) in cuts)
            {
                var part = System.IO.Path.Combine(temp, $"part{parts.Count}.mkv");
                // Use the video as the duration of a part. Small PCM packets keep an audio tail from
                // adding a pause before the next video frame. Pad short tracks up to the video end.
                string[] args =
                [
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-sseof", "-" + seconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
                    "-map", "0:v:0", "-map", "0:a?", "-fps_mode", "cfr",
                    .. encoder.VideoArgs,
                    "-af", "aresample=48000:async=1:first_pts=0,asetnsamples=n=240:p=0,apad=packet_size=240",
                    "-shortest", "-c:a", "pcm_s16le", part,
                ];
                var res = await runner(ffmpegPath, args, null);
                EnsureSuccess(res);
                parts.Add(part);
            }
            var list = System.IO.Path.Combine(temp, "list.txt");
            await File.WriteAllLinesAsync(list, parts.Select(p => $"file '{p.Replace("'", @"'\''")}'"));
            // Encode audio once for the whole reel, so AAC encoder padding stays off the cuts.
            var concatRes = await runner(ffmpegPath,
                ["-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", list, "-map", "0:v:0", "-map", "0:a?", "-c:v", "copy", "-c:a", "aac", staged],
                null);
            EnsureSuccess(concatRes);
            if (!File.Exists(staged) || new FileInfo(staged).Length == 0) throw new ObsException("Highlight video: ffmpeg wrote no video.");
            var output = FreePath(System.IO.Path.Combine(directory, name));
            File.Move(staged, output);
            return output;
        }
        finally
        {
            try { if (File.Exists(staged)) File.Delete(staged); } catch (IOException) { }
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    static void EnsureSuccess(FfmpegRunResult result)
    {
        if (result.ExitCode == 0 && !result.TimedOut) return;
        throw new ObsException(string.IsNullOrWhiteSpace(result.StdErr)
            ? $"Highlight video: ffmpeg failed (exit code {result.ExitCode})."
            : $"Highlight video: ffmpeg failed: {result.StdErr.Trim()}");
    }

    static string FormatFallbackReason(string message)
    {
        const string prefix = "Highlight video: ";
        var trimmed = message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message;
        var singleLine = string.Join(' ', trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (singleLine.Length == 0) return "unknown error";
        return singleLine.Length <= MaxFallbackReasonLength ? singleLine : singleLine[..(MaxFallbackReasonLength - 3)] + "...";
    }

    internal static IReadOnlyList<EncoderProfile> CandidateEncoders(IEnumerable<GpuAdapter> adapters) =>
        adapters
            .Where(a => !a.IsSoftware)
            .Select(a => a.VendorId switch
            {
                0x10DE => (Profile: (EncoderProfile?)Nvenc, Priority: 0, a.DedicatedVideoMemory),
                0x1002 => (Profile: (EncoderProfile?)Amf, Priority: 1, a.DedicatedVideoMemory),
                0x8086 => (Profile: (EncoderProfile?)Qsv, Priority: 2, a.DedicatedVideoMemory),
                _ => (Profile: (EncoderProfile?)null, Priority: int.MaxValue, a.DedicatedVideoMemory),
            })
            .Where(c => c.Profile is not null)
            .OrderByDescending(c => c.DedicatedVideoMemory)
            .ThenBy(c => c.Priority)
            .Select(c => c.Profile!)
            .DistinctBy(p => p.Name)
            .ToList();

    static IReadOnlyList<GpuAdapter> EnumerateGpuAdapters()
    {
        var adapters = new List<GpuAdapter>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
            {
                using (adapter)
                {
                    var desc = adapter.Description1;
                    adapters.Add(new GpuAdapter(
                        unchecked((uint)desc.VendorId),
                        (ulong)desc.DedicatedVideoMemory,
                        (desc.Flags & AdapterFlags.Software) != 0,
                        desc.Description));
                }
            }
        }
        catch (Exception)
        {
            // Degrade cleanly to CPU encoding if DXGI cannot be initialized.
        }
        return adapters;
    }

    static async Task<EncoderProfile> ProbeCandidatesAsync(string ffmpegPath, IReadOnlyList<GpuAdapter> adapters, FfmpegRunner runner, TimeSpan probeTimeout)
    {
        foreach (var candidate in CandidateEncoders(adapters))
        {
            string[] args =
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=256x256:r=30:d=0.1",
                "-frames:v", "1",
                .. candidate.VideoArgs,
                "-f", "null", "-",
            ];
            var result = await runner(ffmpegPath, args, probeTimeout);
            if (!result.TimedOut && result.ExitCode == 0) return candidate;
        }
        return Cpu;
    }

    /// <summary><paramref name="path"/> when no file is there, else the first free "name (2).ext", "name (3).ext", ... next to it,
    /// so a file already in the target folder is never overwritten (moves of every medium and the highlight video).</summary>
    public static string FreePath(string path)
    {
        var folder = System.IO.Path.GetDirectoryName(path)!;
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        var ext = System.IO.Path.GetExtension(path);
        var target = path;
        for (var n = 2; File.Exists(target); n++) target = System.IO.Path.Combine(folder, $"{name} ({n}){ext}");
        return target;
    }

    /// <summary>Full path of <paramref name="exe"/> on the PATH as it is now in the registry (machine + user), not the
    /// PATH this process started with, so a program installed while MatchPulse runs is found at once; else on this
    /// process's PATH or next to MatchPulse.</summary>
    public static string? FindOnPath(string exe) => FindOnPath(exe,
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine), Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User))
        ?? FindOnPath(exe, Environment.GetEnvironmentVariable("Path"), AppContext.BaseDirectory);

    /// <summary>ffmpeg.exe on the PATH (see <see cref="FindOnPath(string)"/>), else the one <see cref="FfmpegDownload"/> fetched.</summary>
    public static string? FindFfmpeg() => FindOnPath("ffmpeg.exe") ?? FfmpegDownload.Find();

    public static string? FindOnPath(string exe, string? machinePath, string? userPath) =>
        $"{machinePath};{userPath}".Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(dir => Path.Combine(Environment.ExpandEnvironmentVariables(dir), exe)).FirstOrDefault(File.Exists);

    /// <summary>Moves the replays that are on this PC to the Recycle Bin with <paramref name="recycle"/> (default
    /// <see cref="RecycleFileAsync"/>), each by its full Windows path (OBS reports paths with forward slashes).
    /// Tries every replay, then throws one <see cref="ObsException"/> listing those that failed.</summary>
    public static async Task RecycleAsync(IEnumerable<Replay> replays, Func<string, Task>? recycle = null, Action<string>? log = null)
    {
        var failed = new List<string>();
        foreach (var path in replays.Where(r => File.Exists(r.Path)).Select(r => System.IO.Path.GetFullPath(r.Path)))
        {
            try { await DeleteAsync(path, recycle, log); }
            catch (Exception e) { failed.Add($"{path} ({e.Message})"); }
        }
        if (failed.Count > 0) throw new ObsException("Could not delete replays: " + string.Join("; ", failed));
    }

    /// <summary>Moves one file to the Recycle Bin with <paramref name="recycle"/> (default <see cref="RecycleFileAsync"/>).
    /// If recycling is unavailable or the file is too big, permanently deletes it and logs the reason.
    /// With <paramref name="permanently"/> the file is deleted for good without a trip through the Recycle Bin, and the log
    /// says so without a warning.</summary>
    public static async Task DeleteAsync(string path, Func<string, Task>? recycle = null, Action<string>? log = null, bool permanently = false)
    {
        if (permanently)
        {
            File.Delete(path);
            log?.Invoke($"{path} deleted for good.");
            return;
        }
        try { await (recycle ?? RecycleFileAsync)(path); }
        catch (IOException e) when (e is NoRecycleBinException or TooBigForRecycleBinException)
        {
            File.Delete(path);
            log?.Invoke($"Warning: {path} deleted for good ({e.Message}).");
        }
    }

    /// <summary>Moves one file (full Windows path) to the Recycle Bin, without any dialog. Throws, before deleting anything,
    /// <see cref="NoRecycleBinException"/> when the file is on a network share or recycling is disabled,
    /// and <see cref="TooBigForRecycleBinException"/> when the file is too big for the Recycle Bin of its drive.</summary>
    /// A file bigger than the drive's Recycle Bin (MaxCapacity) is deleted for good by DeleteAsync, without an error
    /// (tried 2026-12-11 on Windows 11: a 30 GB file, Recycle Bin 26431 MB). So the size is checked first.
    public static async Task RecycleFileAsync(string path)
    {
        if (OnNetworkShare(path)) throw new NoRecycleBinException("network share without a Recycle Bin");
        switch (FitOf(path))
        {
            case null: throw new IOException($"Could not determine the Recycle Bin settings for {path}.");
            case RecycleBinFit.Off: throw new NoRecycleBinException("the Recycle Bin is turned off for this drive");
            case RecycleBinFit.TooBig: throw new TooBigForRecycleBinException("the file is too big for the Recycle Bin");
        }
        await (await Windows.Storage.StorageFile.GetFileFromPathAsync(path)).DeleteAsync(Windows.Storage.StorageDeleteOption.Default);
    }

    /// <summary>Whether the full path is on a network share: a UNC path or a mapped network drive.</summary>
    public static bool OnNetworkShare(string path) =>
        new Uri(path).IsUnc || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network;

    public enum RecycleBinFit { Fits, TooBig, Off }

    /// <summary>Whether a file fits the Recycle Bin of its drive, from the drive's settings: MaxCapacity in MB and
    /// NukeOnDelete (1: the Recycle Bin is off), each null when not set.</summary>
    /// A drive without MaxCapacity (Explorer writes it only once the drive's Recycle Bin settings are used) has the Windows
    /// default size, which since Windows Vista is 10 % of the first 40 GB and 5 % of the rest (Raymond Chen, The Old New
    /// Thing, 2014-07-01, "What is the default size of the Recycle Bin"). It is computed from the drive's size, as without disk quotas.
    public static RecycleBinFit FitOf(long fileBytes, long volumeBytes, int? maxCapacityMb, int? nukeOnDelete)
    {
        if (nukeOnDelete == 1) return RecycleBinFit.Off;
        const long GB = 1024L * 1024 * 1024;
        var capacity = maxCapacityMb is { } mb ? mb * 1024L * 1024 : Math.Min(volumeBytes, 40 * GB) / 10 + Math.Max(0, volumeBytes - 40 * GB) / 20;
        return fileBytes <= capacity ? RecycleBinFit.Fits : RecycleBinFit.TooBig;
    }

    // Explorer keeps the Recycle Bin settings of each drive under BitBucket\Volume\{guid}. Null: the drive has no
    // volume GUID (a network drive), so no Recycle Bin.
    static RecycleBinFit? FitOf(string path)
    {
        var mount = new StringBuilder(261);
        var volume = new StringBuilder(50);
        if (!GetVolumePathName(path, mount, mount.Capacity) || !GetVolumeNameForVolumeMountPoint(mount.ToString(), volume, volume.Capacity)) return null;
        var guid = volume.ToString()[volume.ToString().IndexOf('{')..].TrimEnd('\\');
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{guid}");
        return FitOf(new FileInfo(path).Length, new DriveInfo(mount.ToString()).TotalSize, key?.GetValue("MaxCapacity") as int?, key?.GetValue("NukeOnDelete") as int?);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetVolumePathName(string fileName, StringBuilder volumePathName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetVolumeNameForVolumeMountPoint(string volumeMountPoint, StringBuilder volumeName, int bufferLength);

    static async Task<FfmpegRunResult> RunFfmpegProcessAsync(string ffmpegPath, IReadOnlyList<string> args, TimeSpan? timeout)
    {
        var start = new ProcessStartInfo(ffmpegPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        // Let Win32Exception propagate unhandled so missing ffmpeg fails immediately without probing other encoders or retrying CPU.
        using var process = Process.Start(start)!;
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (timeout is { } limit)
        {
            using var cts = new CancellationTokenSource(limit);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                try
                {
                    using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await process.WaitForExitAsync(drainCts.Token);
                }
                catch (Exception) { }
                string stderr = "";
                if (await Task.WhenAny(stderrTask, Task.Delay(TimeSpan.FromSeconds(1))) == stderrTask)
                {
                    try { stderr = (await stderrTask).Trim(); } catch (Exception) { }
                }
                else
                {
                    _ = stderrTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                return new FfmpegRunResult(-1, stderr, TimedOut: true);
            }
        }
        else
        {
            await process.WaitForExitAsync();
        }
        var error = await stderrTask;
        return new FfmpegRunResult(process.ExitCode, error.Trim(), TimedOut: false);
    }
}

/// <summary>Recycling is unavailable for this file. The file has not been deleted.</summary>
public sealed class NoRecycleBinException(string message) : IOException(message);

/// <summary>The file is too big for the Recycle Bin of its drive; nothing was deleted.</summary>
public sealed class TooBigForRecycleBinException(string message) : IOException(message);
