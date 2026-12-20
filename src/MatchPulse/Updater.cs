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

/// <summary>The release notes found for an update. <see cref="Complete"/> is false when not every page of releases
/// could be read (page limit, a later page failed or pointed elsewhere, or no notes source), so some notes may be missing.</summary>
public sealed record Changelog(IReadOnlyList<ReleaseNote> Notes, bool Complete)
{
    public static readonly Changelog None = new([], false);
}

/// <summary>
/// Updates from the GitHub releases without the GitHub API: <c>releases/latest/download/latest.json</c> is a plain
/// file download (pre-releases are never "latest"). The installer is checked against the SHA-256 in the manifest.
/// Only the optional release notes come from the GitHub API (<paramref name="apiUrl"/>). Without an explicit
/// <paramref name="apiUrl"/> it belongs to <paramref name="baseUrl"/>: <c>https://github.com/{owner}/{repo}/releases</c>
/// reads the notes of that same repository, any other release site (a test site) has no notes source, so notes
/// of another repository are never shown next to its updates.
/// </summary>
public sealed class Updater(HttpClient http, Version current, string baseUrl = Updater.DefaultBaseUrl, string? apiUrl = null)
{
    public const string DefaultBaseUrl = "https://github.com/Diddlik/matchpulse/releases";
    public const string DefaultApiUrl = "https://api.github.com/repos/Diddlik/matchpulse/releases";
    public const string AppId = "{6D3C1E52-8B0A-4C5E-9E3F-4B1F0C7A2D91}_is1"; // AppId in installer/MatchPulse.iss

    readonly Uri? _api = NotesSource(apiUrl ?? ApiUrlFor(baseUrl));
    long _repositoryId; // GitHub's numeric id of the notes repository (0: not read yet), read once when a next page uses it

    public Version Current => current;

    /// <summary>False for a release site without a notes source (see the class summary).</summary>
    public bool HasReleaseNotes => _api is not null;

    public static Version AppVersion => typeof(Updater).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    public string ReleasePage(Version version) => $"{baseUrl}/tag/v{version}";

    /// <summary>The GitHub API releases URL of a <c>https://github.com/{owner}/{repo}/releases</c> release site, else null.</summary>
    public static string? ApiUrlFor(string baseUrl)
    {
        var match = Regex.Match(baseUrl, @"^https://github\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/releases/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? $"https://api.github.com/repos/{match.Groups[1].Value}/{match.Groups[2].Value}/releases" : null;
    }

    static Uri? NotesSource(string? url) =>
        url is not null && Uri.TryCreate(url.TrimEnd('/'), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Query == "" && uri.Fragment == "" && uri.UserInfo == "" ? uri : null;

    /// <summary>Release tags are <c>v</c> and the version the release workflow writes to <c>latest.json</c> (<c>v1.2.3</c>).
    /// Only tags that are such a version (2 to 4 numbers, as <see cref="Version"/> reads them) are releases the updater
    /// knows; <c>v1.2.3-beta</c>, <c>V1.2.3</c> or <c>nightly</c> are not.</summary>
    static readonly Regex TagFormat = new(@"^v[0-9]+(\.[0-9]+){1,3}\z", RegexOptions.CultureInvariant); // ASCII digits only, no trailing newline

    public static bool TryParseTag(string? tag, [NotNullWhen(true)] out Version? version)
    {
        version = null;
        return tag is not null && TagFormat.IsMatch(tag) && Version.TryParse(tag[1..], out version);
    }

    /// <summary>At most this many pages (of 100 releases) of release notes are read.</summary>
    public const int MaxNotePages = 10;

    /// <summary>The newest release's manifest if it is newer than the running version, else null.</summary>
    public async Task<UpdateManifest?> CheckAsync(CancellationToken cancellationToken)
    {
        var json = JsonNode.Parse(await http.GetStringAsync($"{baseUrl}/latest/download/latest.json", cancellationToken))!;
        var manifest = new UpdateManifest(
            Version.Parse((string)json["version"]!),
            Path.GetFileName((string)json["installer"]!),
            ((string)json["sha256"]!).ToLowerInvariant());
        return manifest.Version > current ? manifest : null;
    }

    /// <summary>The notes of every published release newer than the running version up to <paramref name="latest"/>,
    /// newest first. Drafts, pre-releases and tags not like <c>v1.2.3</c> are skipped. GitHub lists releases by creation
    /// date, so a later maintenance release can stand before older matching ones: every <c>Link: rel="next"</c> page of
    /// the same repository is read, up to <see cref="MaxNotePages"/>. Throws when the first page fails; a later page that
    /// fails (e.g. the rate limit), the page limit or a next link elsewhere give the notes so far as incomplete.</summary>
    public Task<Changelog> ReleaseNotesAsync(Version latest, CancellationToken cancellationToken) =>
        ReleaseNotesAsync(current, latest, cancellationToken);

    internal async Task<Changelog> ReleaseNotesAsync(Version previous, Version latest, CancellationToken cancellationToken)
    {
        if (_api is null) return Changelog.None;
        var notes = new List<ReleaseNote>();
        Uri? url = new($"{_api}?per_page=100");
        var complete = true;
        for (var page = 0; url is not null; page++)
        {
            if (page == MaxNotePages) { complete = false; break; }
            JsonArray releases;
            Uri? next;
            try
            {
                using var response = await GetAsync(url, cancellationToken);
                response.EnsureSuccessStatusCode();
                releases = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) as JsonArray
                    ?? throw new InvalidDataException("Release notes are not a JSON array.");
                next = NextLink(response);
            }
            catch (Exception) when (page > 0 && !cancellationToken.IsCancellationRequested)
            {
                complete = false;
                break;
            }
            foreach (var release in releases)
            {
                if (release is not JsonObject r) continue;
                if (Flag(r, "draft") || Flag(r, "prerelease")) continue;
                var tag = Text(r, "tag_name");
                if (!TryParseTag(tag, out var version) || version <= previous || version > latest) continue;
                // Own link from the original tag, not the API's html_url.
                notes.Add(new ReleaseNote(version, Text(r, "name") ?? tag!, Text(r, "body") ?? "", $"{baseUrl}/tag/{Uri.EscapeDataString(tag!)}"));
            }
            url = null;
            if (next is not null)
            {
                bool same;
                try { same = await IsSameRepositoryAsync(next, cancellationToken); }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { same = false; } // repository not readable
                if (same) url = next;
                else complete = false;
            }
        }
        notes.Sort((a, b) => b.Version.CompareTo(a.Version));
        return new Changelog(notes, complete);
    }

    async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("MatchPulse-Updater"); // the GitHub API rejects requests without one
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        return await http.SendAsync(request, cancellationToken);
    }

