using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>What the changelog dialog shows: the running and the offered version, the release notes in between
/// (untrusted markdown, shown as plain text) and the release page.</summary>
public sealed record UpdatePrompt(Version Current, Version Latest, Changelog Notes, string ReleaseUrl);

/// <summary>
/// When to check and install updates. With <see cref="Config.CheckForUpdates"/> it checks at start and every 24 h;
/// with <see cref="Config.AutoInstallUpdates"/> ("Silent") a found update is downloaded, verified and installed silently,
/// but never while the game runs (checked before the download and again right before the installer starts, after its
/// SHA-256 was checked again through the handle held while it starts). Silent is read on every tick: switched on, an
/// update already offered installs; switched off, a pending silent install is dropped.
/// Every install wish (the dialog, the settings, Silent) is bound to the version offered when it was made: a check that
/// finds another version (or none) drops it, so a version the Player has not seen is never installed.
/// Without Silent, an installed copy asks once per version with <see cref="PromptRequested"/> (the changelog dialog), at
/// the first tick while the game is not running and the release notes no longer load (limited by the notes timeout).
/// The dialog answers with <see cref="InstallAsync"/> (only that version), <see cref="Later"/> (that version does not ask
/// again in this session; kept per version, so A → B → A does not ask for A again) or <see cref="Deferred"/> (not shown
/// or withdrawn: it may ask again). <see cref="CanShow"/> decides whether a queued request may still open a dialog,
/// <see cref="Offers"/> whether a dialog already visible still fits. A portable copy only reports the update.
/// <see cref="Tick"/> is called about once a minute.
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
    bool _busy;
    Version? _wanted; // the version to install once the game is closed (null: none); dropped when another one is offered
    bool _silentInstall; // _wanted comes from Silent (not from the Player), so switching Silent off drops it
    long _notesLoading; // the check whose release notes still load (0: none); no prompt meanwhile
    Version? _asking; // the version of the dialog requested and not yet answered (null: none)
    readonly HashSet<Version> _declined = []; // the versions put off with Later in this session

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
                if (_wanted is not null && _wanted != latest?.Version)
                {
                    // Confirmed for another version (or withdrawn): never install the new one without its own consent.
                    log.LogInformation("Install of update {Wanted} dropped: {Latest} is offered now", _wanted, latest?.Version.ToString() ?? "none");
                    _wanted = null;
                    _silentInstall = false;
                }
                if (_asking != latest?.Version) _asking = null; // that dialog is withdrawn; its late answer changes nothing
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

    /// <summary>The Player asked to install the available update (settings: the version offered now; the changelog dialog:
    /// only the <paramref name="version"/> it showed, so a dialog left open while a newer version was found never installs
    /// that newer version unseen). Still waits for the game to close; a check that offers another version meanwhile drops
    /// the wish.</summary>
    public async Task InstallAsync(Version? version = null, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_latest is null || !installed()) return;
            if (version is not null && _latest.Version != version) return;
            _wanted = _latest.Version;
            _silentInstall = false;
            if (_asking == _wanted) _asking = null; // answered
        }
        await InstallIfWantedAsync(cancellationToken);
    }

    /// <summary>The Player put off the update to <paramref name="version"/>: that version does not ask again in this
    /// session, also after another version was offered in between (A, B, A again). Other versions still ask.</summary>
    public void Later(Version version)
    {
        lock (_lock)
        {
            _declined.Add(version);
            if (_asking == version) _asking = null;
        }
    }

    /// <summary>The dialog for <paramref name="version"/> was not shown (the game had started, the request was stale) or
    /// was withdrawn: it may ask again at the next suitable tick. Never touches a Later and has no effect once a dialog
    /// for another version was requested.</summary>
    public void Deferred(Version version)
    {
        lock (_lock)
            if (_asking == version) _asking = null;
    }

    /// <summary>True when a queued dialog request for <paramref name="version"/> may still open a dialog now: it is the
    /// request not yet answered, the version is offered and "available" (not checking, failed or being installed), it was
    /// not put off, Silent is off, the copy is installed and the game is not running. Checked by the UI thread before it
    /// replaces or opens anything.</summary>
    public bool CanShow(Version version)
    {
        lock (_lock)
            return _asking == version && _latest?.Version == version && _status == "available" && !_busy && _wanted is null
                && !_declined.Contains(version) && !config().AutoInstallUpdates && installed() && !gameRunning();
    }

    /// <summary>True while a dialog already visible for <paramref name="version"/> still fits: the version is still the
    /// offered one, its status is "available" or "checking" (a running check decides with its result, which withdraws the
    /// dialog when it offers another version or none; closing it for every daily check would only flicker), the Player has
    /// not started its install elsewhere, Silent is off and the copy is installed. A failed check withdraws it.</summary>
    public bool Offers(Version version)
    {
        lock (_lock)
            return _latest?.Version == version && _status is "available" or "checking" && _wanted is null
                && !config().AutoInstallUpdates && installed();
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
            if (_latest is null || _status != "available" || _busy || _wanted is not null || _notesLoading != 0) return;
            if (_asking == _latest.Version || _declined.Contains(_latest.Version)) return;
            if (config().AutoInstallUpdates || !installed() || gameRunning()) return;
            _asking = _latest.Version;
            prompt = new UpdatePrompt(updater.Current, _latest.Version, _notes, updater.ReleasePage(_latest.Version));
        }
        PromptRequested?.Invoke(prompt);
    }

    /// <summary>Follows the current Silent setting (under the lock): switched on, an offered update becomes wanted;
    /// switched off, a silent install not yet started is dropped. True when the status changed.</summary>
    bool FollowSilent()
    {
        var silent = config().AutoInstallUpdates && installed();
        if (_silentInstall && _wanted is not null && !silent)
        {
            _wanted = null;
            _silentInstall = false;
            if (_status == "waitingForGame") { _status = "available"; return true; }
        }
        else if (silent && _wanted is null && !_busy && _latest is not null && _status == "available")
        {
            _wanted = _latest.Version;
            _silentInstall = true;
        }
        return false;
    }

    async Task InstallIfWantedAsync(CancellationToken cancellationToken)
    {
        UpdateManifest? latest = null;
        bool changed;
        lock (_lock)
        {
            changed = FollowSilent();
            if (_wanted is not null && _latest?.Version != _wanted)
            {
                _wanted = null; // the offer changed (CheckAsync drops it too); never install another version
                _silentInstall = false;
                changed |= _status == "waitingForGame";
                if (_status == "waitingForGame") _status = "available";
            }
            if (_wanted is null || _busy || _latest is null) { }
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
            // Checked again and locked against replacement while it starts; the hash takes a moment, so the last look at
            // the game comes after it, right before the installer is started.
            using (Updater.OpenVerified(installer, latest.Sha256))
            {
                lock (_lock)
                {
                    FollowSilent(); // Silent switched off during the download
                    // The game may have started during the download or the check: wait for its end again (the file is
                    // fetched again then).
                    start = _wanted == latest.Version && !gameRunning();
                    if (start) _status = "installing";
                    else
                    {
                        _busy = false;
                        _status = _wanted is not null ? "waitingForGame" : "available";
                    }
                }
                if (start)
                {
                    log.LogInformation("Installing update {Version}", latest.Version);
                    install(installer);
                }
            }
            Changed?.Invoke();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_lock) { _status = "available"; _busy = false; } // still wanted; the next tick tries again
            Changed?.Invoke();
            throw;
        }
        catch (Exception e)
        {
            lock (_lock) { _wanted = null; _silentInstall = false; } // no retry loop on a bad download; the next check tries again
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
