using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>
/// The tray icon and the main window (<see cref="MainWindow"/>). Saving settings writes the config file and rebuilds
/// the Event Sinks, so changes apply without a restart; detection settings apply from the next game start.
/// An invalid config file is logged and reported, and defaults apply until settings are saved.
/// </summary>
sealed class TrayApp : ApplicationContext
{
    static readonly Dictionary<TrayState, Icon> Icons = new()
    {
        [TrayState.GameNotRunning] = Dot(Color.Gray),
        [TrayState.GameRunning] = Dot(Color.Orange),
        [TrayState.MatchRunning] = Dot(Color.LimeGreen),
    };
    static readonly Icon PausedIcon = Paused();

    readonly string _configPath;
    readonly ILogger _log;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    readonly HttpClient _download = new() { Timeout = TimeSpan.FromMinutes(10) };
    // The WLED connections, kept across settings saves; the HttpClient stays the app's and outlives them.
    readonly WledConnections _wled;
    System.Threading.Timer? _updateTimer, _pluginTimer;
    readonly NotifyIcon _tray = new() { Visible = true };
    static readonly Icon AppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? Icons[TrayState.MatchRunning];
    readonly SynchronizationContext _ui;
    readonly UiHub _hub;
    readonly OverlayServer _overlay = new();
    readonly MatchNote _note = new();
    MatchNoteForm? _noteForm, _notePreview;
    MatchNoteView? _noteView; // what the Match Note shows, null when hidden
    readonly NoteMonitorTracker _noteMonitors = new(Monitors, GameMonitor, GameWatcher.IsGameRunning);
    readonly System.Windows.Forms.Timer _noteMonitorTimer = new() { Interval = 1000 }; // re-checks while the Match Note monitor is provisional
    readonly CancellationTokenSource _stop = new();
    readonly Thread _watcher;
    MainWindow? _window, _liveWindow;
    UpdateDialog? _updateDialog;
    (Version Current, Changelog Notes, string ReleaseUrl)? _installedUpdate;
    UpdateService? _updates;
    Hotkey? _hotkey;
    string _balloonPage = "status";
    readonly ProblemNotifyThrottle _notifyThrottle = new(TimeSpan.FromMinutes(5));