    /// <summary>The <c>rel="next"</c> URL of a GitHub API answer, if any.</summary>
    static Uri? NextLink(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Link", out var links)) return null;
        foreach (var link in links.SelectMany(l => l.Split(',')))
        {
            var match = Regex.Match(link, @"^\s*<([^>]+)>\s*;\s*rel=""next""\s*$");
            if (match.Success) return Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var uri) ? uri : null;
        }
        return null;
    }

    /// <summary>The header is not trusted: a next page must be on the notes host (https, no other port or user) and
    /// list the releases of the same repository, either by its name (<c>/repos/{owner}/{repo}/releases</c>) or by the
    /// numeric path GitHub's own links use (<c>/repositories/{id}/releases</c>), whose id is checked against the repository.</summary>
    async Task<bool> IsSameRepositoryAsync(Uri next, CancellationToken cancellationToken)
    {
        if (next.Scheme != _api!.Scheme || !string.Equals(next.Host, _api.Host, StringComparison.OrdinalIgnoreCase)
            || next.Port != _api.Port || next.UserInfo != "" || next.Fragment != "")
            return false;
        var path = next.AbsolutePath.TrimEnd('/');
        if (string.Equals(path, _api.AbsolutePath, StringComparison.OrdinalIgnoreCase)) return true;
        var numeric = Regex.Match(path, @"^/repositories/([0-9]{1,18})/releases\z", RegexOptions.CultureInvariant);
        if (!numeric.Success || !_api.AbsolutePath.EndsWith("/releases", StringComparison.Ordinal)) return false;
        return long.Parse(numeric.Groups[1].Value) == await RepositoryIdAsync(cancellationToken);
    }

    /// <summary>The numeric id from <c>/repos/{owner}/{repo}</c>; one extra request, only when a next page needs it.</summary>
    async Task<long?> RepositoryIdAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Read(ref _repositoryId) is var known and > 0) return known;
        var repo = new Uri(_api!, _api!.AbsolutePath[..^"/releases".Length]);
        using var response = await GetAsync(repo, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) is JsonObject o
            && o["id"] is JsonValue v && v.TryGetValue<long>(out var id) && id > 0)
        {
            Interlocked.Exchange(ref _repositoryId, id);
            return id;
        }
        return null;
    }

    static bool Flag(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Downloads the installer into a new, randomly named folder below <paramref name="folder"/> (one per attempt,
    /// so its path cannot be prepared in advance; older attempts are removed) and checks its SHA-256; throws on a mismatch.
    /// Start it only while holding <see cref="OpenVerified"/>, which checks it again and keeps it from being replaced.</summary>
    public async Task<string> DownloadAsync(UpdateManifest manifest, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.GetDirectories(folder))
        {
            try { Directory.Delete(old, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still in use: removed next time
        }
        var attempt = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(attempt, manifest.Installer);
        try
        {
            await using (var source = await http.GetStreamAsync($"{baseUrl}/download/v{manifest.Version}/{manifest.Installer}", cancellationToken))
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await source.CopyToAsync(file, cancellationToken);
            using (OpenVerified(path, manifest.Sha256)) { }
            return path;
        }
        catch
        {
            try { Directory.Delete(attempt, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Opens the downloaded installer so that it can be read and started but neither written, renamed nor deleted
    /// while the returned stream is open, and checks its SHA-256 through that handle; throws on a mismatch. Holding it while
    /// the installer starts binds the checked file to the started one.</summary>
    public static FileStream OpenVerified(string path, string sha256)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(file));
            if (hash != sha256)
                throw new InvalidDataException($"Update {Path.GetFileName(path)} has SHA-256 {hash}, expected {sha256}; not installed.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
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
