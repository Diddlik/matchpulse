using System.IO.Compression;
using System.Security.Cryptography;

namespace MatchPulse;

/// <summary>
/// Fallback when winget cannot install ffmpeg: downloads the Gyan "essentials" build (the one winget installs as
/// Gyan.FFmpeg), checks it against its published SHA-256 and puts <c>ffmpeg.exe</c> into <see cref="Folder"/>.
/// </summary>
public static class FfmpegDownload
{
    public const string ZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    // The zip is about 100 MB: the default timeout of 100 s is too short on a slow line.
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    /// <summary>Where the downloaded ffmpeg.exe lives: <c>%LOCALAPPDATA%\MatchPulse\ffmpeg</c>.</summary>
    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MatchPulse", "ffmpeg");

    /// <summary>The downloaded ffmpeg.exe, or null when there is none.</summary>
    public static string? Find(string? folder = null)
    {
        var exe = Path.Combine(folder ?? Folder, "ffmpeg.exe");
        return File.Exists(exe) ? exe : null;
    }

    /// <summary>Downloads <paramref name="url"/> and <c>{url}.sha256</c>, checks the hash and extracts the zip's
    /// <c>bin/ffmpeg.exe</c> into <paramref name="folder"/>; returns its path. Throws when any step fails, and then
    /// leaves no ffmpeg.exe behind that was not there before.</summary>
    public static async Task<string> DownloadAsync(string? folder = null, string url = ZipUrl, HttpClient? http = null, CancellationToken ct = default)
    {
        http ??= Http;
        folder ??= Folder;
        var expected = (await http.GetStringAsync(url + ".sha256", ct)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant()
            ?? throw new InvalidDataException("ffmpeg download: the SHA-256 file is empty.");
        Directory.CreateDirectory(folder);
        var zip = Path.Combine(folder, "download.zip");
        var part = Path.Combine(folder, "ffmpeg.exe.part");
        try
        {
            await using (var source = await http.GetStreamAsync(url, ct))
            await using (var target = File.Create(zip))
                await source.CopyToAsync(target, ct);
            string actual;
            await using (var file = File.OpenRead(zip))
                actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            if (actual != expected) throw new InvalidDataException($"ffmpeg download: the SHA-256 does not match (expected {expected}, got {actual}).");
            using (var archive = ZipFile.OpenRead(zip))
            {
                var entry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("ffmpeg download: the zip has no bin/ffmpeg.exe.");
                entry.ExtractToFile(part, true);
            }
            var exe = Path.Combine(folder, "ffmpeg.exe");
            File.Move(part, exe, true);
            return exe;
        }
        finally
        {
            try { File.Delete(zip); } catch (IOException) { }
            try { File.Delete(part); } catch (IOException) { }
        }
    }
}