    public TrayApp(string configPath, FileLog file, ILogger log, bool showWindow = false, WaitHandle? showRequested = null)
    {
        _configPath = configPath;
        _log = log;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _wled = new WledConnections(log, _http);
        _hub = new UiHub(() => Config, Apply, c => Program.Sinks(c, _http, wled: _wled), Path.GetDirectoryName(configPath)!);
        _hub.WindowRequested += page => _ui.Post(_ => ShowLiveWindow(), null);
        _hub.Monitors = Monitors;
        _hub.MatchNotePreview += open => _ui.Post(_ => ShowNotePreview(open), null);
        _note.Changed += view => _ui.Post(_ => ShowNote(view), null);
        _noteMonitorTimer.Tick += (_, _) => RefreshProvisionalNoteMonitor();
        _hub.CopyRequested += text => _ui.Post(_ => { if (text != "") Clipboard.SetText(text); }, null); // the clipboard needs the UI (STA) thread
        file.Written += _hub.Logged;
        try
        {
            Config = Config.LoadOrDefault(configPath);
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            log.LogError(e, "Config {Path} is invalid; using defaults", configPath);
            Config = new Config([]);
            _hub.ConfigInvalid();
            MessageBox.Show($"{Ui.T(Config.UiLanguage, "ConfigInvalid")}\n\n{configPath}\n{e.Message}", "MatchPulse", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        _overlay.Started += _hub.OverlayResult;
        _overlay.Configure(Config.Overlay);
        _hub.Wled = _wled;
        _wled.Configure(Config.Wled); // the status messages of the connections reach the hub from here on
        Dispatcher = new EventDispatcher(Sinks(), log);
        Dispatcher.Delivered += _hub.Delivered;
        _hub.Problem += (key, page) => _ui.Post(_ => Notify(key, page), null);
        _tray.DoubleClick += (_, _) => ShowWindow();
        _tray.BalloonTipClicked += (_, _) => ShowWindow(_balloonPage);
        Status.Changed += _ => _ui.Post(_ => ShowState(), null);
        RefreshTray();
        log.LogInformation("Tray app started, config {Path}", configPath);
        _watcher = new Thread(() => GameWatcher.Run(() => Config, Dispatcher.Dispatch, log, _stop.Token, running =>
            {
                Status.SetGameRunning(running);
                _hub.SetGameRunning(running);
                _ui.Post(_ =>
                {
                    if (running)
                    {
                        WithdrawStaleUpdateDialog();
                        _noteMonitors.OnGameRunningChanged(true);
                        RefreshProvisionalNoteMonitor();
                    }
                    else
                    {
                        _noteMonitors.OnGameRunningChanged(false);
                        Overlay.CloseStaying(); // a source without a picture is no longer relevant
                        _note.Pause(); // no new Match can replace it, and a late match_ended must not show it again
                        ShowInstalledUpdate();
                    }
                }, null);
            },_hub.KillPicture, LearnMatchNames, _hub.Preview, _hub.SetCapture, SwitchToObsCamera, ObsCaptureNotice, Dispatcher.DispatchState))
            { IsBackground = true, Name = "Game Watcher" };
        _watcher.Start();
        _hotkey = new Hotkey(() => SetActive(!Config.Active));
        RegisterHotkey();
        StartUpdates();
        if (showWindow) ShowWindow();
        if (showRequested is not null)
            ThreadPool.RegisterWaitForSingleObject(showRequested, (_, _) => _ui.Post(_ => ShowWindow(), null), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public Config Config { get; private set; }

    /// <summary>Tray state, from the Game Watcher and the Match Game Events.</summary>
    public AppStatus Status { get; } = new();

    /// <summary>The Event Dispatcher; its Event Sinks are replaced when settings are saved.</summary>
    public EventDispatcher Dispatcher { get; }

    IEnumerable<IEventSink> Sinks() => [Status, _hub, _overlay, _note, .. Program.Sinks(Config, _http, Later, message => _log.LogInformation("OBS: {Message}", message), _recording, wled: _wled)];

    readonly MatchRecording _recording = new(); // kept across settings saves

    // Results of delayed rules and highlight videos: the Event Dispatcher does not see them, so they are logged here.
    void Later(IEventSink sink, Exception? error)
    {
        // A WLED controller that is not reachable is reported once by the connection itself, not per rule.
        if (error is not null && error is not WledUnavailableException) _log.LogWarning(error, "Event Sink {Sink} failed later", sink);
        _hub.Delivered(sink, error);
    }

    // Called by the UiHub on a worker thread; throws InvalidDataException for invalid settings.
    void Apply(Config config)
    {
        config.Save(_configPath);
        var before = Config;
        if (!config.Active) _note.Pause(); // before the Game Watcher sees it and ends the Match
        Config = config;
        _ui.Post(_ =>
        {
            if (!config.Active || config.CaptureSource != "obsVirtualCamera" || !config.NotifyOnProblems) Overlay.CloseStaying(); // paused, switched away or notices off: the notice goes away
            if (before.Active != config.Active) ShowActive();
            if (before.ToggleHotkey != config.ToggleHotkey) RegisterHotkey();
            if (before.AutoInstallUpdates != config.AutoInstallUpdates) WithdrawStaleUpdateDialog(); // Silent on: the next tick installs
            if (before.MatchNote != config.MatchNote || before.UiLanguage != config.UiLanguage || before.Theme != config.Theme)
            {
                _noteMonitors.Invalidate();
                ShowNote(_noteView);
                if (_notePreview is { IsDisposed: false }) ShowNotePreview(true);
            }
        }, null);
        _overlay.Configure(config.Overlay);
        _wled.Configure(config.Wled); // before the sinks: they pick up the kept connections of the new settings
        Dispatcher.ReplaceSinks(Sinks());
        _log.LogInformation("Settings applied: game language {Language}, Kill Marker colour {Color}, {Webhooks} webhook(s), {Scripts} script(s)",
            config.GameLanguage, config.KillMarkerColor, config.Webhooks.Count, config.Scripts.Count);
        _ui.Post(_ => RefreshTray(), null);
    }

    void StartUpdates()
    {
        // MATCHPULSE_UPDATE_URL points the updater at a test release site (see UpdateTests and the ticket 17 notes).
        // The release notes follow it: a github.com fork reads that fork's notes, any other site shows none.
        var updater = new Updater(_download, Updater.AppVersion, Environment.GetEnvironmentVariable("MATCHPULSE_UPDATE_URL") ?? Updater.DefaultBaseUrl);
        var updates = _updates = new UpdateService(updater, () => Config, GameRunning, Updater.IsInstalled,
            installer =>
            {
                Updater.StartInstaller(installer);
                _ui.Post(_ => ExitThread(), null); // the installer replaces the files and starts MatchPulse again
            },
            Path.Combine(Path.GetTempPath(), "MatchPulse-update"), _log);
        _hub.Updates = updates;
        string? lastStatus = null;
        updates.Changed += () =>
        {
            // Only on the change to "available": the release notes arrive later with another Changed and the same status.
            // An installed copy asks with the changelog dialog instead (PromptRequested), so only a portable copy gets the notice.
            var status = (string?)updates.State()["status"];
            var previous = Interlocked.Exchange(ref lastStatus, status);
            if (status == "available" && previous != "available" && !Config.AutoInstallUpdates && !Updater.IsInstalled())
                _ui.Post(_ => Notify("UpdateAvailable", "setup"), null);
            _ui.Post(_ => WithdrawStaleUpdateDialog(), null); // another manifest, an install from the settings, the game started (Tick)
        };
        updates.PromptRequested += prompt => _ui.Post(_ => ShowUpdateDialog(prompt), null);
        // First check shortly after start (if enabled), then once a minute for the daily check and a waiting install.
        _updateTimer = new System.Threading.Timer(state =>
        {
            _ui.Post(_ => ShowInstalledUpdate(), null);
            _ = updates.Tick();
        }, null, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(1));
        _pluginTimer = new System.Threading.Timer(_ => { _ = _hub.CheckHueAsync(); _ = _hub.CheckObsAsync(); }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));

        _ = LoadInstalledUpdateAsync(updater);
    }

    string VersionMarker => Path.Combine(_hub.DataFolder, "version.txt");

    async Task LoadInstalledUpdateAsync(Updater updater)
    {
        Version? previous;
        try
        {
            previous = File.Exists(VersionMarker) && Version.TryParse(File.ReadAllText(VersionMarker).Trim(), out var v) ? v : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(e, "Could not read the previous MatchPulse version");
            return;
        }
        if (previous is null || previous >= updater.Current)
        {
            if (previous != updater.Current) RememberVersion(updater.Current);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var notes = Changelog.None;
        try { notes = await updater.ReleaseNotesAsync(previous, updater.Current, timeout.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            _log.LogInformation("Could not load notes for the installed update: {Error}", e.Message);
        }
        if (!_stop.IsCancellationRequested)
            _ui.Post(_ =>
            {
                _installedUpdate = (updater.Current, notes, updater.ReleasePage(updater.Current));
                ShowInstalledUpdate();
            }, null);
    }

    void RememberVersion(Version version)
    {
        try { File.WriteAllText(VersionMarker, version.ToString()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(e, "Could not remember the current MatchPulse version");
        }
    }

    void ShowInstalledUpdate()
    {
        if (_installedUpdate is not { } update || _updateDialog is { IsDisposed: false } || GameRunning()) return;
        var dialog = _updateDialog = new UpdateDialog(update.Current, update.Notes, update.ReleaseUrl, Config.UiLanguage, AppIcon);
        dialog.FormClosed += (_, _) => { if (_updateDialog == dialog) _updateDialog = null; };
        dialog.Show();
        _installedUpdate = null;
        RememberVersion(update.Current);
    }

    // The Game Watcher reports the game only once its window exists; the process check also sees a game still starting.
    bool GameRunning() => Status.State != TrayState.GameNotRunning || GameWatcher.IsGameRunning();

    // The changelog dialog; at most one at a time, always for the offer of now. Install installs exactly the shown offer
    // (version, installer and SHA-256) with the verified download, which still waits for the game; Later (button, Escape,
    // close box) puts that version off for the session.
    void ShowUpdateDialog(UpdatePrompt prompt)
    {
        if (_updates is not { } updates) return;
        // First validate the queued request by its identity (it was raised on the timer thread and may be late: the game
        // started, another manifest or newer release notes were found, Silent was switched on, a check failed). A stale
        // request never closes a dialog still valid.
        // Show also settles the version: once this dialog is visible, that version never opens another one in this
        // session (not after the game, not after a failed install or another manifest of the same version).
        if (_updateDialog is { IsDisposed: false, Prompt: null } || !updates.Show(prompt))
        {
            updates.Deferred(prompt); // never shown: asks again when it fits; a newer request is not touched
            return;
        }
        if (_updateDialog is { IsDisposed: false } open) open.Withdraw(); // an older request: replaced
        var dialog = _updateDialog = new UpdateDialog(prompt, Config.UiLanguage, AppIcon);
        dialog.FormClosed += (_, _) =>
        {
            if (_updateDialog == dialog) _updateDialog = null;
            switch (dialog.Choice)
            {
                case UpdateChoice.Install: _ = updates.InstallAsync(prompt.Offer); break;
                case UpdateChoice.Later: updates.Later(prompt); break;
                default: updates.Deferred(prompt); break; // withdrawn (e.g. the game started): its version stays settled
            }
        };
        dialog.Show();
    }

    // Closes the dialog without an answer when its offer no longer fits: another manifest, Silent switched on, the install
    // already wanted, the game started (that version does not ask again after the game).
    void WithdrawStaleUpdateDialog()
    {
        if (_updateDialog is not { IsDisposed: false } open) return;
        if (open.Prompt is { } prompt ? _updates?.Offers(prompt.Offer) == false : GameRunning()) open.Withdraw();
    }

    /// <summary>Adds Match Names read for the first time to the list the Player can correct in the settings.</summary>
    void LearnMatchNames(IReadOnlyList<string> names)
    {
        try
        {
            Apply(Config with { MatchNames = [.. Config.MatchNames.Union(names)] });
            _hub.SettingsChanged();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _log.LogError(e, "Could not save new Match Names");
        }
    }

    /// <summary>Shows or closes the staying OBS restart notice at the top left of the game's monitor.
    /// Runs on the Game Watcher's thread; every window change goes to the UI thread.</summary>
    void ObsCaptureNotice(bool show) => _ui.Post(_ => ShowObsNotice(show), null);

    /// <summary>Whether the staying OBS restart notice should be shown: the watcher asked for it, MatchPulse is active,
    /// problem notices are enabled, and the OBS Virtual Camera is the active source.</summary>
    internal static bool ShouldShowObsNotice(Config config, bool show) =>
        show
        && config.Active
        && config.NotifyOnProblems
        && config.CaptureSource == "obsVirtualCamera";

    // On the UI thread: the notice of a source without a picture, at the top left of the game's monitor, until the picture returns.
    void ShowObsNotice(bool show)
    {
        if (!ShouldShowObsNotice(Config, show))
        {
            Overlay.CloseStaying();
            return;
        }
        Overlay.ShowStaying(Ui.T(Config.UiLanguage, "ObsNoPicture"), Color.FromArgb(240, 136, 62), GameScreen());
    }

    static Screen GameScreen() => GameWatcher.FindGameWindow() is var game && game != 0 ? Screen.FromHandle(game) : Screen.PrimaryScreen ?? Screen.FromPoint(Cursor.Position);

    /// <summary>The Game Watcher found no picture from the Windows capture twice in a row: the picture source changes to the
    /// OBS Virtual Camera and is saved (from the Game Watcher's thread; the tray and the window follow).</summary>
    void SwitchToObsCamera()
    {
        if (Config.CaptureSource == "obsVirtualCamera") return;
        _ui.Post(_ =>
        {
            SetCaptureSource("obsVirtualCamera");
            if (Config.CaptureSource == "obsVirtualCamera" && Config.NotifyOnProblems)
                Overlay.Show(Ui.T(Config.UiLanguage, "SwitchedToObsCamera"), Color.FromArgb(120, 200, 120));
        }, null);
    }

    /// <summary>Picks the picture source (tray menu, or the Game Watcher when the Windows capture fails); the Game Watcher switches at once, the window follows.</summary>
    void SetCaptureSource(string source)
    {
        if (source == Config.CaptureSource) return;
        try
        {
            Apply(Config with { CaptureSource = source });
            _hub.SettingsChanged();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _log.LogError(e, "Could not switch the picture source to {Source}", source);
        }
    }

    /// <summary>Turns MatchPulse on or off (hotkey, tray menu); the window follows.</summary>
    void SetActive(bool active)
    {
        if (active == Config.Active) return;
        try
        {
            Apply(Config with { Active = active });
            _hub.SettingsChanged();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _log.LogError(e, "Could not switch MatchPulse {State}", active ? "on" : "off");
        }
    }

    void ShowActive()
    {
        _log.LogInformation("MatchPulse {State}", Config.Active ? "activated" : "deactivated");
        Overlay.Show(Ui.T(Config.UiLanguage, Config.Active ? "Activated" : "Deactivated"), Config.Active ? Color.LimeGreen : Color.Gray);
        RefreshTray();
    }

    void RegisterHotkey()
    {
        if (_hotkey is null) return;
        if (!_hotkey.Set(Config.ToggleHotkey))
            _log.LogWarning("Hotkey {Hotkey} could not be registered: another program probably uses it", Config.ToggleHotkey);
        else if (Config.ToggleHotkey != "")
            _log.LogInformation("Hotkey {Hotkey} turns MatchPulse on and off", Config.ToggleHotkey);
    }

    void ShowWindow(string? page = null)
    {
        if (_window is { IsDisposed: false })
        {
            if (page is not null) _window.Navigate(page);
            if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
            _window.Activate();
            return;
        }
        _window = new MainWindow(_hub, AppIcon, page);
        _window.FormClosed += (_, _) => _notePreview?.Close();
        _window.Show();
    }

    // The live monitor in a window of its own, e.g. on a second screen; it never takes the focus from the game.
    void ShowLiveWindow()
    {
        if (_liveWindow is { IsDisposed: false }) return;
        _liveWindow = new MainWindow(_hub, AppIcon, "live", passive: true);
        _liveWindow.Show();
    }

    // The Match Note on the monitor the settings choose; hidden when off or paused, and kept with its last state
    // (result, Match Name, kills, duration) until the next Match.
    void ShowNote(MatchNoteView? view)
    {
        _noteView = view;
        if (view is null || !Config.MatchNote.Enabled || !Config.Active)
        {
            _noteMonitorTimer.Stop();
            _noteForm?.Close();
            return;
        }
        if (_noteForm is not { IsDisposed: false })
        {
            _noteForm = new MatchNoteForm(preview: false);
            var form = _noteForm;
            form.FormClosed += (_, _) =>
            {
                if (_noteForm == form) _noteMonitorTimer.Stop();
            };
        }
        var monitor = _noteMonitors.ForMatch(view.StartedAt, Config.MatchNote.Monitor);
        if (_noteMonitors.IsProvisional) _noteMonitorTimer.Start();
        else _noteMonitorTimer.Stop();
        _noteForm.Show(view, Config, monitor);
    }

    // Re-checks for the BF6 window while the Match Note monitor was chosen without knowing it.
    void RefreshProvisionalNoteMonitor()
    {
        if (_noteView is null || !Config.MatchNote.Enabled || !Config.Active || _noteForm is not { IsDisposed: false })
        {
            _noteMonitorTimer.Stop();
            return;
        }
        var updated = _noteMonitors.TryResolveProvisional(Config.MatchNote.Monitor);
        if (!_noteMonitors.IsProvisional) _noteMonitorTimer.Stop();
        if (updated is { } monitor) _noteForm.Show(_noteView, Config, monitor);
    }

    // "Set position": a draggable Match Note with example content; "Done" in the window closes it.
    void ShowNotePreview(bool open)
    {
        if (!open)
        {
            _notePreview?.Close();
            return;
        }
        if (_notePreview is not { IsDisposed: false })
        {
            _notePreview = new MatchNoteForm(preview: true);
            _notePreview.Moved += _hub.MatchNoteMoved;
        }
        _notePreview.Show(new MatchNoteView("RAPID ROYALE – TRIOS", "MIRAK-TAL: FLUSSUFER", 3, DateTimeOffset.Now.AddMinutes(-4), null), Config, _noteMonitors.ForPreview(Config.MatchNote.Monitor));
    }

    static string? GameMonitor() => GameWatcher.FindGameWindow() is var game && game != 0 ? Screen.FromHandle(game).DeviceName : null;

    static NoteMonitor[] Monitors() => [.. Screen.AllScreens.Select(s => new NoteMonitor(s.DeviceName, s.Bounds, s.Primary))];

    void Notify(string key, string page)
    {
        if (!Config.NotifyOnProblems) return;
        if (key != "UpdateAvailable" && !_notifyThrottle.TryAllow(key, DateTimeOffset.UtcNow)) return;
        _balloonPage = page;
        _tray.ShowBalloonTip(5000, "MatchPulse", Ui.T(Config.UiLanguage, key), ToolTipIcon.Warning);
        // Over the game, where the tray notice is not seen while playing.
        if (key == "NoPicture") Overlay.Show(Ui.T(Config.UiLanguage, key), Color.FromArgb(240, 136, 62), TimeSpan.FromSeconds(8));
    }

    void RefreshTray()
    {
        string T(string key) => Ui.T(Config.UiLanguage, key);
        _tray.ContextMenuStrip?.Dispose();
        _tray.ContextMenuStrip = new ContextMenuStrip();
        _tray.ContextMenuStrip.Items.Add(T("Open"), null, (_, _) => ShowWindow());
        _tray.ContextMenuStrip.Items.Add(new ToolStripMenuItem(T("Active"), null, (_, _) => SetActive(!Config.Active))
        {
            Checked = Config.Active,
            ShortcutKeyDisplayString = Config.ToggleHotkey,
        });
        var sources = new ToolStripMenuItem(T("CaptureSource"));
        foreach (var source in Config.CaptureSources)
            sources.DropDownItems.Add(new ToolStripMenuItem(T("Source_" + source), null, (_, _) => SetCaptureSource(source)) { Checked = Config.CaptureSource == source });
        sources.DropDownItems.Add(new ToolStripMenuItem(T("Source_gameCapture")) { Enabled = false, ToolTipText = T("Source_gameCapture_off") });
        _tray.ContextMenuStrip.Items.Add(sources);
        _tray.ContextMenuStrip.Items.Add(T("Exit"), null, (_, _) => ExitThread());
        ShowState();
    }

    void ShowState()
    {
        var state = Status.State;
        _tray.Icon = Config.Active ? Icons[state] : PausedIcon;
        _tray.Text = $"MatchPulse - {Ui.T(Config.UiLanguage, Config.Active ? state.ToString() : "Paused")}";
    }

    protected override void ExitThreadCore()
    {
        _updateTimer?.Dispose();
        _pluginTimer?.Dispose();
        _hotkey?.Dispose();
        _window?.Close();
        _liveWindow?.Close();
        _updateDialog?.Close();
        _noteMonitorTimer.Stop();
        _noteForm?.Close();
        _noteMonitorTimer.Dispose();
        _notePreview?.Close();
        Overlay.CloseStaying();
        _tray.Visible = false;
        _tray.Dispose();
        _stop.Cancel();
        _watcher.Join(TimeSpan.FromSeconds(5));
        _ = _recording.EndNowAsync(); // a recording still running after a Victory
        Dispatcher.CompleteAsync().Wait(TimeSpan.FromSeconds(5));
        _overlay.Dispose();
        // On a worker thread with a limit: closing a connection waits for its loop, and waiting on the UI thread
        // directly could deadlock until the limit runs out.
        Task.Run(() => _wled.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5));
        _http.Dispose();
        _download.Dispose();
        base.ExitThreadCore();
    }

    // Paused: a grey ring with two pause bars.
    static Icon Paused()
    {
        using var bitmap = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bitmap))
        using (var pen = new Pen(Color.Gray, 2))
        using (var bars = new SolidBrush(Color.Gray))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.DrawEllipse(pen, 1, 1, 13, 13);
            g.FillRectangle(bars, 5, 4, 2, 8);
            g.FillRectangle(bars, 9, 4, 2, 8);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    static Icon Dot(Color color)
    {
        using var bitmap = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bitmap))
        using (var brush = new SolidBrush(color))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(brush, 1, 1, 14, 14);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}

/// <summary>
/// Chooses and caches the Match Note monitor per Match. Choices made without a known game monitor are provisional and
/// re-evaluated until the BF6 window's monitor is detected. Never modifies saved settings.
/// </summary>
internal sealed class NoteMonitorTracker(Func<IReadOnlyList<NoteMonitor>> monitors, Func<string?> gameMonitor, Func<bool> isGameRunning)
{
    (DateTimeOffset StartedAt, Rectangle Bounds, bool Provisional)? _current;
    string? _lastGameMonitor;

    public bool IsProvisional => _current is { Provisional: true };

    public void OnGameRunningChanged(bool running)
    {
        if (running)
        {
            if (gameMonitor() is { } monitor) _lastGameMonitor = monitor;
        }
        else _lastGameMonitor = null;
    }

    public void Invalidate() => _current = null;

    public Rectangle ForPreview(string setting) => Choose(setting).Bounds;

    public Rectangle ForMatch(DateTimeOffset startedAt, string setting)
    {
        if (_current is { } current && current.StartedAt == startedAt && !current.Provisional)
            return current.Bounds;
        var (bounds, provisional) = Choose(setting);
        _current = (startedAt, bounds, provisional);
        return bounds;
    }

    public Rectangle? TryResolveProvisional(string setting)
    {
        if (_current is not { Provisional: true } current)
            return null;
        var (bounds, provisional) = Choose(setting);
        _current = (current.StartedAt, bounds, provisional);
        return bounds != current.Bounds ? bounds : null;
    }

    (Rectangle Bounds, bool Provisional) Choose(string setting)
    {
        var game = gameMonitor();
        if (game is not null) _lastGameMonitor = game;
        else if (!isGameRunning()) _lastGameMonitor = null;
        return (MatchNote.Choose(monitors(), setting, _lastGameMonitor).Bounds, _lastGameMonitor is null);
    }
}

/// <summary>Rate-limits tray problem notifications per key so rapid reconnects or repeated failures cannot spam Windows alerts.</summary>
internal sealed class ProblemNotifyThrottle(TimeSpan cooldown)
{
    readonly Dictionary<string, DateTimeOffset> _lastSent = new(StringComparer.Ordinal);

    public bool TryAllow(string key, DateTimeOffset now)
    {
        if (_lastSent.TryGetValue(key, out var last) && now - last < cooldown) return false;
        _lastSent[key] = now;
        return true;
    }
}
