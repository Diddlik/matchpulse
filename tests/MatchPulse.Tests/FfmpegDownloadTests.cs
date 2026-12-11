using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MatchPulse;
using Xunit;

namespace MatchPulse.Tests;

public sealed class FfmpegDownloadTests : IDisposable
{
    const string Url = "https://example.test/ffmpeg.zip";
    readonly string _folder = Directory.CreateTempSubdirectory("MatchPulse-ffdl-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    sealed class Server(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(files.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    static byte[] Zip(string entryName, string content)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(archive.CreateEntry(entryName).Open()))
            writer.Write(content);
        return stream.ToArray();
    }

    static HttpClient Http(byte[] zip, string? sha256 = null) => new(new Server(new()
    {
        [Url] = zip,
        [Url + ".sha256"] = Encoding.ASCII.GetBytes((sha256 ?? Convert.ToHexStringLower(SHA256.HashData(zip))) + "\n"),
    }));

    [Fact]
    public async Task Extracts_ffmpeg_exe_from_the_zip_when_the_hash_matches()
    {
        var zip = Zip("ffmpeg-8.0-essentials_build/bin/ffmpeg.exe", "the program");

        var exe = await FfmpegDownload.DownloadAsync(_folder, Url, Http(zip));

        Assert.Equal(Path.Combine(_folder, "ffmpeg.exe"), exe);
        Assert.Equal("the program", File.ReadAllText(exe));
        Assert.Equal(exe, FfmpegDownload.Find(_folder));
        Assert.Equal(["ffmpeg.exe"], Directory.GetFiles(_folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_wrong_hash_leaves_no_ffmpeg_behind()
    {
        var zip = Zip("x/bin/ffmpeg.exe", "tampered");

        var e = await Assert.ThrowsAsync<InvalidDataException>(() => FfmpegDownload.DownloadAsync(_folder, Url, Http(zip, new string('0', 64))));

        Assert.Contains("SHA-256", e.Message);
        Assert.Null(FfmpegDownload.Find(_folder));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task A_zip_without_ffmpeg_exe_fails()
    {
        var zip = Zip("x/bin/ffprobe.exe", "not it");

        await Assert.ThrowsAsync<InvalidDataException>(() => FfmpegDownload.DownloadAsync(_folder, Url, Http(zip)));

        Assert.Null(FfmpegDownload.Find(_folder));
    }
}
