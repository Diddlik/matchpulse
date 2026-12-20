using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>What the changelog dialog shows: the running and the offered version, the release notes in between
/// (untrusted markdown, shown as plain text) and the release page. <see cref="Id"/> identifies this one request (every
/// <see cref="UpdateService.PromptRequested"/> has its own); <see cref="Offer"/> the offer it shows (see
/// <see cref="UpdateService.InstallAsync"/>).</summary>
public sealed record UpdatePrompt(long Id, long Offer, Version Current, Version Latest, Changelog Notes, string ReleaseUrl);

/// <summary>
/// When to check and install updates. With <see cref="Config.CheckForUpdates"/> it checks at start and every 24 h;
/// with <see cref="Config.AutoInstallUpdates"/> ("Silent") a found update is downloaded, verified and installed silently,
/// but never while the game runs (checked before the download and again right before the installer starts, after its
/// SHA-256 was checked again through the handle held while it starts; the installer checks once more before it replaces
/// any file, see installer/MatchPulse.iss). Silent is read on every tick: switched on, an update already offered
/// installs; switched off, a pending silent install is dropped.
/// Every manifest found gets an offer number (<c>State()["offer"]</c>); it only changes when version, installer name or
/// SHA-256 change. Every install wish (the dialog, the settings, Silent) is bound to the whole manifest of the offer it
/// was made for: a check that finds another manifest (or none) drops it, so an installer the Player has not seen is
/// never installed, and a click for an older offer is ignored.
/// Without Silent, an installed copy shows at most one dialog per version and session with <see cref="PromptRequested"/>
/// (the changelog dialog), after a check or tick while the game is not running and the release notes no longer load
/// (limited by the notes timeout). The tray opens it only through <see cref="Show"/>, which marks its version as asked:
/// from then on that version never asks again in this session, whatever happens to the dialog (withdrawn because the
/// game started, another installer or SHA-256 of the same version found, Install failed, Later). Kept per version, so
/// A → B → A does not ask for A again. The dialog answers with <see cref="InstallAsync"/> (installs only its offer; the
/// settings' Install button still works for another try), <see cref="Later"/> or <see cref="Deferred"/> (closed
/// without an answer). A request never shown (<see cref="Show"/> refused it, e.g. the game had started) does not count:
/// it asks again at the next suitable tick. A tick that finds the game running withdraws a request not yet answered
/// (raising <see cref="Changed"/>, so the tray closes a visible dialog). <see cref="CanShow"/> tells whether a queued
/// request may still open a dialog, <see cref="Offers"/> whether a dialog already visible still fits.
/// A portable copy only reports the update. <see cref="Tick"/> is called about once a minute.
/// </summary>
public sealed class UpdateService(Updater updater, Func<Config> config, Func<bool> gameRunning, Func<bool> installed,
    Action<string> install, string downloadFolder, ILogger log, TimeSpan? notesTimeout = null)
{
    static readonly TimeSpan Every = TimeSpan.FromHours(24);
    readonly TimeSpan _notesTimeout = notesTimeout ?? TimeSpan.FromSeconds(15); // the updater's HttpClient allows 10 min for downloads
    readonly Lock _lock = new();
    UpdateManifest? _latest;
    long _offer; // the number of the offer _latest (see the class summary)
    Changelog _notes = Changelog.None;
    long _check; // counts the checks that found a result; only the newest one's release notes are taken
    string _status = "idle"; // idle, checking, upToDate, available, waitingForGame, downloading, installing, error
    string? _error;
    DateTimeOffset? _checkedAt;
    bool _busy;
    UpdateManifest? _wanted; // the manifest to install once the game is closed (null: none); dropped when another one is offered
    bool _silentInstall; // _wanted comes from Silent (not from the Player), so switching Silent off drops it
    long _notesLoading; // the check whose release notes still load (0: none); no prompt meanwhile
    UpdatePrompt? _asking; // the dialog requested and not yet answered (null: none)
    long _prompts; // counts the requests, for UpdatePrompt.Id
    // The versions that never ask again in this session: a dialog was shown for them (Show), they were put off (Later) or
    // the Player asked to install them (dialog or settings; also when that install failed and a later check finds the
    // same version again, even with a corrected SHA-256 or another installer name). Kept per version, not per manifest:
    // the install consent itself stays bound to the offer (_wanted), only the question is settled.
    readonly HashSet<Version> _settled = [];

    /// <summary>The state changed; read it with <see cref="State"/>.</summary>
    public event Action? Changed;

    /// <summary>Ask the Player whether to install after a check or timer tick. Subscribers dispatch to their UI thread.</summary>
    public event Action<UpdatePrompt>? PromptRequested;

    public JsonObject State()
    {
        lock (_lock)
            return new JsonObject
            {
                ["current"] = updater.Current.ToString(),
                ["latest"] = _latest?.Version.ToString(),
                ["offer"] = _latest is null ? null : _offer, // sent back with "installUpdate"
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
                if (latest != _latest) _offer++; // another version, installer or SHA-256: a new offer (records compare by value)
                _latest = latest;
                _checkedAt = DateTimeOffset.Now;
                _status = latest is null ? "upToDate" : "available";
                _error = null;
                _busy = false;
                if (latest is not null && updater.HasReleaseNotes) _notesLoading = check;
                if (_wanted is not null && _wanted != latest)
                {
                    // Confirmed for another manifest (or withdrawn): never install the new one without its own consent.
                    log.LogInformation("Install of update {Wanted} dropped: {Latest} is offered now", Describe(_wanted), latest is null ? "none" : Describe(latest));
                    _wanted = null;
                    _silentInstall = false;
                }
                if (_asking is not null && _asking.Offer != _offer) _asking = null; // that dialog is withdrawn; its late answer changes nothing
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
        PromptIfDue();
    }

    /// <summary>The Player asked to install the update of <paramref name="offer"/> (the offer number the settings read
    /// from <c>State()["offer"]</c>, or <see cref="UpdatePrompt.Offer"/> of the changelog dialog). Ignored unless that is
    /// still the offer now: a click on a dialog or page left open while another manifest was found (a newer version, or
    /// the same version with another installer or SHA-256) never installs what the Player has not seen. Still waits for
    /// the game to close; a check that offers another manifest meanwhile drops the wish.</summary>
    public async Task InstallAsync(long offer, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_latest is null || !installed() || offer != _offer) return;
            _wanted = _latest;
            _silentInstall = false;
            _settled.Add(_latest.Version); // a failed install must not bring the dialog back for this version
            if (_asking?.Offer == offer) _asking = null; // answered
        }
        await InstallIfWantedAsync(cancellationToken);
    }

    /// <summary>The Player put off the update of <paramref name="prompt"/>: that version does not ask again in this
    /// session, also after another version was offered in between (A, B, A again). Other versions still ask.</summary>
    public void Later(UpdatePrompt prompt)
    {
        lock (_lock)
        {
            _settled.Add(prompt.Latest);
            if (_asking?.Id == prompt.Id) _asking = null;
        }
    }

    /// <summary>The request <paramref name="prompt"/> was not shown (the game had started, the request was stale) or its
    /// dialog was closed without an answer (withdrawn). A request never shown may ask again at the next suitable tick; a
    /// version whose dialog was shown stays settled (see <see cref="Show"/>). Has no effect once another request was
    /// made.</summary>
    public void Deferred(UpdatePrompt prompt)
    {
        lock (_lock)
            if (_asking?.Id == prompt.Id) _asking = null;
    }

    /// <summary>True when the queued <paramref name="prompt"/> may still open a dialog now: it is the request not yet
    /// answered, its offer is still the offer and "available" (not checking, failed or being installed), no release notes
    /// load and the notes it carries are still the current ones (else the next tick asks again with the new notes), its
    /// version was not shown, put off or asked to install yet, Silent is off, the copy is installed and the game is not
    /// running.</summary>
    public bool CanShow(UpdatePrompt prompt)
    {
        lock (_lock) return CanShowLocked(prompt);
    }

    /// <summary>Called by the UI thread right before it opens the dialog of <paramref name="prompt"/>: true (and its
    /// version is settled for this session, so it never asks again, also after the dialog was withdrawn because the game
    /// started) when <see cref="CanShow"/> holds; false when the request must not open a dialog (then it does not count
    /// as shown and the tray calls <see cref="Deferred"/>).</summary>
    public bool Show(UpdatePrompt prompt)
    {
        lock (_lock)
        {
            if (!CanShowLocked(prompt)) return false;
            _settled.Add(prompt.Latest);
            return true;
        }
    }

    bool CanShowLocked(UpdatePrompt prompt) =>
        _asking?.Id == prompt.Id && _latest is not null && prompt.Offer == _offer && _status == "available" && !_busy
        && _wanted is null && _notesLoading == 0 && ReferenceEquals(_notes, prompt.Notes) && !Answered()
        && !config().AutoInstallUpdates && installed() && !gameRunning();

    /// <summary>True while a dialog already visible for <paramref name="offer"/> still fits: it is still the offer, its
    /// status is "available" or "checking" (a running check decides with its result, which withdraws the dialog when it
    /// offers another manifest or none; closing it for every daily check would only flicker), the Player has not started
    /// its install elsewhere, Silent is off, the copy is installed and the game is not running (a dialog must not stay
    /// open over the game). A failed check withdraws it.</summary>
    public bool Offers(long offer)
    {
        lock (_lock)
            return _latest is not null && offer == _offer && _status is "available" or "checking" && _wanted is null
                && !config().AutoInstallUpdates && installed() && !gameRunning();
    }

    /// <summary>About once a minute: the daily check, a wanted install once the game has closed, and the question
    /// whether to install an offered update (also only while the game is not running).</summary>
    public async Task Tick(CancellationToken cancellationToken = default)
    {
        bool due;
        lock (_lock) due = config().CheckForUpdates && !_busy && (_checkedAt is null || DateTimeOffset.Now - _checkedAt >= Every);
        if (due)
        {
            await CheckAsync(cancellationToken);
            return;
        }
        await InstallIfWantedAsync(cancellationToken);
        PromptIfDue();
    }

    void PromptIfDue()
    {
        UpdatePrompt? prompt = null;
        var withdrawn = false;
        lock (_lock)
        {
            if (_asking is not null && gameRunning())
            {
                // The game started while the dialog was open (or before it opened): withdraw it. A dialog already shown
                // settled its version (Show); a request never shown asks again after the game.
                _asking = null;
                withdrawn = true;
            }
            else if (_latest is not null && _status == "available" && !_busy && _wanted is null && _notesLoading == 0
                && _asking is null && !Answered()
                && !config().AutoInstallUpdates && installed() && !gameRunning())
            {
                _asking = prompt = new UpdatePrompt(++_prompts, _offer, updater.Current, _latest.Version, _notes, updater.ReleasePage(_latest.Version));
            }
        }
        if (withdrawn) Changed?.Invoke(); // the tray closes the dialog (Offers is false while the game runs)
        if (prompt is not null) PromptRequested?.Invoke(prompt);
    }

    /// <summary>The version offered now was already asked about in this session (under the lock): its dialog was shown,
    /// it was put off with Later, or its install was asked for (even if that install failed).</summary>
    bool Answered() => _latest is not null && _settled.Contains(_latest.Version);

    static string Describe(UpdateManifest manifest) => $"{manifest.Version} ({manifest.Installer}, SHA-256 {manifest.Sha256})";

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
            _wanted = _latest;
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
            if (_wanted is not null && _latest != _wanted)
            {
                _wanted = null; // the offer changed (CheckAsync drops it too); never install another manifest
                _silentInstall = false;
                changed |= _status == "waitingForGame";
                if (_status == "waitingForGame") _status = "available";
            }
            if (_wanted is null || _busy) { }
            else if (gameRunning())
            {
                changed |= _status != "waitingForGame";
                _status = "waitingForGame";
            }
            else
            {
                latest = _wanted; // the confirmed manifest; the download is checked against its SHA-256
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
                    start = _wanted == latest && _latest == latest && !gameRunning();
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
