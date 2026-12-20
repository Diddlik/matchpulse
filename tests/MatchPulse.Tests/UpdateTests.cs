using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatchPulse.Tests;

// Auto-update against an in-memory release site: latest.json and the installer.
public sealed class UpdateTests : IDisposable
{
    const string Base = "https://example.test/releases";
    static readonly byte[] Installer = Encoding.UTF8.GetBytes("installer bytes");
    readonly string _folder = Path.Combine(Path.GetTempPath(), "mp-update-" + Guid.NewGuid().ToString("N"));
    readonly Releases _site = new();
    Config _config = new([]);
    bool _gameRunning, _installed = true;
    readonly List<string> _installs = [];

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    const string Api = "https://api.example.test/repos/x/releases";
    const string FirstPage = Api + "?per_page=100";

    Updater Updater(string current = "0.1.0") => new(new HttpClient(_site), Version.Parse(current), Base, Api);

    UpdateService Service(TimeSpan? notesTimeout = null, Func<bool>? gameRunning = null) =>
        new(Updater(), () => _config, gameRunning ?? (() => _gameRunning), () => _installed, _installs.Add, _folder, NullLogger.Instance, notesTimeout);

    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // The offer the settings page shows and sends back with "installUpdate".
    static long Offer(UpdateService updates) => (long)updates.State()["offer"]!;

    // The settings' Install button for what the page shows now.
    static Task InstallShown(UpdateService updates) => updates.InstallAsync(Offer(updates));

    [Fact]
    public async Task Newer_release_is_found_from_latest_json()
    {
        _site.Latest("0.2.0", Sha(Installer));

        var manifest = await Updater().CheckAsync(default);

        Assert.Equal(new UpdateManifest(new Version(0, 2, 0), "MatchPulse-Setup-0.2.0.exe", Sha(Installer)), manifest);
        Assert.Equal($"{Base}/latest/download/latest.json", _site.Requested[0]);
    }

    [Fact]
    public async Task Same_or_older_release_is_no_update()
    {
        _site.Latest("0.2.0", Sha(Installer));

        Assert.Null(await Updater("0.2.0").CheckAsync(default));
        Assert.Null(await Updater("0.3.1").CheckAsync(default));
    }

    [Fact]
    public async Task Installer_with_a_wrong_checksum_is_rejected_and_deleted()
    {
        _site.Latest("0.2.0", Sha(Encoding.UTF8.GetBytes("something else")));
        var updater = Updater();
        var manifest = (await updater.CheckAsync(default))!;

        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(manifest, _folder, default));
        Assert.Empty(Directory.GetFiles(_folder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Each_download_gets_a_new_folder_and_the_verified_installer_cannot_be_replaced_while_held()
    {
        _site.Latest("0.2.0", Sha(Installer));
        var updater = Updater();
        var manifest = (await updater.CheckAsync(default))!;

        var first = await updater.DownloadAsync(manifest, _folder, default);
        var second = await updater.DownloadAsync(manifest, _folder, default);

        Assert.NotEqual(Path.GetDirectoryName(first), Path.GetDirectoryName(second));
        Assert.False(File.Exists(first)); // the older attempt is removed
        using (MatchPulse.Updater.OpenVerified(second, manifest.Sha256))
        {
            Assert.Equal(Installer, File.ReadAllBytes(second)); // can still be read (and so started)
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(second, "replaced"));
            Assert.ThrowsAny<IOException>(() => File.Move(second, second + ".old"));
        }
        File.WriteAllText(second, "replaced");
        Assert.Throws<InvalidDataException>(() => MatchPulse.Updater.OpenVerified(second, manifest.Sha256).Dispose());
    }

    [Fact]
    public async Task Auto_install_waits_until_the_game_is_closed()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _gameRunning = true;
        _config = _config with { AutoInstallUpdates = true };
        var updates = Service();

        await updates.CheckAsync();
        Assert.Equal("waitingForGame", (string?)updates.State()["status"]);
        Assert.Empty(_installs);

        _gameRunning = false;
        await updates.Tick();

        var installer = Assert.Single(_installs);
        Assert.Equal(Installer, File.ReadAllBytes(installer));
        Assert.Equal($"{Base}/download/v0.2.0/MatchPulse-Setup-0.2.0.exe", _site.Requested[^1]);
        Assert.Equal("installing", (string?)updates.State()["status"]);
    }

    [Fact]
    public async Task Without_auto_install_the_update_is_only_offered_until_the_Player_installs_it()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _config = _config with { AutoInstallUpdates = false };
        var updates = Service();

        await updates.CheckAsync();
        Assert.Equal(("available", "0.2.0"), ((string?)updates.State()["status"], (string?)updates.State()["latest"]));
        Assert.Empty(_installs);

