using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MatchPulse;

/// <summary>What the release workflow publishes as <c>latest.json</c> next to each release's files.</summary>
public sealed record UpdateManifest(Version Version, string Installer, string Sha256);

/// <summary>The notes of one published release, as written on GitHub. <see cref="Body"/> is untrusted markdown.</summary>
public sealed record ReleaseNote(Version Version, string Name, string Body, string Url);

/// <summary>
/// Updates from the GitHub releases without the GitHub API: <c>releases/latest/download/latest.json</c> is a plain
/// file download (pre-releases are never "latest"). The installer is checked against the SHA-256 in the manifest.
/// Only the optional release notes come from the GitHub API (<paramref name="apiUrl"/>).
/// </summary>
public sealed class Updater(HttpClient http, Version current, string baseUrl = Updater.DefaultBaseUrl, string apiUrl = Updater.DefaultApiUrl)
{
    public const string DefaultBaseUrl = "https://github.com/Diddlik/matchpulse/releases";
    public const string DefaultApiUrl = "https://api.github.com/repos/Diddlik/matchpulse/releases";
    public const string AppId = "{6D3C1E52-8B0A-4C5E-9E3F-4B1F0C7A2D91}_is1"; // AppId in installer/MatchPulse.iss

    public Version Current => current;

    public static Version AppVersion => typeof(Updater).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    public string ReleasePage(Version version) => $"{baseUrl}/tag/v{version}";

    /// <summary>The supported version format, shared by <c>latest.json</c>, the download and tag links and the release notes:
    /// exactly three numbers (<c>1.2.3</c>), the form <see cref="AppVersion"/> has. Release tags are that version with a
    /// lowercase <c>v</c> (<c>v1.2.3</c>), as the release workflow and <see cref="DownloadAsync"/> use them.
    /// Other tags (<c>v1.2.3.4</c>, <c>v1.2.3-beta</c>, <c>nightly</c>) are not releases the updater knows.</summary>
    static readonly Regex VersionFormat = new(@"^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z", RegexOptions.CultureInvariant); // ASCII digits only, no trailing newline

    public static bool TryParseVersion(string? text, [NotNullWhen(true)] out Version? version)
    {
        version = text is not null && VersionFormat.IsMatch(text) ? Version.Parse(text) : null;
        return version is not null;
    }

    public static bool TryParseTag(string? tag, [NotNullWhen(true)] out Version? version)
    {
        version = null;
        return tag is not null && tag.StartsWith('v') && TryParseVersion(tag[1..], out version);
    }

    /// <summary>At most this many pages (of 100 releases) of release notes are read.</summary>
    const int MaxNotePages = 10;

    /// <summary>The newest release's manifest if it is newer than the running version, else null.</summary>
    public async Task<UpdateManifest?> CheckAsync(CancellationToken cancellationToken)
    {
        var json = JsonNode.Parse(await http.GetStringAsync($"{baseUrl}/latest/download/latest.json", cancellationToken))!;
        if (!TryParseVersion((string?)json["version"], out var version))
            throw new InvalidDataException($"latest.json has version \"{json["version"]}\", expected one like 1.2.3.");
        var manifest = new UpdateManifest(
            version,
            Path.GetFileName((string)json["installer"]!),
            ((string)json["sha256"]!).ToLowerInvariant());
        return manifest.Version > current ? manifest : null;
    }

    /// <summary>The notes of every published release newer than the running version up to <paramref name="latest"/>,
    /// newest first. Drafts, pre-releases and tags not like <c>v1.2.3</c> are skipped. Follows the API's
    /// <c>Link: rel="next"</c> pages (only to <c>apiUrl</c> itself) until a page holds no release newer than
    /// the running version; GitHub lists releases newest first.</summary>
    public async Task<IReadOnlyList<ReleaseNote>> ReleaseNotesAsync(Version latest, CancellationToken cancellationToken)
    {
        var notes = new List<ReleaseNote>();
        string? url = $"{apiUrl}?per_page=100";
        for (var page = 0; url is not null && page < MaxNotePages; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("MatchPulse-Updater"); // the GitHub API rejects requests without one
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var releases = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonArray
                ?? throw new InvalidDataException("Release notes are not a JSON array.");
            var newerOnPage = false;
            foreach (var release in releases)
            {
                if (release is not JsonObject r) continue;
                if (Flag(r, "draft") || Flag(r, "prerelease")) continue;
                var tag = Text(r, "tag_name");
                if (!TryParseTag(tag, out var version) || version <= current) continue;
                newerOnPage = true;
                if (version > latest) continue;
                // Own link from the original tag, not the API's html_url.
                notes.Add(new ReleaseNote(version, Text(r, "name") ?? tag!, Text(r, "body") ?? "", $"{baseUrl}/tag/{Uri.EscapeDataString(tag!)}"));
            }
            url = newerOnPage ? NextPage(response) : null;
        }
        notes.Sort((a, b) => b.Version.CompareTo(a.Version));
        return notes;
    }

    /// <summary>The <c>rel="next"</c> URL of a GitHub API answer, if it stays on <c>apiUrl</c> (the header is not trusted).</summary>
    string? NextPage(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var links)) return null;
        foreach (var link in links.SelectMany(l => l.Split(',')))
        {
            var match = Regex.Match(link, @"^\s*<([^>]+)>\s*;\s*rel=""next""\s*$");
            if (match.Success && match.Groups[1].Value.StartsWith(apiUrl + "?", StringComparison.Ordinal)) return match.Groups[1].Value;
        }
        return null;
    }

    static bool Flag(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Downloads the installer to <paramref name="folder"/> and checks its SHA-256; throws on a mismatch.</summary>
    public async Task<string> DownloadAsync(UpdateManifest manifest, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, manifest.Installer);
        await using (var source = await http.GetStreamAsync($"{baseUrl}/download/v{manifest.Version}/{manifest.Installer}", cancellationToken))
        await using (var file = File.Create(path))
            await source.CopyToAsync(file, cancellationToken);
        string hash;
        await using (var file = File.OpenRead(path))
            hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
        if (hash != manifest.Sha256)
        {
            File.Delete(path);
            throw new InvalidDataException($"Update {manifest.Installer} has SHA-256 {hash}, expected {manifest.Sha256}; not installed.");
        }
        return path;
    }

    /// <summary>True when this copy was installed by the installer (not a portable copy), so it can update itself.</summary>
    public static bool IsInstalled() => InstalledFor() is not null;

    /// <summary>"user" or "all" for the installation this copy runs from, null for a portable copy.</summary>
    static string? InstalledFor()
    {
        foreach (var (root, scope) in new[] { (Registry.CurrentUser, "user"), (Registry.LocalMachine, "all") })
        {
            using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{AppId}");
            if (key?.GetValue("InstallLocation") is string location
                && Path.GetFullPath(location).TrimEnd('\\').Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return scope;
        }
        return null;
    }

    /// <summary>Starts the installer silently; it closes MatchPulse, installs over it and starts it again in the tray.
    /// An installation for all users (Program Files) is updated for all users again, which asks once for admin rights (UAC).</summary>
    public static void StartInstaller(string installer)
    {
        var allUsers = InstalledFor() == "all";
        Process.Start(new ProcessStartInfo(installer, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /relaunch=1 {(allUsers ? "/ALLUSERS" : "/CURRENTUSER")}")
        {
            UseShellExecute = allUsers, // lets Windows show the UAC prompt
            Verb = allUsers ? "runas" : "",
        });
    }
}
