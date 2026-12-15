using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>What the changelog dialog shows: the running and the offered version, the release notes in between
/// (untrusted markdown, shown as plain text) and the release page.</summary>
public sealed record UpdatePrompt(Version Current, Version Latest, Changelog Notes, string ReleaseUrl);

/// <summary>
/// When to check and install updates. With <see cref="Config.CheckForUpdates"/> it checks at start and every 24 h;
/// with <see cref="Config.AutoInstallUpdates"/> ("Silent") a found update is downloaded, verified and installed silently,
/// but never while the game runs (checked before the download and again right before the installer starts). Silent is
/// read on every tick: switched on, an update already offered installs; switched off, a pending silent install is dropped.
/// Without it, an installed copy asks once per version with <see cref="PromptRequested"/> (the changelog dialog), at the
/// first tick while the game is not running and the release notes no longer load (they are limited by the notes timeout).
/// <see cref="Later"/> keeps that version from asking again in this session; <see cref="Deferred"/> (a dialog that could
/// not be shown or was withdrawn) lets it ask again. <see cref="InstallAsync"/> with a version only installs that version.
/// A portable copy only reports the update. <see cref="Tick"/> is called about once a minute.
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
    bool _silentInstall; // _installWanted comes from Silent (not from the Player), so switching Silent off drops it
    long _notesLoading; // the check whose release notes still load (0: none); no prompt meanwhile
    Version? _prompted; // the newest version offered in the dialog (or put off with Later) in this session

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
                if (latest is not null && updater.HasReleaseNotes) _notesLoading = check;
                // A silent install is wanted by InstallIfWantedAsync below (FollowSilent).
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

    /// <summary>The Player asked to install the available update (settings: any offered version; the changelog dialog:
    /// only the <paramref name="version"/> it showed, so a dialog left open while a newer version was found never installs
    /// that newer version unseen). Still waits for the game to close.</summary>
    public async Task InstallAsync(Version? version = null, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_latest is null || !installed()) return;
            if (version is not null && _latest.Version != version) return;
            _installWanted = true;
            _silentInstall = false;
        }
        await InstallIfWantedAsync(cancellationToken);
    }

    /// <summary>The Player put off the update to <paramref name="version"/>: it does not ask again in this session. A late
    /// answer for an older version never lets a newer one, already offered, ask again.</summary>
    public void Later(Version version)
    {
        lock (_lock)
            if (_prompted is null || version > _prompted) _prompted = version;
    }

    /// <summary>The dialog for <paramref name="version"/> was not shown (the game had started) or was withdrawn: it asks
    /// again at the next suitable tick. Has no effect once another version was offered.</summary>
    public void Deferred(Version version)
    {
        lock (_lock)
            if (_prompted == version) _prompted = null;
    }

    /// <summary>True while a dialog for <paramref name="version"/> still fits: the version is still the offered one, the
    /// Player has not started its install elsewhere, Silent is off and the copy is installed.</summary>
    public bool Offers(Version version)
    {
        lock (_lock)
            return _latest?.Version == version && !_installWanted && !config().AutoInstallUpdates && installed();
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
            if (_latest is null || _status != "available" || _busy || _installWanted || _notesLoading != 0 || _prompted == _latest.Version) return;
            if (config().AutoInstallUpdates || !installed() || gameRunning()) return;
            _prompted = _latest.Version;
            prompt = new UpdatePrompt(updater.Current, _latest.Version, _notes, updater.ReleasePage(_latest.Version));
        }
        PromptRequested?.Invoke(prompt);
    }

    /// <summary>Follows the current Silent setting (under the lock): switched on, an offered update becomes wanted;
    /// switched off, a silent install not yet started is dropped. True when the status changed.</summary>
    bool FollowSilent()
    {
        var silent = config().AutoInstallUpdates && installed();
        if (_silentInstall && _installWanted && !silent)
        {
            _installWanted = _silentInstall = false;
            if (_status == "waitingForGame") { _status = "available"; return true; }
        }
        else if (silent && !_installWanted && !_busy && _latest is not null && _status == "available")
            _installWanted = _silentInstall = true;
        return false;
    }

    async Task InstallIfWantedAsync(CancellationToken cancellationToken)
    {
        UpdateManifest? latest = null;
        bool changed;
        lock (_lock)
        {
            changed = FollowSilent();
            if (!_installWanted || _busy || _latest is null) { }
            else if (gameRunning())
            {
                changed |= _status != "waitingForGame";
                _status = "waitingForGame";
            }
            else
            {
                latest = _latest;
                _busy = true;
                _status = "downloading";
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
        if (latest is null) return;
        try
        {
            var installer = await updater.DownloadAsync(latest, downloadFolder, cancellationToken);
            bool start;
            lock (_lock)
            {
                FollowSilent(); // Silent switched off during the download
                // The game may have started during the download: wait for its end again (the file is fetched again then).
                start = _installWanted && !gameRunning();
                if (start) _status = "installing";
                else
                {
                    _busy = false;
                    _status = _installWanted ? "waitingForGame" : "available";
                }
            }
            Changed?.Invoke();
            if (!start) return;
            log.LogInformation("Installing update {Version}", latest.Version);
            using (Updater.OpenVerified(installer, latest.Sha256)) // checked again and locked against replacement while it starts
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
            lock (_lock) _installWanted = _silentInstall = false; // no retry loop on a bad download; the next check tries again
            Fail($"Update {latest.Version} not installed: {e.Message}");
            Changed?.Invoke();
        }
    }

    /// <summary>Loads the release notes for the <paramref name="version"/> offered by <paramref name="check"/>. Never throws
    /// and never holds the service busy: a failed, slow or cancelled request only costs the notes, never the update.</summary>
    async Task LoadNotesAsync(long check, Version version, CancellationToken cancellationToken)
    {
        try
        {
            await ReadNotesAsync(check, version, cancellationToken);
        }
        finally
        {
            lock (_lock) if (_notesLoading == check) _notesLoading = 0; // loaded, failed or timed out: the dialog may ask now
        }
    }

    async Task ReadNotesAsync(long check, Version version, CancellationToken cancellationToken)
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