        await InstallShown(updates);
        Assert.Single(_installs);
    }

    [Fact]
    public async Task Portable_copy_never_installs()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _installed = false;
        var updates = Service();

        await updates.CheckAsync();
        await InstallShown(updates);

        Assert.Empty(_installs);
        Assert.False((bool)updates.State()["installable"]!);
        Assert.Equal($"{Base}/tag/v0.2.0", (string?)updates.State()["releaseUrl"]);
    }

    [Fact]
    public async Task Failed_check_is_reported_and_the_daily_check_is_off_when_disabled()
    {
        var updates = Service(); // no latest.json: 404
        await updates.CheckAsync();
        Assert.Equal("error", (string?)updates.State()["status"]);

        _config = _config with { CheckForUpdates = false };
        _site.Requested.Clear();
        await Service().Tick();
        Assert.Empty(_site.Requested);
    }

    const string NotesJson = """
        [
          { "tag_name": "v0.4.0", "name": "0.4.0", "body": "future", "draft": false, "prerelease": false },
          { "tag_name": "v0.3.0-beta", "name": "beta", "body": "pre", "draft": false, "prerelease": true },
          { "tag_name": "v0.2.5", "name": "draft", "body": "draft", "draft": true, "prerelease": false },
          { "tag_name": "v0.2.0", "name": "Two", "body": "**two**", "draft": false, "prerelease": false },
          { "tag_name": "v0.3.0", "name": "Three", "body": "three", "draft": false, "prerelease": false },
          { "tag_name": "nightly", "name": "nightly", "body": "x", "draft": false, "prerelease": false },
          { "tag_name": "v0.1.0", "name": "One", "body": "one", "draft": false, "prerelease": false }
        ]
        """;

    [Fact]
    public async Task Release_notes_cover_only_the_versions_between_current_and_latest_newest_first()
    {
        _site.Notes = NotesJson;

        var (notes, complete) = await Updater("0.1.0").ReleaseNotesAsync(new Version(0, 3, 0), default);

        Assert.Equal(new[] { "0.3.0", "0.2.0" }, notes.Select(n => n.Version.ToString()));
        Assert.Equal(new ReleaseNote(new Version(0, 2, 0), "Two", "**two**", $"{Base}/tag/v0.2.0"), notes[1]);
        Assert.True(complete);
    }

    [Fact]
    public async Task State_contains_the_changelog_of_the_found_update()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = NotesJson;
        var updates = Service();

        await updates.CheckAsync();

        var changelog = updates.State()["changelog"]!.AsArray();
        Assert.Equal(new string?[] { "0.3.0", "0.2.0" }, changelog.Select(n => (string?)n!["version"]));
        Assert.Equal("three", (string?)changelog[0]!["body"]);
        Assert.Equal($"{Base}/tag/v0.3.0", (string?)changelog[0]!["url"]);
        Assert.True((bool)updates.State()["changelogComplete"]!);
    }

    [Fact]
    public async Task Installed_update_notes_cover_the_range_from_the_previous_version_to_the_running_version()
    {
        _site.Notes = NotesJson;
        var updater = Updater("0.3.0");

        var notes = await updater.ReleaseNotesAsync(new Version(0, 1, 0), updater.Current, default);

        Assert.Equal(new[] { "0.3.0", "0.2.0" }, notes.Notes.Select(n => n.Version.ToString()));
    }

    [Theory]
    [InlineData(null)] // 404
    [InlineData("{ not json")]
    [InlineData("""{ "message": "API rate limit exceeded" }""")]
    public async Task Failed_release_notes_do_not_stop_the_check_or_the_install(string? notes)
    {
        _site.Latest("0.2.0", Sha(Installer));
        _site.Notes = notes;
        var updates = Service();

        await updates.CheckAsync();
        Assert.Equal(("available", "0.2.0"), ((string?)updates.State()["status"], (string?)updates.State()["latest"]));
        Assert.Empty(updates.State()["changelog"]!.AsArray());

        await InstallShown(updates);
        Assert.Single(_installs);
    }

    [Fact]
    public async Task Changelog_is_empty_when_up_to_date()
    {
        _site.Latest("0.1.0", Sha(Installer));
        _site.Notes = NotesJson;
        var updates = Service();

        await updates.CheckAsync();

        Assert.Equal("upToDate", (string?)updates.State()["status"]);
        Assert.Empty(updates.State()["changelog"]!.AsArray());
        Assert.DoesNotContain(_site.Requested, url => url.StartsWith(Api));
    }

    [Fact]
    public void Updates_are_not_installed_silently_by_default() => Assert.False(new Config([]).AutoInstallUpdates);

    [Fact]
    public async Task Release_notes_follow_the_next_pages_but_never_leave_the_api()
    {
        const string page2 = FirstPage + "&page=2";
        _site.Notes = """[ { "tag_name": "v0.5.0", "body": "five" }, { "tag_name": "v0.4.0", "body": "four" } ]""";
        _site.NotesLink = $"""<{page2}>; rel="next", <{page2}>; rel="last" """;
        _site.Pages[page2] = ("""[ { "tag_name": "v0.3.0", "body": "three" }, { "tag_name": "v0.2.0", "body": "two" } ]""",
            """<https://elsewhere.test/repos/x/releases?page=3>; rel="next" """);

        var (notes, complete) = await Updater("0.1.0").ReleaseNotesAsync(new Version(0, 4, 0), default);

        Assert.Equal(new[] { "0.4.0", "0.3.0", "0.2.0" }, notes.Select(n => n.Version.ToString()));
        Assert.Equal("v0.4.0", notes[0].Name); // no name: the tag
        Assert.Equal(new[] { FirstPage, page2 }, _site.Requested);
        Assert.False(complete); // the foreign next page was not read
    }

    const string Page2ById = "https://api.example.test/repositories/42/releases?per_page=100&page=2";

    [Fact]
    public async Task Release_notes_read_a_matching_page_behind_a_page_without_matches()
    {
        // GitHub lists by creation date: a later maintenance release and pre-releases fill the first page.
        _site.Notes = """
            [ { "tag_name": "v0.1.1", "body": "patch of the running version" },
              { "tag_name": "v0.9.0", "body": "newer than offered" },
              { "tag_name": "v0.3.0-rc1", "body": "rc", "prerelease": true } ]
            """;
        _site.NotesLink = $"""<{Page2ById}>; rel="next" """; // GitHub's own links use the numeric repository path
        _site.Pages["https://api.example.test/repos/x"] = ("""{ "id": 42, "full_name": "x" }""", null);
        _site.Pages[Page2ById] = ("""[ { "tag_name": "v0.3.0", "body": "three" } ]""", null);

        var (notes, complete) = await Updater("0.1.1").ReleaseNotesAsync(new Version(0, 3, 0), default);

        Assert.Equal("three", Assert.Single(notes).Body);
        Assert.True(complete);
    }

    [Theory]
    [InlineData("https://api.example.test/repositories/43/releases?page=2")] // another repository
    [InlineData("https://api.elsewhere.test/repositories/42/releases?page=2")] // another host
    [InlineData("https://api.elsewhere.test/repos/x/releases?page=2")]
    [InlineData("http://api.example.test/repos/x/releases?page=2")] // not https
    [InlineData("https://api.example.test:8443/repos/x/releases?page=2")]
    [InlineData("https://user@api.example.test/repos/x/releases?page=2")]
    [InlineData("https://api.example.test/repos/y/releases?page=2")]
    public async Task Release_notes_never_follow_a_next_page_of_another_repository(string next)
    {
        _site.Notes = """[ { "tag_name": "v0.2.0", "body": "two" } ]""";
        _site.NotesLink = $"""<{next}>; rel="next" """;
        _site.Pages["https://api.example.test/repos/x"] = ("""{ "id": 42 }""", null);
        _site.Pages[next] = ("""[ { "tag_name": "v0.3.0", "body": "foreign" } ]""", null);

        var (notes, complete) = await Updater("0.1.0").ReleaseNotesAsync(new Version(0, 3, 0), default);

        Assert.Equal("two", Assert.Single(notes).Body);
        Assert.False(complete);
        Assert.DoesNotContain(next, _site.Requested);
    }

    [Fact]
    public async Task Release_notes_beyond_the_page_limit_are_incomplete_but_the_update_stays_available()
    {
        _site.Latest("0.3.0", Sha(Installer));
        for (var page = 1; page <= MatchPulse.Updater.MaxNotePages + 1; page++)
        {
            var url = page == 1 ? FirstPage : $"{FirstPage}&page={page}";
            _site.Pages[url] = (page == 1 ? """[ { "tag_name": "v0.3.0", "body": "three" } ]""" : "[]", $"""<{FirstPage}&page={page + 1}>; rel="next" """);
        }
        var updates = Service();

        await updates.CheckAsync();

        Assert.Equal(MatchPulse.Updater.MaxNotePages, _site.Requested.Count(u => u.StartsWith(Api)));
        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Single(updates.State()["changelog"]!.AsArray());
        Assert.False((bool)updates.State()["changelogComplete"]!);
        await InstallShown(updates);
        Assert.Single(_installs);
    }

    [Fact]
    public async Task Rate_limit_on_a_later_page_keeps_the_notes_so_far_as_incomplete()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = """[ { "tag_name": "v0.3.0", "body": "three" } ]""";
        _site.NotesLink = $"""<{FirstPage}&page=2>; rel="next" """;
        _site.Pages[$"{FirstPage}&page=2"] = ("""[ { "tag_name": "v0.2.0", "body": "two" } ]""", null);
        _site.LimitedPages.Add($"{FirstPage}&page=2");
        var updates = Service();

        await updates.CheckAsync();

        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Equal("three", (string?)Assert.Single(updates.State()["changelog"]!.AsArray())!["body"]);
        Assert.False((bool)updates.State()["changelogComplete"]!);
    }

    [Fact]
    public async Task Overlapping_checks_keep_the_notes_of_the_newer_check_for_the_same_version()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = """[ { "tag_name": "v0.3.0", "body": "old text" } ]""";
        var gate = _site.NotesGate = new();
        var updates = Service();

        var first = updates.CheckAsync();
        await Until(() => { lock (_site.Requested) return _site.Requested.Contains(FirstPage); });
        _site.NotesGate = null;
        _site.Notes = """[ { "tag_name": "v0.3.0", "body": "edited text" } ]""";
        await updates.CheckAsync(); // same version, newer notes, answers first
        gate.SetResult(); // the older check answers last
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("edited text", (string?)Assert.Single(updates.State()["changelog"]!.AsArray())!["body"]);
    }

    const string ProductionFirstPage = MatchPulse.Updater.DefaultApiUrl + "?per_page=100";

    [Fact]
    public async Task Test_release_site_shows_no_release_notes_of_the_production_repository()
    {
        // MATCHPULSE_UPDATE_URL: the same version number exists on the test site and in the production repository.
        _site.Latest("0.2.0", Sha(Installer));
        _site.Pages[ProductionFirstPage] = ("""[ { "tag_name": "v0.2.0", "body": "production notes" } ]""", null);
        var updater = new Updater(new HttpClient(_site), new Version(0, 1, 0), Base);
        var updates = new UpdateService(updater, () => _config, () => _gameRunning, () => _installed, _installs.Add, _folder, NullLogger.Instance);

        await updates.CheckAsync();

        Assert.False(updater.HasReleaseNotes);
        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Empty(updates.State()["changelog"]!.AsArray());
        Assert.DoesNotContain(_site.Requested, u => u.StartsWith("https://api."));
    }

    [Fact]
    public async Task GitHub_release_site_reads_the_notes_of_its_own_repository()
    {
        const string fork = "https://github.com/someone/fork/releases";
        _site.Pages[ProductionFirstPage] = ("""[ { "tag_name": "v0.2.0", "body": "production notes" } ]""", null);
        _site.Pages["https://api.github.com/repos/someone/fork/releases?per_page=100"] = ("""[ { "tag_name": "v0.2.0", "body": "fork notes" } ]""", null);

        var (notes, _) = await new Updater(new HttpClient(_site), new Version(0, 1, 0), fork).ReleaseNotesAsync(new Version(0, 2, 0), default);

        var note = Assert.Single(notes);
        Assert.Equal(("fork notes", $"{fork}/tag/v0.2.0"), (note.Body, note.Url));
        Assert.Equal(MatchPulse.Updater.DefaultApiUrl, MatchPulse.Updater.ApiUrlFor(MatchPulse.Updater.DefaultBaseUrl));
    }

    [Theory]
    [InlineData("v0.2.0-beta")]
    [InlineData("nightly")]
    [InlineData("V0.2.0")]
    [InlineData("v 0.2.0")]
    [InlineData("v0.2.0 ")]
    [InlineData("v99999999999.0.0")]
    public async Task Release_notes_skip_tags_not_like_v1_2_3(string tag)
    {
        _site.Notes = $$"""[ { "tag_name": "{{tag}}", "body": "x" }, { "tag_name": "v0.2.0", "body": "two" } ]""";

        var note = Assert.Single((await Updater("0.1.0").ReleaseNotesAsync(new Version(0, 3, 0), default)).Notes);
        Assert.Equal("v0.2.0", note.Name);
    }

    [Fact]
    public async Task Release_note_links_use_the_original_tag()
    {
        _site.Notes = """[ { "tag_name": "v0.02.0", "name": "Two", "body": "two" } ]""";

        var note = Assert.Single((await Updater("0.1.0").ReleaseNotesAsync(new Version(0, 3, 0), default)).Notes);
        Assert.Equal((new Version(0, 2, 0), $"{Base}/tag/v0.02.0"), (note.Version, note.Url));
    }

    [Fact]
    public async Task Release_notes_accept_every_version_the_manifest_accepts()
    {
        // The release workflow takes any v* tag; latest.json is read with Version.Parse (unchanged by this ticket).
        _site.Latest("0.2.0.1", Sha(Installer));
        _site.Notes = """[ { "tag_name": "v0.2.0.1", "body": "hotfix" } ]""";
        var updates = Service();

        await updates.CheckAsync();

        Assert.Equal("0.2.0.1", (string?)updates.State()["latest"]);
        Assert.Equal("hotfix", (string?)Assert.Single(updates.State()["changelog"]!.AsArray())!["body"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)] // GitHub's answer when the rate limit is used up
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Rate_limited_release_notes_do_not_stop_the_check_or_the_install(HttpStatusCode status)
    {
        _site.Latest("0.2.0", Sha(Installer));
        _site.Notes = NotesJson;
        _site.NotesStatus = status;
        var updates = Service();

        await updates.CheckAsync();
        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Empty(updates.State()["changelog"]!.AsArray());

        await InstallShown(updates);
        Assert.Single(_installs);
    }

    [Fact]
    public async Task Hanging_release_notes_give_up_after_their_timeout()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _site.Notes = NotesJson;
        _site.NotesGate = new(); // never answers
        var updates = Service(TimeSpan.FromMilliseconds(200));

        await updates.CheckAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Empty(updates.State()["changelog"]!.AsArray());
        await InstallShown(updates);
        Assert.Single(_installs);
    }

    [Fact]
    public async Task Update_is_offered_and_installable_while_the_release_notes_still_load()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = NotesJson;
        var gate = _site.NotesGate = new();
        var updates = Service();

        var check = updates.CheckAsync();
        await Until(() => (string?)updates.State()["status"] == "available");
        await InstallShown(updates); // not held back by the notes
        Assert.Single(_installs);
        Assert.False(check.IsCompleted);

        gate.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, updates.State()["changelog"]!.AsArray().Count);
    }

    [Fact]
    public async Task Late_release_notes_for_a_version_no_longer_offered_are_dropped()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _site.Notes = NotesJson;
        var gate = _site.NotesGate = new();
        var updates = Service();

        var first = updates.CheckAsync();
        await Until(() => (string?)updates.State()["status"] == "available");
        _site.NotesGate = null;
        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync(); // the service is free again while the first notes still load
        gate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("0.3.0", (string?)updates.State()["latest"]);
        Assert.Equal(new string?[] { "0.3.0", "0.2.0" }, updates.State()["changelog"]!.AsArray().Select(n => (string?)n!["version"]));
    }

    [Fact]
    public async Task Cancelled_check_frees_the_service_for_the_next_one()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _site.Notes = NotesJson;
        _site.LatestGate = new(); // latest.json hangs
        var updates = Service();
        using var cancel = new CancellationTokenSource();

        var check = updates.CheckAsync(cancel.Token);
        await Until(() => _site.Requested.Count > 0);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.Equal("idle", (string?)updates.State()["status"]);

        _site.LatestGate = null;
        await updates.CheckAsync();
        Assert.Equal("available", (string?)updates.State()["status"]);
        var note = Assert.Single(updates.State()["changelog"]!.AsArray()); // 0.1.0 < v <= 0.2.0: only v0.2.0
        Assert.Equal("0.2.0", (string?)note!["version"]);
    }

    [Fact]
    public async Task Cancelled_release_notes_load_again_with_the_next_check()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = NotesJson;
        _site.NotesGate = new();
        var updates = Service();
        using var cancel = new CancellationTokenSource();

        var check = updates.CheckAsync(cancel.Token);
        await Until(() => { lock (_site.Requested) return _site.Requested.Contains(FirstPage); });
        cancel.Cancel();
        await check.WaitAsync(TimeSpan.FromSeconds(10)); // the update itself was already found
        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Empty(updates.State()["changelog"]!.AsArray());

        _site.NotesGate = null;
        await updates.CheckAsync();
        Assert.Equal(2, updates.State()["changelog"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("""{ "webhooks": [] }""", false)] // a config saved before the switch existed
    [InlineData("""{ "webhooks": [], "autoInstallUpdates": true }""", true)] // the Player's earlier choice stays
    [InlineData("""{ "webhooks": [], "autoInstallUpdates": false }""", false)]
    public void Loaded_config_turns_silent_install_on_only_when_saved_so(string json, bool expected)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "config.json");
        File.WriteAllText(path, json);

        Assert.Equal(expected, Config.Load(path).AutoInstallUpdates);
    }

    UpdateService Prompting(List<UpdatePrompt> prompts)
    {
        var updates = Service();
        updates.PromptRequested += prompts.Add;
        return updates;
    }

    [Fact]
    public async Task Manual_check_requests_the_changelog_as_soon_as_the_notes_are_ready()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = NotesJson;
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.CheckAsync();

        var prompt = Assert.Single(prompts);
        Assert.True(updates.CanShow(prompt));
        Assert.Equal("three", prompt.Notes.Notes[0].Body);
    }

    [Fact]
    public async Task Changelog_prompt_waits_until_the_game_is_closed_and_comes_once()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = NotesJson;
        _gameRunning = true;
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick(); // the first tick runs the check
        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Empty(prompts);
        Assert.Empty(_installs);

        _gameRunning = false;
        await updates.Tick();
        await updates.Tick();

        var prompt = Assert.Single(prompts);
        Assert.Equal((new Version(0, 1, 0), new Version(0, 3, 0), $"{Base}/tag/v0.3.0"), (prompt.Current, prompt.Latest, prompt.ReleaseUrl));
        Assert.Equal(new[] { "0.3.0", "0.2.0" }, prompt.Notes.Notes.Select(n => n.Version.ToString()));
        Assert.True(prompt.Notes.Complete);
        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Later_keeps_the_prompt_away_until_a_newer_version()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick();
        updates.Later(Assert.Single(prompts));
        await updates.Tick();
        await updates.Tick();
        Assert.Single(prompts);

        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync();
        await updates.Tick();
        await updates.Tick();

        Assert.Equal(2, prompts.Count);
        Assert.Equal(new Version(0, 3, 0), prompts[^1].Latest);
        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Silent_install_shows_no_prompt_and_installs_after_the_game()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _config = _config with { AutoInstallUpdates = true };
        _gameRunning = true;
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick();
        Assert.Empty(_installs);
        _gameRunning = false;
        await updates.Tick();
        await updates.Tick();

        Assert.Empty(prompts);
        Assert.Single(_installs);
    }

    [Fact]
    public async Task Portable_copy_gets_no_prompt()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _installed = false;
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick();
        await updates.Tick();

        Assert.Empty(prompts);
        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Install_after_the_prompt_installs_the_verified_file_once()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick();
        await updates.InstallAsync(Assert.Single(prompts).Offer); // Install in the dialog
        await updates.Tick();

        var installer = Assert.Single(_installs);
        Assert.Equal(Installer, File.ReadAllBytes(installer));
        Assert.Single(prompts);
    }

    [Fact]
    public async Task Install_after_the_prompt_with_a_wrong_checksum_installs_nothing()
    {
        _site.Latest("0.2.0", Sha(Encoding.UTF8.GetBytes("something else")));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick();
        await InstallShown(updates);
        await updates.Tick();

        Assert.Single(prompts);
        Assert.Empty(_installs);
        Assert.Equal("error", (string?)updates.State()["status"]);

        await updates.CheckAsync(); // the same version found again: no second dialog
        await updates.Tick();
        Assert.Single(prompts);
        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Failed_install_from_the_prompt_does_not_bring_the_prompt_back_but_settings_can_retry()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick();
        _site.DownloadFails = true;
        await updates.InstallAsync(Assert.Single(prompts).Offer); // Install in the dialog; the download breaks off
        Assert.Equal("error", (string?)updates.State()["status"]);
        Assert.Empty(_installs);

        await updates.CheckAsync(); // "Check now" finds the same version again
        Assert.Equal("available", (string?)updates.State()["status"]);
        await updates.Tick();
        await updates.Tick();
        Assert.Single(prompts); // the Player already answered this version

        _site.DownloadFails = false;
        await InstallShown(updates); // the settings' Install button still tries again
        Assert.Equal(Installer, File.ReadAllBytes(Assert.Single(_installs)));
        Assert.Single(prompts);
    }

    [Fact]
    public async Task Failed_install_from_the_prompt_does_not_ask_again_for_a_corrected_manifest_of_the_same_version()
    {
        // The question is settled per version; the install consent stays bound to the offer it was given for.
        _site.Latest("0.2.0", Sha(Encoding.UTF8.GetBytes("something else"))); // a wrong SHA-256
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        await updates.Tick();
        var prompt = Assert.Single(prompts);
        Assert.True(updates.Show(prompt));
        await updates.InstallAsync(prompt.Offer); // Install in the dialog: the checksum fails
        Assert.Equal("error", (string?)updates.State()["status"]);
        Assert.Empty(_installs);

        _site.Latest("0.2.0", Sha(Installer)); // corrected SHA-256
        await updates.CheckAsync(); // "Check now"
        Assert.NotEqual(prompt.Offer, Offer(updates)); // a new offer ...
        await updates.Tick();
        await updates.Tick();
        Assert.Single(prompts); // ... but no second dialog for 0.2.0
        await updates.InstallAsync(prompt.Offer); // a late click for the old offer installs nothing
        Assert.Empty(_installs);

        _site.Latest("0.2.0", Sha(Installer), "MatchPulse-Setup-0.2.0-r2.exe"); // another installer name
        await updates.CheckAsync();
        await updates.Tick();
        Assert.Single(prompts);

        await InstallShown(updates); // the settings' Install button installs the offer of now
        Assert.Equal($"{Base}/download/v0.2.0/MatchPulse-Setup-0.2.0-r2.exe", _site.Requested[^1]);
        Assert.Equal(Installer, File.ReadAllBytes(Assert.Single(_installs)));
        Assert.Single(prompts);
    }

    [Fact]
    public async Task Game_started_during_the_download_holds_the_installer_until_it_closes_again()
    {
        _site.Latest("0.2.0", Sha(Installer));
        var updates = Service();
        await updates.CheckAsync();
        var gate = _site.DownloadGate = new();

        var install = InstallShown(updates);
        await Until(() => (string?)updates.State()["status"] == "downloading");
        _gameRunning = true;
        gate.SetResult();
        await install.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(_installs);
        Assert.Equal("waitingForGame", (string?)updates.State()["status"]);
        await updates.Tick();
        Assert.Empty(_installs);

        _gameRunning = false;
        await updates.Tick();
        Assert.Equal(Installer, File.ReadAllBytes(Assert.Single(_installs)));
    }

    [Fact]
    public async Task Install_from_a_dialog_for_an_older_version_never_installs_the_newer_one()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick(); // dialog for 0.2.0
        var old = Assert.Single(prompts);
        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync(); // "Check now" while that dialog is open

        Assert.False(updates.Offers(old.Offer)); // the tray withdraws the 0.2.0 dialog
        await updates.InstallAsync(old.Offer); // a click that came first
        Assert.Empty(_installs);

        await updates.Tick();
        Assert.Equal(new Version(0, 3, 0), prompts[^1].Latest);
        updates.Later(old); // a late answer of the old dialog
        updates.Deferred(old); // or its withdrawal
        await updates.Tick();
        Assert.Equal(2, prompts.Count); // 0.3.0 stays offered once

        await updates.InstallAsync(prompts[^1].Offer);
        Assert.Equal($"{Base}/download/v0.3.0/MatchPulse-Setup-0.3.0.exe", _site.Requested[^1]);
        Assert.Single(_installs);
    }

    [Fact]
    public async Task Dialog_not_shown_because_the_game_started_asks_again_after_the_game()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        Assert.Single(prompts);

        _gameRunning = true; // the tray finds the game before it shows the dialog
        Assert.False(updates.CanShow(prompts[0]));
        Assert.False(updates.Show(prompts[0])); // never shown: does not settle 0.2.0
        updates.Deferred(prompts[0]);
        await updates.Tick();
        Assert.Single(prompts);

        _gameRunning = false;
        await updates.Tick();
        Assert.Equal(2, prompts.Count);
        Assert.True(updates.Show(prompts[^1]));
        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Prompt_waits_for_release_notes_still_loading_after_a_manual_check()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = NotesJson;
        var gate = _site.NotesGate = new();
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);

        var check = updates.CheckAsync(); // "Check now"
        await Until(() => (string?)updates.State()["status"] == "available");
        await updates.Tick(); // the timer while the notes load
        Assert.Empty(prompts);

        gate.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        await updates.Tick();

        Assert.Equal(new[] { "0.3.0", "0.2.0" }, Assert.Single(prompts).Notes.Notes.Select(n => n.Version.ToString()));
    }

    [Fact]
    public async Task Prompt_comes_with_incomplete_notes_once_the_notes_time_out()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = NotesJson;
        _site.NotesGate = new(); // never answers
        List<UpdatePrompt> prompts = [];
        var updates = Service(TimeSpan.FromMilliseconds(200));
        updates.PromptRequested += prompts.Add;

        await updates.Tick().WaitAsync(TimeSpan.FromSeconds(10));

        var prompt = Assert.Single(prompts);
        Assert.Empty(prompt.Notes.Notes);
        Assert.False(prompt.Notes.Complete);
    }

    [Fact]
    public async Task Silent_switched_on_installs_an_update_already_offered()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        var prompt = Assert.Single(prompts);

        _config = _config with { AutoInstallUpdates = true };
        Assert.False(updates.Offers(prompt.Offer)); // the open dialog is withdrawn
        await updates.Tick();

        Assert.Single(_installs);
        Assert.Single(prompts);
    }

    [Fact]
    public async Task Silent_switched_off_drops_a_silent_install_waiting_for_the_game()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _config = _config with { AutoInstallUpdates = true };
        _gameRunning = true;
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        Assert.Equal("waitingForGame", (string?)updates.State()["status"]);

        _config = _config with { AutoInstallUpdates = false };
        _gameRunning = false;
        await updates.Tick();

        Assert.Empty(_installs);
        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Equal(new Version(0, 2, 0), Assert.Single(prompts).Latest); // asked instead
    }

    [Fact]
    public async Task Silent_switched_off_during_the_download_installs_nothing()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _config = _config with { AutoInstallUpdates = true };
        var gate = _site.DownloadGate = new();
        var updates = Service();

        var check = updates.CheckAsync();
        await Until(() => (string?)updates.State()["status"] == "downloading");
        _config = _config with { AutoInstallUpdates = false };
        gate.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(_installs);
        Assert.Equal("available", (string?)updates.State()["status"]);
    }

    [Fact]
    public async Task Install_from_the_settings_withdraws_the_offer_of_the_dialog()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _gameRunning = false;
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        var prompt = Assert.Single(prompts);
        Assert.True(updates.Offers(prompt.Offer));

        _gameRunning = true;
        await InstallShown(updates); // the settings' button while the dialog is open
        Assert.False(updates.Offers(prompt.Offer));
        await updates.InstallAsync(prompt.Offer); // the dialog's Install as well
        _gameRunning = false;
        await updates.Tick();

        Assert.Single(_installs);
    }

    [Fact]
    public async Task Install_confirmed_for_one_version_is_dropped_when_a_check_finds_another_while_the_game_runs()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick(); // dialog for 0.2.0

        _gameRunning = true; // the game starts before the download
        await updates.InstallAsync(Assert.Single(prompts).Offer); // Install in that dialog
        Assert.Equal("waitingForGame", (string?)updates.State()["status"]);

        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync(); // "Check now" (or the daily check) finds 0.3.0 while the game runs
        Assert.Equal("available", (string?)updates.State()["status"]);

        _gameRunning = false;
        await updates.Tick();

        Assert.Empty(_installs); // 0.3.0 was never confirmed
        Assert.DoesNotContain(_site.Requested, u => u.Contains("/download/v"));
        Assert.Equal(new Version(0, 3, 0), prompts[^1].Latest); // asked for instead
        Assert.Equal(2, prompts.Count);
    }

    [Fact]
    public async Task Install_wanted_from_the_settings_is_dropped_too_when_another_version_is_offered()
    {
        _site.Latest("0.2.0", Sha(Installer));
        _gameRunning = true;
        var updates = Service();
        await updates.CheckAsync();
        await InstallShown(updates); // the settings' button for 0.2.0

        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync();
        _gameRunning = false;
        await updates.Tick();

        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Game_started_while_the_installer_is_checked_again_holds_it_until_the_game_closes()
    {
        // The game "starts" as soon as the verified installer is held open, i.e. after the download and the second
        // SHA-256 check: the last look at the game must come after that, right before the installer starts.
        var startGame = true;
        bool InstallerHeld()
        {
            if (!Directory.Exists(_folder)) return false;
            foreach (var file in Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories))
            {
                try { using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { } }
                catch (IOException) { return true; }
            }
            return false;
        }
        _site.Latest("0.2.0", Sha(Installer));
        var updates = Service(gameRunning: () => _gameRunning || startGame && InstallerHeld());
        await updates.CheckAsync();

        await InstallShown(updates);

        Assert.Empty(_installs);
        Assert.Equal("waitingForGame", (string?)updates.State()["status"]);

        startGame = false; // the game closes again
        await updates.Tick();
        Assert.Equal(Installer, File.ReadAllBytes(Assert.Single(_installs)));
        Assert.Equal(2, _site.Requested.Count(u => u.Contains("/download/v"))); // fetched and checked again
    }

    [Fact]
    public async Task Later_is_kept_per_version_A_B_A()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        updates.Later(Assert.Single(prompts)); // A put off

        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync();
        await updates.Tick(); // B asks
        Assert.Equal(new Version(0, 3, 0), prompts[^1].Latest);
        updates.Deferred(prompts[^1]); // the dialog for B is withdrawn: does not undo the Later for A

        _site.Latest("0.2.0", Sha(Installer)); // the channel offers A again (B pulled)
        await updates.CheckAsync();
        await updates.Tick();
        await updates.Tick();
        Assert.Equal(2, prompts.Count); // A does not ask again

        _site.Latest("0.3.0", Sha(Installer)); // B was only withdrawn, not put off: it asks again
        await updates.CheckAsync();
        await updates.Tick();
        Assert.Equal(3, prompts.Count);
        Assert.Equal(new Version(0, 3, 0), prompts[^1].Latest);
        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Late_dialog_request_is_validated_apart_from_a_visible_dialog()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        var first = Assert.Single(prompts);
        Assert.True(updates.CanShow(first));

        // A request that reaches the UI thread after another version was found may not replace anything.
        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync();
        Assert.False(updates.CanShow(first));
        await updates.Tick();
        var second = prompts[^1];
        Assert.Equal(new Version(0, 3, 0), second.Latest);
        Assert.True(updates.CanShow(second));
        updates.Deferred(first); // the stale request is dropped: the request for 0.3.0 stays
        Assert.True(updates.CanShow(second));

        // While a check runs, a visible dialog stays, but no new one opens.
        var gate = _site.LatestGate = new();
        var check = updates.CheckAsync();
        await Until(() => (string?)updates.State()["status"] == "checking");
        Assert.True(updates.Offers(second.Offer));
        Assert.False(updates.CanShow(second));
        gate.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        _site.LatestGate = null;
        Assert.True(updates.CanShow(second)); // same manifest: the request still stands

        // A failed check withdraws a visible dialog and lets no new one open.
        _site.NoLatest();
        await updates.CheckAsync();
        Assert.Equal("error", (string?)updates.State()["status"]);
        Assert.False(updates.Offers(second.Offer));
        Assert.False(updates.CanShow(second));

        // The game started before the UI thread got the request.
        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync();
        _gameRunning = true;
        Assert.False(updates.CanShow(second));
        Assert.Empty(_installs);
    }

    [Fact]
    public async Task Changed_manifest_for_the_same_version_is_a_new_offer_and_drops_an_older_consent()
    {
        var other = Sha(Encoding.UTF8.GetBytes("another build"));
        _site.Latest("0.2.0", Sha(Installer));
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        var shown = Assert.Single(prompts);
        Assert.Equal(shown.Offer, Offer(updates));
        Assert.True(updates.Show(shown)); // the tray opens the dialog

        await updates.CheckAsync(); // the same manifest again: the same offer, the dialog stays
        Assert.Equal(shown.Offer, Offer(updates));
        Assert.True(updates.Offers(shown.Offer));

        // Same version, another SHA-256: the visible dialog and a click on it (or on the page) no longer count.
        _site.Latest("0.2.0", other);
        await updates.CheckAsync();
        Assert.NotEqual(shown.Offer, Offer(updates));
        Assert.False(updates.Offers(shown.Offer));
        Assert.False(updates.CanShow(shown));
        updates.Deferred(shown); // the tray closes it
        await updates.InstallAsync(shown.Offer);
        Assert.DoesNotContain(_site.Requested, u => u.Contains("/download/v"));
        Assert.Equal("available", (string?)updates.State()["status"]);
        await updates.Tick(); // one dialog per version: 0.2.0 was shown already
        Assert.Single(prompts);

        // Consent given (in the settings) while the game runs, then the same version with another installer name: dropped.
        _gameRunning = true;
        await InstallShown(updates);
        Assert.Equal("waitingForGame", (string?)updates.State()["status"]);
        var consented = Offer(updates);
        _site.Latest("0.2.0", Sha(Installer), "MatchPulse-Setup-0.2.0-r2.exe");
        await updates.CheckAsync();
        Assert.Equal("available", (string?)updates.State()["status"]);
        _gameRunning = false;
        await updates.Tick();
        Assert.Empty(_installs);
        Assert.DoesNotContain(_site.Requested, u => u.Contains("/download/v"));
        Assert.Single(prompts);
        await updates.InstallAsync(consented); // a click for the replaced offer
        Assert.DoesNotContain(_site.Requested, u => u.Contains("/download/v"));

        // Only the consent for the offer of now installs, and the installer of that manifest.
        await InstallShown(updates);
        Assert.Equal($"{Base}/download/v0.2.0/MatchPulse-Setup-0.2.0-r2.exe", _site.Requested[^1]);
        Assert.Equal(Installer, File.ReadAllBytes(Assert.Single(_installs)));
    }

    [Fact]
    public async Task Game_started_while_the_dialog_is_open_withdraws_it_and_does_not_ask_again_for_that_version()
    {
        _site.Latest("0.2.0", Sha(Installer));
        List<string> events = [];
        List<UpdatePrompt> prompts = [];
        var updates = Service();
        updates.PromptRequested += p => { events.Add("prompt"); prompts.Add(p); };
        updates.Changed += () => events.Add("changed");
        await updates.Tick();
        Assert.Single(events, e => e == "prompt");
        Assert.True(updates.Show(Assert.Single(prompts))); // the tray opens the dialog
        var shown = (long)updates.State()["offer"]!;
        Assert.True(updates.Offers(shown));

        _gameRunning = true; // the game starts while the dialog is open
        Assert.False(updates.Offers(shown)); // the tray closes it at the Game Watcher's report
        events.Clear();
        await updates.Tick(); // also the next tick withdraws the request, if the tray has not yet
        Assert.Equal(new[] { "changed" }, events);
        await updates.Tick();
        Assert.Equal(new[] { "changed" }, events); // once

        updates.Deferred(prompts[0]); // the tray's dialog closes without an answer
        _gameRunning = false;
        await updates.Tick();
        await updates.Tick();
        Assert.DoesNotContain("prompt", events); // one dialog per version: 0.2.0 was shown already
        Assert.Single(prompts);
        Assert.Equal(shown, Offer(updates));
        Assert.Equal("available", (string?)updates.State()["status"]);
        Assert.Empty(_installs);

        // A newer version asks again; the settings' Install button still installs what is offered.
        _site.Latest("0.3.0", Sha(Installer));
        await updates.CheckAsync();
        await updates.Tick();
        Assert.Equal(new Version(0, 3, 0), prompts[^1].Latest);
        await InstallShown(updates);
        Assert.Equal(Installer, File.ReadAllBytes(Assert.Single(_installs)));
    }

    [Fact]
    public async Task Late_dialog_request_with_older_release_notes_is_not_shown_and_asks_again_with_the_new_ones()
    {
        _site.Latest("0.3.0", Sha(Installer));
        _site.Notes = """[ { "tag_name": "v0.3.0", "body": "old text" } ]""";
        List<UpdatePrompt> prompts = [];
        var updates = Prompting(prompts);
        await updates.Tick();
        var queued = Assert.Single(prompts); // not yet on the UI thread
        Assert.Equal("old text", Assert.Single(queued.Notes.Notes).Body);

        // "Check now" for the same version: the notes load again, the queued request waits.
        _site.Notes = """[ { "tag_name": "v0.3.0", "body": "edited text" } ]""";
        var gate = _site.NotesGate = new();
        var check = updates.CheckAsync();
        await Until(() => { lock (_site.Requested) return _site.Requested.Count(u => u == FirstPage) == 2; });
        Assert.False(updates.CanShow(queued)); // the notes still load
        Assert.True(updates.Offers(queued.Offer)); // a dialog already visible would stay
        gate.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(updates.CanShow(queued)); // newer notes than the request carries

        updates.Deferred(queued); // what the tray does with it
        await updates.Tick();
        Assert.Equal(2, prompts.Count);
        Assert.Equal("edited text", Assert.Single(prompts[^1].Notes.Notes).Body);
        Assert.True(updates.CanShow(prompts[^1]));
    }

    static async Task Until(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited += 10)
        {
            if (waited > 10_000) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }

    sealed class Releases : HttpMessageHandler
    {
        string? _latest;
        public Dictionary<string, (string Json, string? Link)> Pages { get; } = [];
        public HttpStatusCode NotesStatus { get; set; } = HttpStatusCode.OK;
        public TaskCompletionSource? NotesGate { get; set; }
        public TaskCompletionSource? LatestGate { get; set; }
        public TaskCompletionSource? DownloadGate { get; set; }
        public List<string> Requested { get; } = [];

        /// <summary>The installer download breaks off (like a lost connection).</summary>
        public bool DownloadFails { get; set; }

        /// <summary>The first page of the release notes; null: 404.</summary>
        public string? Notes
        {
            get => Pages.TryGetValue(FirstPage, out var p) ? p.Json : null;
            set { if (value is null) Pages.Remove(FirstPage); else Pages[FirstPage] = (value, NotesLink); }
        }

        public string? NotesLink
        {
            get => Pages.TryGetValue(FirstPage, out var p) ? p.Link : null;
            set => Pages[FirstPage] = (Notes ?? "[]", value);
        }

        /// <summary>latest.json answers 404 (the check fails).</summary>
        public void NoLatest() => _latest = null;

        public void Latest(string version, string sha, string? installer = null) =>
            _latest = $$"""{ "version": "{{version}}", "installer": "{{installer ?? $"MatchPulse-Setup-{version}.exe"}}", "sha256": "{{sha.ToUpperInvariant()}}" }""";

        /// <summary>API pages that answer like a used-up rate limit (403).</summary>
        public HashSet<string> LimitedPages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            lock (Requested) Requested.Add(url);
            if (request.RequestUri.Host.StartsWith("api.", StringComparison.Ordinal))
            {
                // The answer is fixed when the request arrives; a gate only delays it (overlapping checks get their own answer).
                var found = Pages.TryGetValue(url, out var page);
                var status = LimitedPages.Contains(url) ? HttpStatusCode.Forbidden : NotesStatus;
                if (NotesGate is { } notesGate) await notesGate.Task.WaitAsync(cancellationToken);
                if (!found) return new(HttpStatusCode.NotFound);
                if (status != HttpStatusCode.OK) return new(status) { Content = new StringContent("""{ "message": "API rate limit exceeded" }""") };
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page.Json) };
                if (page.Link is not null) response.Headers.TryAddWithoutValidation("Link", page.Link);
                return response;
            }
            if (url.EndsWith("/latest/download/latest.json") && _latest is not null)
            {
                if (LatestGate is { } latestGate) await latestGate.Task.WaitAsync(cancellationToken);
                return new(HttpStatusCode.OK) { Content = new StringContent(_latest) };
            }
            if (!url.Contains("/download/v")) return new(HttpStatusCode.NotFound);
            if (DownloadGate is { } downloadGate) await downloadGate.Task.WaitAsync(cancellationToken);
            if (DownloadFails) throw new HttpRequestException("connection lost");
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Installer) };
        }
    }
}
