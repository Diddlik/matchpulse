using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>What the changelog dialog shows: the running and the offered version, the release notes in between
/// (untrusted markdown, shown as plain text) and the release page.</summary>
public sealed record UpdatePrompt(Version Current, Version Latest, Changelog Notes, string ReleaseUrl);

/// <summary>
/// When to check and install updates. With <see cref="Config.CheckForUpdates"/> it checks at start and every 24 h;
/// with <see cref="Config.AutoInstallUpdates"/> a found update is downloaded, verified and installed silently, but
/// never while the game runs. Without it, an installed copy asks once per version with <see cref="PromptRequested"/> (the
/// changelog dialog), at the first tick while the game is not running; <see cref="Later"/> keeps that version from asking
/// again in this session. A portable copy only reports the update. <see cref="Tick"/> is called about once a minute.
/// </summary>
public sealed class UpdateService(Updater updater, Func<Config> config, Func<bool> gameRunning, Func<bool> installed,
    Action<string> install, string downloadFolder, ILogger log, TimeSpan? notesTimeout = null)
{
    static readonly TimeSpan Every = TimeSpan.FromHours(24);
    readonly TimeSpan _notesTimeout = notesTimeout ?? TimeSpan.FromSeconds(15); // the updater's HttpClient allows 10 min for downloads
    readonly Lock _lock = new();
    UpdateManifest? _latest;
    Changelog _notes = Changelog.None;
    long _check; // counts the checks that found a result; only the newest one's release notes are taken
    string _status = "idle"; // idle, checking, upToDate, available, waitingForGame, downloading, installing, error
    string? _error;
    DateTimeOffset? _checkedAt;
    bool _installWanted, _busy;
    Version? _prompted; // the version already offered in the dialog (or put off with Later) in this session

    /// <summary>The state changed; read it with <see cref="State"/>.</summary>
    public event Action? Changed;

    /// <summary>Ask the Player whether to install the update now; raised once per version, on the timer thread.</summary>
    public event Action<UpdatePrompt>? PromptRequested;

    public JsonObject State()
    {
        lock (_lock)
            return new JsonObject
            {
                ["current"] = updater.Current.ToString(),
                ["latest"] = _latest?.Version.ToString(),
                ["status"] = _status,
                ["error"] = _error,
                ["checkedAt"] = _checkedAt,
                ["installable"] = installed(),
                ["releaseUrl"] = _latest is null ? null : updater.ReleasePage(_latest.Version),
                ["changelog"] = new JsonArray(_notes.Notes.Select(n => (JsonNode)new JsonObject
                {
                    ["version"] = n.Version.ToString(),
                    ["name"] = n.Name,
                    ["body"] = n.Body,
                    ["url"] = n.Url,
                }).ToArray()),
                // False while the notes load, when they failed or when some pages could not be read.
                ["changelogComplete"] = _notes.Complete,
            };
    }

    /// <summary>Checks now (at start, by the timer or the "Check now" button). The update is offered (and an automatic
    /// install starts) as soon as <c>latest.json</c> is read; the release notes load next to it, limited to the notes timeout,
    /// and only change the state while no later check has found a result (even one with the same version).</summary>
    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (!Begin("checking", out var before)) return;
        UpdateManifest? latest = null;
        long check = 0;
        try
        {
            latest = await updater.CheckAsync(cancellationToken);
            lock (_lock)
            {
                check = ++_check;
                if (_latest?.Version != latest?.Version) _notes = Changelog.None;
                _latest = latest;
                _checkedAt = DateTimeOffset.Now;
                _status = latest is null ? "upToDate" : "available";
                _error = null;
                _busy = false;
                if (latest is not null && config().AutoInstallUpdates && installed()) _installWanted = true;
            }
            if (latest is not null) log.LogInformation("Update {Version} available (running {Current})", latest.Version, updater.Current);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_lock) { _status = before; _busy = false; } // a cancelled check leaves the service ready for the next one
            Changed?.Invoke();
            throw;
        }
        catch (Exception e)
        {
            Fail($"Update check failed: {e.Message}");
        }
        Changed?.Invoke();
        var notes = latest is null || !updater.HasReleaseNotes ? Task.CompletedTask : LoadNotesAsync(check, latest.Version, cancellationToken);
        try
        {
            await InstallIfWantedAsync(cancellationToken);
        }
        finally
        {
            await notes; // never throws
        }
    }

    /// <summary>The Player asked to install the available update.</summary>
    public async Task InstallAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_latest is null || !installed()) return;
            _installWanted = true;
        }
        await InstallIfWantedAsync(cancellationToken);
    }

    /// <summary>The Player put off the update to <paramref name="version"/>: it does not ask again in this session.</summary>
    public void Later(Version version)
    {
        lock (_lock) _prompted = version;
    }

    /// <summary>About once a minute: the daily check, a wanted install once the game has closed, and the question
    /// whether to install an offered update (also only while the game is not running).</summary>
    public async Task Tick(CancellationToken cancellationToken = default)
    {
        bool due;
        lock (_lock) due = config().CheckForUpdates && !_busy && (_checkedAt is null || DateTimeOffset.Now - _checkedAt >= Every);
        if (due) await CheckAsync(cancellationToken);
        else await InstallIfWantedAsync(cancellationToken);
        PromptIfDue();
    }

    void PromptIfDue()
    {
        UpdatePrompt prompt;
        lock (_lock)
        {
            if (_latest is null || _status != "available" || _busy || _installWanted || _prompted == _latest.Version) return;
            if (config().AutoInstallUpdates || !installed() || gameRunning()) return;
            _prompted = _latest.Version;
            prompt = new UpdatePrompt(updater.Current, _latest.Version, _notes, updater.ReleasePage(_latest.Version));
        }
        PromptRequested?.Invoke(prompt);
    }

    async Task InstallIfWantedAsync(CancellationToken cancellationToken)
    {
        UpdateManifest latest;
        lock (_lock)
        {
            if (!_installWanted || _busy || _latest is null) return;
            if (gameRunning())
            {
                if (_status != "waitingForGame") { _status = "waitingForGame"; Changed?.Invoke(); }
                return;
            }
            latest = _latest;
            _busy = true;
            _status = "downloading";
        }
        Changed?.Invoke();
        try
        {
            var installer = await updater.DownloadAsync(latest, downloadFolder, cancellationToken);
            lock (_lock) _status = "installing";
            Changed?.Invoke();
            log.LogInformation("Installing update {Version}", latest.Version);
            install(installer);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_lock) { _status = "available"; _busy = false; } // still wanted; the next tick tries again
            Changed?.Invoke();
            throw;
        }
        catch (Exception e)
        {
            lock (_lock) _installWanted = false; // no retry loop on a bad download; the next check tries again
            Fail($"Update {latest.Version} not installed: {e.Message}");
            Changed?.Invoke();
        }
    }

    /// <summary>Loads the release notes for the <paramref name="version"/> offered by <paramref name="check"/>. Never throws
    /// and never holds the service busy: a failed, slow or cancelled request only costs the notes, never the update.</summary>
    async Task LoadNotesAsync(long check, Version version, CancellationToken cancellationToken)
    {
        Changelog notes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_notesTimeout);
        try
        {
            notes = await updater.ReleaseNotesAsync(version, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e)
        {
            log.LogWarning("Release notes for {Version} not loaded: {Message}", version,
                timeout.IsCancellationRequested ? $"no answer within {_notesTimeout.TotalSeconds:0.#} s" : e.Message);
            return;
        }
        lock (_lock)
        {
            if (_check != check) return; // a later check has its own notes (or offers another version) by now
            _notes = notes;
        }
        if (!notes.Complete) log.LogWarning("Release notes for {Version} are incomplete: not every page of releases could be read", version);
        Changed?.Invoke();
    }

    bool Begin(string status, out string before)
    {
        lock (_lock)
        {
            before = _status;
            if (_busy) return false;
            _busy = true;
            _status = status;
        }
        Changed?.Invoke();
        return true;
    }

    void Fail(string message)
    {
        log.LogWarning("{Message}", message);
        lock (_lock)
        {
            _status = "error";
            _error = message;
            _busy = false;
        }
    }
}
