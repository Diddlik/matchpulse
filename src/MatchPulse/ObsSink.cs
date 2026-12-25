using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MatchPulse;

/// <summary>
/// OBS plugin as an Event Sink: for each Game Event, runs the matching rules over OBS WebSocket (v5).
/// It connects per Game Event (events are seconds apart), so there is no connection to keep alive or to lose.
/// Rules without a delay run before <see cref="SendAsync"/> returns; delayed rules, and hiding a source again, run
/// later on their own connection and report their result to <paramref name="later"/>.
/// Starting what already runs, or stopping what does not, is not an error.
/// </summary>
/// Each medium (<see cref="ObsSettings.Recording"/>, <see cref="ObsSettings.Replays"/>, <see cref="ObsSettings.Highlight"/>) only acts
/// when it is on for the Match's game: replays are saved while the replay medium or the highlight video is on; with the highlight
/// video on, the replays saved in a Match are joined into a video at <c>match_ended</c> (see <see cref="HighlightReel"/>); with the
/// recording on, each Match is recorded. At the end of a Match its Outcome handles the media in a fixed order (see <c>EndMedia</c>).
/// What is worth a line in the log (a highlight video, a moved recording, ...) goes to <paramref name="log"/>.
/// <paramref name="recycle"/> replaces the Recycle Bin, <paramref name="press"/> the key press of a shortcut in tests.
/// <paramref name="recording"/> keeps the Match Recording across settings saves, which build a new ObsSink.
/// Disposing waits for the Outcome's file actions still running (the Event Dispatcher does so when it completes or replaces the sink).
public sealed class ObsSink(ObsSettings settings, Action<IEventSink, Exception?>? later = null, Action<string>? log = null,
    Func<string, Task>? recycle = null, Action<string>? press = null, MatchRecording? recording = null) : IEventSink, IAsyncDisposable
{
    public ObsSettings Settings => settings;

    readonly Lock _lock = new();
    const int OutputRunning = 500, OutputNotRunning = 501;

    readonly MatchRecording _recording = recording ?? new();
    readonly List<Task> _fileActions = []; // under _lock

    /// <summary>A Match Recording MatchPulse stopped, with the file OBS reported (null when it reported none).</summary>
    sealed record Stopped(string? Path);

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (_lock) pending = [.. _fileActions];
        await Task.WhenAll(pending); // Background reports their errors to later
    }

    public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
    {
        List<Func<Task>> fileActions = [];
        List<Exception> errors = [];
        await _recording.DeliveryGate.WaitAsync(cancellationToken);
        try { await DeliverAsync(gameEvent, fileActions, errors, cancellationToken); }
        finally
        {
            _recording.DeliveryGate.Release();
            foreach (var fileAction in fileActions)
                if (later is not null) Track(Background(fileAction));
                else
                    try { await fileAction(); }
                    catch (Exception e) { errors.Add(e); }
        }
        if (errors.Count == 1) ExceptionDispatchInfo.Throw(errors[0]);
        if (errors.Count > 1) throw new AggregateException(errors);
    }

    async Task DeliverAsync(GameEvent gameEvent, List<Func<Task>> fileActions, List<Exception> errors, CancellationToken cancellationToken)
    {
        if (gameEvent.MatchId is { } id && _recording.ClosedMatches.Contains(id)) return;

        if (gameEvent is { Type: "match_started", MatchId: { } started } && _recording.OpenMatch?.MatchId == started)
            return;
        if (gameEvent is { Type: "match_started", MatchId: { } newMatch } && gameEvent.Data.GetValueOrDefault("game") is { } startedGame)
            _recording.MatchGames[newMatch] = startedGame;

        if (gameEvent.MatchId is { } matchId && _recording.MatchGames.TryGetValue(matchId, out var matchGame)
            && gameEvent.Data.GetValueOrDefault("game") != matchGame)
            gameEvent = gameEvent with { Data = new Dictionary<string, string>(gameEvent.Data) { ["game"] = matchGame } };

        var matchSettings = _recording.OpenMatch?.MatchId == gameEvent.MatchId && gameEvent.MatchId is not null
            ? _recording.OpenMatchSettings ?? settings : settings;
        ObsOutcomeRule? outcome = null;
        MediaPlan? plan = null;
        if (gameEvent is { Type: "match_ended", MatchId: { } ended })
        {
            _recording.CloseMatch(ended);
            outcome = matchSettings.OutcomeOf(gameEvent);
            plan = PlanMedia(gameEvent, matchSettings);
        }

        // Replays are saved for the replay medium and as the clips of the highlight video: only while either is on for the game.
        var savesReplays = InScope(matchSettings.Replays, gameEvent) || InScope(matchSettings.Highlight, gameEvent);
        var rules = settings.Rules.Where(r => ObsSettings.Matches(r.Event, gameEvent) && (r.Action != "save_replay" || savesReplays)).ToList();
        foreach (var rule in rules.Where(r => r.DelaySeconds > 0))
        {
            var replay = rule.Action == "save_replay";
            var delay = TimeSpan.FromSeconds(rule.DelaySeconds);
            // Match-scoped saves report through the lifecycle so its delayed and file-action failures are reported together.
            var task = replay && gameEvent.MatchId is not null
                ? RunLaterAsync(delay, session => RunAsync(session, rule, gameEvent), replay)
                : Later(delay, session => RunAsync(session, rule, gameEvent), replay);
            if (replay && gameEvent.MatchId is { } match)
                lock (_recording.ReplayLock)
                {
                    if (!_recording.DelayedReplays.TryGetValue(match, out var pending))
                        _recording.DelayedReplays[match] = pending = [];
                    pending.RemoveAll(t => t.IsCompletedSuccessfully);
                    pending.Add(task);
                }
        }
        var recordingEnd = NotStopped;
        try
        {
            // The recording first: at match_ended it is stopped before a rule of the Player's can stop it, so its file is known.
            // The media of the ended Match (a move can take long) are handled after the rules: in the background when there is
            // later to report to, else before SendAsync returns, so their errors are not lost.
            try { recordingEnd = await RecordAsync(gameEvent, outcome, plan, fileActions, errors, cancellationToken) ?? NotStopped; }
            catch (Exception e) when (e is not OperationCanceledException) { errors.Add(e); }
            try { await RunNowAsync(rules.Where(r => r.DelaySeconds <= 0).ToList(), gameEvent, cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException) { errors.Add(e); }
        }
        // A recording whose stop failed still runs: its media wait for the retry at the next Match (StartLockedAsync).
        finally { if (outcome is not null && !StopRetried(gameEvent)) fileActions.Add(EndMedia(gameEvent, outcome, plan!, recordingEnd)); }
    }

    static readonly Task<Stopped?> NotStopped = Task.FromResult<Stopped?>(null);

    Task RunNowAsync(List<ObsRule> now, GameEvent gameEvent, CancellationToken cancellationToken) =>
        now.Count == 0 ? Task.CompletedTask : WithSessionAsync(now.Any(r => r.Action == "save_replay"), cancellationToken, async session =>
        {
            var errors = new List<ObsException>();
            foreach (var rule in now)
                try { await RunAsync(session, rule, gameEvent); }
                catch (ObsException e) { errors.Add(e); }
            if (errors.Count > 0) throw new ObsException(string.Join(" ", errors.Select(e => e.Message)),
                errors.Select(e => e.Code).FirstOrDefault(c => c is not null), errors.Any(e => e.Connection));
        });

    // At match_ended returns the end of its Match Recording (later for a Victory that keeps recording); null otherwise.
    async Task<Task<Stopped?>?> RecordAsync(GameEvent e, ObsOutcomeRule? outcome, MediaPlan? plan, List<Func<Task>> fileActions,
        List<Exception> errors, CancellationToken cancellationToken)
    {
        if (e.Type != "match_started" && outcome is null) return null;

        // The next Match needs its own recording: the last one, still running after its Victory, ends now.
        if (e.Type == "match_started") await _recording.EndNowAsync();
        await _recording.Gate.WaitAsync(cancellationToken);
        try
        {
            if (e is { Type: "match_started", MatchId: not null })
            {
                var superseded = _recording.OpenMatch;
                var previousSettings = _recording.OpenMatchSettings ?? settings;
                if (superseded?.MatchId is { } oldMatch)
                {
                    _recording.CloseMatch(oldMatch);
                    // The next start supplies the boundary time and the old start supplies the match metadata.
                    // The detector supplied no final result or kill count for this match.
                    var ended = new GameEvent("match_ended", oldMatch, e.Sequence, e.OccurredAt,
                        new Dictionary<string, string>(superseded.Data)
                        {
                            ["result"] = "unknown",
                            ["reason"] = ObsSettings.SupersededMatchReason,
                        });
                    var noEnd = previousSettings.OutcomeOf(ended);
                    var noEndPlan = PlanMedia(ended, previousSettings);
                    var stopped = NotStopped;
                    try { stopped = await EndImmediatelyLockedAsync(ended, noEnd, noEndPlan, cancellationToken); }
                    finally { if (!StopRetried(ended)) fileActions.Add(EndMedia(ended, noEnd, noEndPlan, stopped)); }
                }
                (_recording.OpenMatch, _recording.OpenMatchSettings) = (e, settings);
                await StartLockedAsync(e, fileActions, errors, cancellationToken);
            }
            else if (outcome is not null)
                return KeepsRecording(e, outcome, plan!.Settings)
                    ? EndLater(e, outcome, plan!)
                    : await EndImmediatelyLockedAsync(e, outcome, plan!, cancellationToken);
        }
        finally { _recording.Gate.Release(); }
        return null;
    }

    async Task StartLockedAsync(GameEvent e, List<Func<Task>> fileActions, List<Exception> errors, CancellationToken cancellationToken)
    {
        if (_recording.FailedStop is { } failed)
        {
            // Its media waited for this stop: now all of them, in the order of its end (EndMedia), as decided at its end: settings
            // saved since then (a highlight video turned off, ...) do not change what happens to its files.
            // The stop goes to the OBS that records the Match (RecordingObs), never to one the settings switched to since.
            var on = RecordingObs();
            try
            {
                var stopped = await StopLockedAsync(failed.Ended, failed.Outcome, failed.Plan, cancellationToken, retry: true);
                fileActions.Add(EndMedia(failed.Ended, failed.Outcome, failed.Plan, Task.FromResult<Stopped?>(stopped)));
            }
            catch (Exception x) when (!cancellationToken.IsCancellationRequested
                && (on != settings || x is ObsException { Code: OutputNotRunning }))
            {
                // When OBS changed, or the original OBS has no recording left to stop, abandon this retry and preserve its files.
                var matchId = failed.Ended.MatchId!;
                (_recording.FailedStop, _recording.Match, _recording.RecordedOn) = (null, null, null);
                lock (_recording.ReplayLock)
                {
                    _recording.Replays.Remove(matchId);
                    _recording.DelayedReplays.Remove(matchId);
                }
                errors.Add(new ObsException($"OBS {on.Host}:{on.Port} did not confirm the stop of the last Match Recording ({x.Message}). " +
                    $"MatchPulse left that Match's files as they are. The configured OBS is {settings.Host}:{settings.Port}."));
            }
        }
        if (_recording.ObsStopsSince is { } handoff)
        {
            // Only stop a recording that began before the handoff.
            _recording.ObsStopsSince = null;
            try
            {
                await using var obs = await ObsSession.ConnectAsync(RecordingObs(), false, cancellationToken);
                var since = DateTimeOffset.UtcNow - handoff;
                var status = await obs.RequestAsync("GetRecordStatus");
                var ran = TimeSpan.FromMilliseconds((long?)status?["outputDuration"] ?? 0);
                if ((bool?)status?["outputActive"] == true && ran > since)
                {
                    _recording.ObsStopsSince = handoff;
                    await obs.RequestAsync("StopRecord", alreadyDone: true);
                    _recording.ObsStopsSince = null;
                    log?.Invoke("Match Recording stopped at the start of the next Match: OBS did not stop it for its Outcome.");
                }
            }
            catch (Exception x) when (x is not OperationCanceledException && _recording.ObsStopsSince is null)
            {
                log?.Invoke($"Could not check that OBS stopped the Match Recording for its Outcome: {x.Message}");
            }
        }
        if (e.MatchId is not null && InScope(settings.Recording, e))
        {
            await using var obs = await ObsSession.ConnectAsync(settings, false, cancellationToken);
            try { await obs.RequestAsync("StartRecord"); }
            catch (ObsException x) when (x.Code == OutputRunning)
            {
                // OBS was already recording. Only a successful StartRecord gives this Match ownership of the file.
                return;
            }
            (_recording.Match, _recording.RecordedOn) = (e.MatchId, settings);
        }
    }

    /// <summary>The OBS that records the Match: the one it was started on (<see cref="MatchRecording.RecordedOn"/>) when a settings save
    /// switched to another OBS (host or port) since, so its stop never reaches a recording of the other OBS. On the same OBS the current
    /// settings, which may have a corrected password. Assumption: one host and port is one OBS instance.</summary>
    ObsSettings RecordingObs() =>
        _recording.RecordedOn is { } on && !(string.Equals(on.Host.Trim(), settings.Host.Trim(), StringComparison.OrdinalIgnoreCase) && on.Port == settings.Port)
            ? on : settings;

    // A Victory keeps recording long enough for the first stats, unless a configured rule stops it.
    bool KeepsRecording(GameEvent e, ObsOutcomeRule outcome, ObsSettings matchSettings) =>
        outcome.Condition != "no_end" && e.Data.GetValueOrDefault("result") == "victory" && VictorySecondsOf(e, matchSettings) > 0
        && (e.MatchId == _recording.Match || _recording.Match is null && outcome.Shortcut != "")
        && !settings.Rules.Any(r => r.Action == "stop_recording" && ObsSettings.Matches(r.Event, e));

    Task<Stopped?> EndLater(GameEvent e, ObsOutcomeRule outcome, MediaPlan plan)
    {
        var now = _recording.EndNow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ending = EndLaterAsync(e, outcome, plan, now.Task);
        _recording.Ending = ending;
        return ending;
    }

    // The seconds a Victory keeps recording, of the game of the ended Match; unknown game: VictorySeconds.
    int VictorySecondsOf(GameEvent e, ObsSettings matchSettings) => GameOf(e) switch
    {
        "redsec" => matchSettings.VictorySecondsRedsec,
        "multiplayer" => matchSettings.VictorySecondsMultiplayer,
        _ => 0
    };

    // Ends the Match Recording after VictorySeconds, or as soon as now completes.
    async Task<Stopped?> EndLaterAsync(GameEvent e, ObsOutcomeRule outcome, MediaPlan plan, Task now)
    {
        await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(VictorySecondsOf(e, plan.Settings))), now);
        await _recording.Gate.WaitAsync();
        try { return await EndLockedAsync(e, outcome, plan, CancellationToken.None); }
        // Decided under the gate, before the next Match can retry the stop.
        catch (Exception x) when (StopRetried(e)) { throw new StopRetriedException(x); }
        finally { _recording.Gate.Release(); }
    }

    // Keep an immediate shortcut failure with the lifecycle, just like a delayed one. A failed stop of an
    // owned recording still goes to the caller and holds the media for the next Match's retry.
    async Task<Task<Stopped?>> EndImmediatelyLockedAsync(GameEvent e, ObsOutcomeRule outcome, MediaPlan plan, CancellationToken cancellationToken)
    {
        try { return Task.FromResult(await EndLockedAsync(e, outcome, plan, cancellationToken)); }
        catch (Exception x) when (x is not OperationCanceledException && !StopRetried(e))
        {
            return Task.FromException<Stopped?>(x);
        }
    }

    // Runs the Outcome of the ended Match: stops its recording or presses the shortcut. Returns the recording MatchPulse stopped, if any:
    // with a shortcut, OBS ends the recording and MatchPulse keeps it.
    Task<Stopped?> EndLockedAsync(GameEvent e, ObsOutcomeRule outcome, MediaPlan plan, CancellationToken cancellationToken)
    {
        var ownsRecording = e.MatchId == _recording.Match;
        if (outcome.HandledByObs)
        {
            if (ownsRecording) _recording.FailedStop = (e, outcome, plan);
            if (outcome.Shortcut != "" && (ownsRecording || _recording.Match is null))
                (press ?? Hotkey.Press)(outcome.Shortcut);
            if (ownsRecording)
                (_recording.Match, _recording.FailedStop, _recording.ObsStopsSince) = (null, null, DateTimeOffset.UtcNow);
            return NotStopped;
        }
        return ownsRecording ? StopLockedAsync(e, outcome, plan, cancellationToken) : NotStopped;
    }

    async Task<Stopped?> StopLockedAsync(GameEvent e, ObsOutcomeRule outcome, MediaPlan plan, CancellationToken cancellationToken, bool retry = false)
    {
        string? path;
        _recording.FailedStop = (e, outcome, plan);
        await using (var obs = await ObsSession.ConnectAsync(RecordingObs(), false, cancellationToken))
            // A retry can release every held file action. Require OBS to confirm StopRecord succeeded.
            path = (string?)(await obs.RequestAsync("StopRecord", alreadyDone: !retry))?["outputPath"];
        (_recording.Match, _recording.FailedStop) = (null, null);
        if (retry)
            log?.Invoke("Match Recording stopped at the start of the next Match: stopping it at the end of its Match had failed.");
        else if (outcome.Condition == "no_end")
            log?.Invoke($"Match Recording {path} stopped: the Match had no end ({e.Data["reason"]}).");
        return new(path);
    }

    // The move's folder when the Outcome names none or it fills to "": named after the Outcome.
    static string DefaultFolder(ObsOutcomeRule outcome, ObsSettings settings) =>
        outcome.Condition switch
        {
            "victory" => "Victory",
            "kills" => $"{(outcome.Game == "redsec" ? settings.KillThresholdRedsec : settings.KillThresholdMultiplayer)}+ Kills",
            _ => "Other",
        };

    /// <summary>Moves or deletes the file of one medium (label: its name in messages, like "Match Recording") at path, as the Outcome says.
    /// The same for every medium: the folder is checked and filled (<see cref="MoveFolder"/>), a file of the same name there is kept
    /// (the moved one gets " (2)"), and a file OBS still writes is waited for. A deletion goes to the Recycle Bin, unless
    /// <paramref name="deletePermanently"/> (<see cref="ObsSettings.DeletePermanently"/>) says to delete the file for good.</summary>
    async Task ApplyAsync(ObsMediaAction action, string? path, GameEvent ended, string defaultFolder, string label, bool deletePermanently = false)
    {
        if (path is null || !File.Exists(path)) throw new ObsException($"{label} {path} is not on this PC, so its Outcome did not run.");
        path = Path.GetFullPath(path); // OBS reports paths with forward slashes
        // OBS may hold the file for a moment after StopRecord. Only a writer counts: readers (a virus scanner, Explorer) do not.
        for (var attempt = 1; ; attempt++)
            try { using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) break; }
            catch (IOException) when (attempt < 5) { await Task.Delay(1000); }
        if (action.Action == "move")
        {
            var folder = Directory.CreateDirectory(MoveFolder(action, ended, Path.GetDirectoryName(path)!, defaultFolder, $"{label} {path}")).FullName;
            var target = HighlightReel.FreePath(Path.Combine(folder, Path.GetFileName(path)));
            File.Move(path, target);
            log?.Invoke($"{label} moved to {target}");
            return;
        }
        await HighlightReel.DeleteAsync(path, recycle, log, deletePermanently);
    }

    /// <summary>The full path of the folder a move goes to: the Outcome's folder filled from the end of the Match, relative to
    /// <paramref name="baseFolder"/> or absolute; <paramref name="defaultFolder"/> when it fills to "". Throws when it is neither.</summary>
    static string MoveFolder(ObsMediaAction action, GameEvent ended, string baseFolder, string defaultFolder, string what)
    {
        var filled = ObsTemplate.Fill(action.Folder, ended);
        var root = Path.GetPathRoot(filled) ?? "";
        // "C:x" or "\\x" would depend on the current folder of a drive: only full paths and relative ones.
        if (root != "" && !Path.IsPathFullyQualified(filled))
            throw new ObsException($"{what} not moved: its folder {filled} is neither a full path nor relative.");
        // "." and ".." are dropped, so a relative folder stays inside the medium's folder.
        var segments = filled[root.Length..].Split('/', '\\').Select(SafeName).Where(s => s is not ("" or "." or "..")).ToArray();
        var relative = segments.Length == 0 && root == "" ? defaultFolder : Path.Combine([root, .. segments]);
        return Path.GetFullPath(Path.Combine(baseFolder, relative));
    }

    /// <summary>Connects and asks for the OBS version; throws when OBS cannot be reached or rejects the password.</summary>
    public static async Task<string> TestAsync(ObsSettings settings, CancellationToken cancellationToken)
    {
        await using var session = await ObsSession.ConnectAsync(settings, false, cancellationToken);
        return (string?)(await session.RequestAsync("GetVersion"))?["obsVersion"] ?? "?";
    }

    /// <summary>Starts the OBS virtual camera unless it runs; true when it was started. Throws when OBS cannot be reached.</summary>
    public static async Task<bool> StartVirtualCameraAsync(ObsSettings settings, CancellationToken cancellationToken)
    {
        await using var session = await ObsSession.ConnectAsync(settings, false, cancellationToken);
        if ((bool?)(await session.RequestAsync("GetVirtualCamStatus"))?["outputActive"] == true) return false;
        await session.RequestAsync("StartVirtualCam", alreadyDone: true);
        return true;
    }

    /// <summary>The OBS output (scaled) size, which the virtual camera sends. Throws when OBS cannot be reached.</summary>
    public static async Task<(int Width, int Height)> OutputSizeAsync(ObsSettings settings, CancellationToken cancellationToken)
    {
        await using var session = await ObsSession.ConnectAsync(settings, false, cancellationToken);
        var video = await session.RequestAsync("GetVideoSettings");
        return ((int?)video?["outputWidth"] ?? 0, (int?)video?["outputHeight"] ?? 0);
    }

    async Task RunAsync(ObsSession obs, ObsRule rule, GameEvent e)
    {
        if (rule.Action is "switch_scene" or "set_text" or "show_source" && rule.Param is "")
            throw new ObsException($"OBS rule {rule.Action} has no scene or source name.");
        switch (rule.Action)
        {
            case "start_recording": await obs.RequestAsync("StartRecord", alreadyDone: true); break;
            case "stop_recording": await obs.RequestAsync("StopRecord", alreadyDone: true); break;
            case "pause_recording": await obs.RequestAsync("PauseRecord", alreadyDone: true); break;
            case "resume_recording": await obs.RequestAsync("ResumeRecord", alreadyDone: true); break;
            case "split_recording": await obs.RequestAsync("SplitRecordFile"); break;
            case "record_chapter":
                await obs.RequestAsync("CreateRecordChapter", new JsonObject { ["chapterName"] = ObsTemplate.Fill(rule.Param is "" ? "Kill {kills}" : rule.Param, e) });
                break;
            case "start_replay_buffer": await obs.RequestAsync("StartReplayBuffer", alreadyDone: true); break;
            case "stop_replay_buffer": await obs.RequestAsync("StopReplayBuffer", alreadyDone: true); break;
            case "save_replay":
                try
                {
                    await obs.RequestAsync("SaveReplayBuffer");
                }
                catch (ObsException off) when (off.Code == OutputNotRunning)
                {
                    // The replay buffer was not running (e.g. no match_started in multiplayer): start it for the next kills.
                    await obs.RequestAsync("StartReplayBuffer", alreadyDone: true);
                    throw new ObsException("The replay buffer was off in OBS. MatchPulse started it now: this clip is missing, the next ones are saved.", OutputNotRunning);
                }
                if (rule.Param is "" && e.MatchId is null) break;
                var saved = await obs.WaitForReplayAsync();
                if (rule.Param is not "") saved = RenameReplay(saved, ObsTemplate.Fill(rule.Param, e));
                if (e.MatchId is { } match)
                    lock (_recording.ReplayLock)
                    {
                        if (!_recording.Replays.TryGetValue(match, out var list)) _recording.Replays[match] = list = [];
                        // One file once: OBS reports a save to every listener, and an old and a new sink share the Match after a settings save.
                        if (!list.Any(r => SamePath(r.Path, saved))) list.Add(new(saved, DateTimeOffset.Now));
                    }
                break;
            case "switch_scene": await obs.RequestAsync("SetCurrentProgramScene", new JsonObject { ["sceneName"] = rule.Param }); break;
            case "set_text":
                await obs.RequestAsync("SetInputSettings", new JsonObject
                {
                    ["inputName"] = rule.Param,
                    ["inputSettings"] = new JsonObject { ["text"] = ObsTemplate.Fill(rule.Text, e) },
                });
                break;
            case "show_source":
                var (scene, item) = await SceneItemAsync(obs, rule.Param);
                await SetEnabledAsync(obs, scene, item, true);
                if (rule.DurationSeconds > 0)
                    _ = Later(TimeSpan.FromSeconds(rule.DurationSeconds), hide => SetEnabledAsync(hide, scene, item, false), false);
                break;
            case "start_streaming": await obs.RequestAsync("StartStream", alreadyDone: true); break;
            case "stop_streaming": await obs.RequestAsync("StopStream", alreadyDone: true); break;
            default: throw new ObsException($"Unknown OBS action {rule.Action}.");
        }
    }

    static async Task<(string Scene, int Item)> SceneItemAsync(ObsSession obs, string source)
    {
        var scene = (string)(await obs.RequestAsync("GetCurrentProgramScene"))!["currentProgramSceneName"]!;
        var item = (int)(await obs.RequestAsync("GetSceneItemId", new JsonObject { ["sceneName"] = scene, ["sourceName"] = source }))!["sceneItemId"]!;
        return (scene, item);
    }

    static Task SetEnabledAsync(ObsSession obs, string scene, int item, bool enabled) =>
        obs.RequestAsync("SetSceneItemEnabled", new JsonObject { ["sceneName"] = scene, ["sceneItemId"] = item, ["sceneItemEnabled"] = enabled });

    Task Later(TimeSpan delay, Func<ObsSession, Task> action, bool replayEvents) =>
        Background(() => RunLaterAsync(delay, action, replayEvents));

    async Task RunLaterAsync(TimeSpan delay, Func<ObsSession, Task> action, bool replayEvents)
    {
        await Task.Delay(delay);
        await WithSessionAsync(replayEvents, CancellationToken.None, action);
    }

    async Task WithSessionAsync(bool replayEvents, CancellationToken cancellationToken, Func<ObsSession, Task> action)
    {
        // OBS broadcasts the saved path to every subscriber, without identifying the request that saved it.
        if (replayEvents) await _recording.ReplaySaveGate.WaitAsync(cancellationToken);
        try
        {
            await using var session = await ObsSession.ConnectAsync(settings, replayEvents, cancellationToken);
            await action(session);
        }
        finally { if (replayEvents) _recording.ReplaySaveGate.Release(); }
    }

    void Track(Task fileAction)
    {
        lock (_lock)
        {
            _fileActions.RemoveAll(t => t.IsCompleted);
            _fileActions.Add(fileAction);
        }
    }

    // Runs action on the thread pool and reports its result to later.
    Task Background(Func<Task> action) => Task.Run(async () =>
    {
        try
        {
            await action();
            later?.Invoke(this, null);
        }
        catch (Exception e)
        {
            later?.Invoke(this, e);
        }
    });

    /// <summary>The media of an ended Match, in one fixed order, so no file goes before what needs it:
    /// (1) its recording stopped or its shortcut pressed (<paramref name="recordingEnd"/>, later for a Victory that keeps recording),
    /// (2) its delayed replay saves done, (3) the highlight video built, (4) moved, (5) the replays moved or deleted, but only once the
    /// highlight video is built when there is one to build, (6) the recording moved or deleted. A medium that is off or not for the
    /// Match's game does nothing. A failed step leaves its files where they are, the next steps still run, and all errors are thrown
    /// at the end. Export cleanup for the Match's mode takes precedence after the finished highlight is in its destination.
    /// When the recording's stop failed, nothing
    /// runs until the next Match stopped it (<see cref="StopRetriedException"/>). A shortcut failure without an owned recording
    /// has no retry; the lifecycle collects its pending replay saves and preserves the files.</summary>
    Func<Task> EndMedia(GameEvent ended, ObsOutcomeRule outcome, MediaPlan plan, Task<Stopped?> recordingEnd)
    {
        var matchId = ended.MatchId!;
        // The plan belongs to this Match even when its stop is retried by a new sink.
        var (s, highlightOn, replaysOn, recordingOn) = plan;
        return async () =>
        {
            List<Exception> errors = [];
            Stopped? stopped = null;
            try { stopped = await recordingEnd; }
            // Its recording still runs: no file is touched now. The next Match retries the stop and then handles all media
            // of this Match, in this order (StartLockedAsync).
            catch (StopRetriedException retried) { ExceptionDispatchInfo.Throw(retried.InnerException!); }
            catch (Exception e) { errors.Add(e); }

            // Taken now (under the replay lock), so only one lifecycle, of the old or the new sink across a settings save, handles them.
            List<Task>? pending;
            lock (_recording.ReplayLock) _recording.DelayedReplays.Remove(matchId, out pending);
            if (pending is not null)
            {
                var saves = Task.WhenAll(pending);
                try { await saves; }
                catch (Exception e)
                {
                    if (saves.Exception is { } failures) errors.AddRange(failures.InnerExceptions);
                    else errors.Add(e);
                }
            }
            List<HighlightReel.Replay>? replays;
            lock (_recording.ReplayLock) _recording.Replays.Remove(matchId, out replays);

            if (recordingEnd.IsCompletedSuccessfully && replays is { Count: > 0 })
            {
                var build = s.BuildsHighlight(outcome) && highlightOn;
                // Only a highlight video built where its Outcome puts it releases its replays.
                var built = false;
                if (build)
                {
                    try { built = await BuildHighlightAsync(s, replays, ended, outcome, errors); }
                    catch (Exception e) { errors.Add(e); }
                }
                // Failed exports leave their inputs available for a retry.
                var cleanup = built && s.CleansUpExport(GameOf(ended));
                if ((!build || built) && (replaysOn || cleanup))
                    try
                    {
                        var action = cleanup ? new ObsMediaAction("delete") : outcome.Replays;
                        if (action.Action is "move" or "delete")
                            await ApplyReplaysAsync(action, replays, ended, DefaultFolder(outcome, s), s.DeletePermanently);
                    }
                    catch (Exception e) { errors.Add(e); }
            }

            if (stopped is not null && recordingOn && !outcome.HandledByObs && outcome.Recording.Action is "move" or "delete")
                try { await ApplyAsync(outcome.Recording, stopped.Path, ended, DefaultFolder(outcome, s), "Match Recording", s.DeletePermanently); }
                catch (Exception e) { errors.Add(e); }

            if (errors.Count == 1) ExceptionDispatchInfo.Throw(errors[0]);
            if (errors.Count > 1) throw new AggregateException(errors);
        };
    }

    // Builds the highlight video: into the Outcome's move folder (next to the replays, or absolute) when it moves it, else into the reel folder;
    // a file of the same name there stays (HighlightReel.FreePath). True when the video is where its Outcome puts it. A move folder that is
    // not valid is reported in errors and the video is built into the reel folder instead: false, so its replays stay.
    async Task<bool> BuildHighlightAsync(ObsSettings settings, List<HighlightReel.Replay> replays, GameEvent ended, ObsOutcomeRule outcome,
        List<Exception> errors)
    {
        var reelFolder = ObsTemplate.Fill(settings.ReelFolder, ended);
        var folder = reelFolder;
        var atTarget = true;
        if (outcome.Highlight.Action == "move" && replays.FirstOrDefault(r => File.Exists(r.Path)) is { } first)
            try
            {
                var replayFolder = Path.GetDirectoryName(Path.GetFullPath(first.Path))!;
                folder = MoveFolder(outcome.Highlight, ended, replayFolder, DefaultFolder(outcome, settings), "Highlight video");
            }
            catch (ObsException e) { errors.Add(e); atTarget = false; }
        var result = await HighlightReel.BuildWithResultAsync(replays, settings.ClipSeconds, ended.OccurredAt, ended.MatchId!, folder);
        log?.Invoke(FormatHighlightLog(result));
        return atTarget;
    }

    internal static string FormatHighlightLog(HighlightReel.BuildResult result) => result switch
    {
        { UsedCpuFallback: true, FallbackFrom: { } from } =>
            $"Highlight video {result.Path} (encoder: {result.Encoder}, CPU fallback after {from} failed: {result.FallbackReason})",
        { UsedCpuFallback: true } =>
            $"Highlight video {result.Path} (encoder: {result.Encoder}, CPU fallback: {result.FallbackReason ?? "no supported hardware encoder available"})",
        _ => $"Highlight video {result.Path} (encoder: {result.Encoder})",
    };

    /// <summary>The stop of a Match Recording failed and the next Match retries it (<see cref="MatchRecording.FailedStop"/>):
    /// the media lifecycle of its Match waits for that retry instead of running now.</summary>
    sealed class StopRetriedException(Exception inner) : Exception(inner.Message, inner);

    bool StopRetried(GameEvent ended) => ended.MatchId is { } id && _recording.FailedStop?.Ended.MatchId == id;

    // Check the whole group before deleting anything: a missing or locked replay keeps every replay of the group in place.
    // Moves still try each replay independently.
    async Task ApplyReplaysAsync(ObsMediaAction action, List<HighlightReel.Replay> replays, GameEvent ended, string defaultFolder, bool deletePermanently = false)
    {
        if (action.Action == "delete")
        {
            var missing = replays.Where(replay => !File.Exists(replay.Path))
                .Select(replay => $"Replay {replay.Path} is not on this PC, so its Outcome did not run.").ToArray();
            if (missing.Length > 0) throw new ObsException(string.Join(" ", missing));
            // The check is the real Windows delete access: renaming a file needs the same as deleting it, that every open
            // handle shares delete. So a program still writing the file, a reader that blocks the delete and one that lets
            // others read or write it are all caught, while a handle that shares delete (a virus scanner, Explorer) passes.
            // A file another program holds would fail mid-delete after the ones before it were gone, so the whole group is
            // checked first with the rename round trip, which leaves the file under its own name again.
            List<string> locked = [];
            foreach (var replay in replays)
            {
                // The access ApplyAsync's delete makes before deleting it: the rename passes when a writer's handle shares
                // delete (FileShare.ReadWrite | FileShare.Delete), but that writer still blocks this read open, whose share
                // mode does not include write. So the same open is probed here, before the first delete of the group.
                try { using (File.Open(replay.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) { } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { locked.Add(replay.Path); continue; }
                var probe = Path.Combine(Path.GetDirectoryName(replay.Path)!, $"{Path.GetFileName(replay.Path)}.{Guid.NewGuid():N}.chk");
                try
                {
                    File.Move(replay.Path, probe);
                    try { File.Move(probe, replay.Path); }
                    // The rename back failed: the file sits under probe, so that path is what stays open in the message.
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { locked.Add(probe); }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { locked.Add(replay.Path); }
            }
            if (locked.Count > 0)
                throw new ObsException(string.Join(" ",
                    locked.Select(path => $"Replay {path} is still open in another program, so no replay was deleted.")));
        }

        List<Exception> errors = [];
        foreach (var replay in replays)
            try { await ApplyAsync(action, replay.Path, ended, defaultFolder, "Replay", deletePermanently); }
            catch (Exception e) { errors.Add(e); }
        if (errors.Count > 0) throw new ObsException(string.Join(" ", errors.Select(e => e.Message)));
    }

    MediaPlan PlanMedia(GameEvent ended, ObsSettings matchSettings) => GameOf(ended) is "redsec" or "multiplayer"
        ? new(matchSettings, InScope(matchSettings.Highlight, ended), InScope(matchSettings.Replays, ended), InScope(matchSettings.Recording, ended))
        : new(matchSettings, false, false, false);

    /// <summary>Whether a medium is on for the event's game. The detector also emits multiplayer kills outside a Match.</summary>
    bool InScope(ObsMedia medium, GameEvent e) => medium.Enabled && (medium.Games == "both" || GameOf(e) == medium.Games);

    string? GameOf(GameEvent e) => e.Data.GetValueOrDefault("game")
        ?? (e switch
        {
            { MatchId: { } id } => _recording.MatchGames.GetValueOrDefault(id),
            { Type: "kill" } => "multiplayer",
            _ => null
        });

    static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return a == b; }
    }

    /// <summary>Renames the saved replay next to itself and returns the new path. Only possible when OBS runs on this PC.</summary>
    string RenameReplay(string path, string name)
    {
        if (!File.Exists(path)) throw new ObsException($"Saved replay {path} is not on this PC, so it cannot be renamed.");
        var safe = SafeName(name);
        var target = Path.Combine(Path.GetDirectoryName(path)!, safe + Path.GetExtension(path));
        for (var n = 2; File.Exists(target); n++)
            target = Path.Combine(Path.GetDirectoryName(path)!, $"{safe}-{n}{Path.GetExtension(path)}");
        File.Move(path, target);
        return target;
    }

    static string SafeName(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();

    public override string ToString() => $"OBS {settings.Host}:{settings.Port}";
}

/// <summary>The media of an ended Match as decided at its end: the settings of the sink that ended it (highlight video, export cleanup,
/// reel folder, ...) and which media were on for its game. Kept across a settings save while its recording's stop is retried.</summary>
internal sealed record MediaPlan(ObsSettings Settings, bool HighlightOn, bool ReplaysOn, bool RecordingOn);

/// <summary>Match boundaries, recordings and replay files shared between OBS sinks across settings saves.</summary>
public sealed class MatchRecording
{
    internal SemaphoreSlim DeliveryGate { get; } = new(1, 1);
    internal GameEvent? OpenMatch { get; set; }
    internal ObsSettings? OpenMatchSettings { get; set; }
    internal HashSet<string> ClosedMatches { get; } = [];

    internal void CloseMatch(string matchId)
    {
        ClosedMatches.Add(matchId);
        if (OpenMatch?.MatchId == matchId) (OpenMatch, OpenMatchSettings) = (null, null);
    }

    internal Lock ReplayLock { get; } = new();
    internal SemaphoreSlim ReplaySaveGate { get; } = new(1, 1);
    internal Dictionary<string, List<HighlightReel.Replay>> Replays { get; } = [];
    internal Dictionary<string, List<Task>> DelayedReplays { get; } = [];
    /// <summary>The game of each Match (from its match_started), for the media scope of events that do not name it (kill, ...).</summary>
    internal Dictionary<string, string> MatchGames { get; } = [];

    /// <summary>The Match whose recording MatchPulse started and has not stopped.</summary>
    public string? Match { get; set; }
    /// <summary>The connection of the OBS that MatchPulse started the last Match Recording on: its stop goes there, also after a settings save.</summary>
    internal ObsSettings? RecordedOn { get; set; }
    /// <summary>The next Match retries stopping this recording with its original Outcome, then handles its media as planned at its end.</summary>
    internal (GameEvent Ended, ObsOutcomeRule Outcome, MediaPlan Plan)? FailedStop { get; set; }
    /// <summary>When the Outcome of the last Match left stopping the recording to OBS; the next Match checks that OBS did.</summary>
    public DateTimeOffset? ObsStopsSince { get; set; }
    /// <summary>Held while an ObsSink changes the Match Recording: after a settings save, the old and the new one may run at once.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);
    /// <summary>The recording still running after a Victory (<see cref="ObsSettings.VictorySeconds"/>): completes once it was ended.</summary>
    public Task? Ending { get; set; }
    /// <summary>Completing it ends <see cref="Ending"/> without waiting any longer.</summary>
    public TaskCompletionSource? EndNow { get; set; }

    /// <summary>Ends a recording still running after a Victory now, and waits until it was ended. Its errors are reported by its ObsSink.</summary>
    public async Task EndNowAsync()
    {
        if (Ending is not { } ending) return;
        EndNow?.TrySetResult();
        await ending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}

/// <summary>Placeholders in OBS texts, chapter names and replay file names.</summary>
public static class ObsTemplate
{
    /// <summary>{kills} the Player's kills so far in the Match (outside a Match: since the last one; from <c>data.kills</c> of
    /// kill and match_ended, 0 otherwise), {n} the event's sequence,
    /// {match} the first 8 characters of the matchId (or "mp"), {result} of a match_ended, {mode} and {map} of a match_started (the Match Name),
    /// {date} and {time} of the event.</summary>
    public static string Fill(string template, GameEvent e) => template
        .Replace("{kills}", Kills(e))
        .Replace("{n}", e.Sequence.ToString(CultureInfo.InvariantCulture))
        .Replace("{match}", e.MatchId is { } id ? id[..Math.Min(8, id.Length)] : "mp")
        .Replace("{result}", e.Data.GetValueOrDefault("result", ""))
        .Replace("{mode}", e.Data.GetValueOrDefault("mode", ""))
        .Replace("{map}", e.Data.GetValueOrDefault("map", ""))
        .Replace("{date}", e.OccurredAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
        .Replace("{time}", e.OccurredAt.ToString("HH-mm-ss", CultureInfo.InvariantCulture));

    static string Kills(GameEvent e) => e.Data.GetValueOrDefault("kills", "0");
}

/// <param name="Code">OBS's request status code when OBS answered (the connection worked), else null.</param>
/// <param name="connection">OBS refused or closed the connection; otherwise an action failed (a rule, a file, ffmpeg).</param>
public sealed class ObsException(string message, int? code = null, bool connection = false) : Exception(message)
{
    public bool Connection => connection;
    public int? Code => code;
}

/// <summary>A minimal OBS WebSocket v5 session: Hello, Identify (with the password if OBS asks), then requests in order.</summary>
public sealed class ObsSession : IAsyncDisposable
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5), ReplayTimeout = TimeSpan.FromSeconds(15);
    const int OutputEvents = 1 << 6;
    const int OutputRunning = 500, OutputNotRunning = 501, OutputPaused = 502, OutputNotPaused = 503;

    readonly ClientWebSocket _socket = new();
    readonly Queue<JsonNode> _events = new();
    readonly CancellationToken _cancel;

    ObsSession(CancellationToken cancel) => _cancel = cancel;

    /// <param name="outputEvents">Subscribe to output events (needed to learn the file of a saved replay).</param>
    public static async Task<ObsSession> ConnectAsync(ObsSettings settings, bool outputEvents, CancellationToken cancellationToken)
    {
        var session = new ObsSession(cancellationToken);
        try
        {
            using var timeout = session.Deadline(Timeout);
            session._socket.Options.AddSubProtocol("obswebsocket.json");
            await session._socket.ConnectAsync(new Uri($"ws://{settings.Host}:{settings.Port}"), timeout.Token);
            var hello = await session.ReceiveAsync(timeout.Token);
            var identify = new JsonObject { ["rpcVersion"] = 1, ["eventSubscriptions"] = outputEvents ? OutputEvents : 0 };
            if (hello["d"]?["authentication"] is { } auth)
                identify["authentication"] = Authentication(settings.Password, (string)auth["salt"]!, (string)auth["challenge"]!);
            await session.SendAsync(1, identify, timeout.Token);
            if ((int?)(await session.ReceiveAsync(timeout.Token))["op"] != 2) throw new ObsException("OBS did not accept the connection.", connection: true);
            return session;
        }
        catch
        {
            session._socket.Dispose();
            throw;
        }
    }

    /// <summary>Sends one request and returns its response data. Throws <see cref="ObsException"/> when it fails.</summary>
    /// <param name="alreadyDone">OBS answering "already running / not running / paused / not paused" counts as done.</param>
    public async Task<JsonNode?> RequestAsync(string type, JsonObject? data = null, bool alreadyDone = false)
    {
        using var timeout = Deadline(Timeout);
        var id = Guid.NewGuid().ToString("N");
        await SendAsync(6, new JsonObject { ["requestType"] = type, ["requestId"] = id, ["requestData"] = data }, timeout.Token);
        while (true)
        {
            var message = await ReceiveAsync(timeout.Token);
            if ((int?)message["op"] == 5) { _events.Enqueue(message["d"]!); continue; }
            if ((int?)message["op"] != 7 || (string?)message["d"]?["requestId"] != id) continue;
            var status = message["d"]!["requestStatus"]!;
            var code = (int?)status["code"] ?? 0;
            if ((bool?)status["result"] == true || alreadyDone && code is OutputRunning or OutputNotRunning or OutputPaused or OutputNotPaused)
                return message["d"]!["responseData"];
            throw new ObsException($"OBS {type} failed: {(string?)status["comment"] ?? "code " + code}.", code);
        }
    }

    /// <summary>Waits for OBS to report the saved replay file (needs <c>outputEvents</c>).</summary>
    public async Task<string> WaitForReplayAsync()
    {
        using var timeout = Deadline(ReplayTimeout);
        while (true)
        {
            var e = _events.Count > 0 ? _events.Dequeue() : (await ReceiveAsync(timeout.Token)) is { } m && (int?)m["op"] == 5 ? m["d"]! : null;
            if ((string?)e?["eventType"] == "ReplayBufferSaved") return (string)e!["eventData"]!["savedReplayPath"]!;
        }
    }

    /// <summary>OBS WebSocket v5: base64(sha256(base64(sha256(password + salt)) + challenge)).</summary>
    public static string Authentication(string password, string salt, string challenge)
    {
        var secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
    }

    CancellationTokenSource Deadline(TimeSpan after)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cancel);
        cts.CancelAfter(after);
        return cts;
    }

    Task SendAsync(int op, JsonObject data, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["op"] = op, ["d"] = data }.ToJsonString()), WebSocketMessageType.Text, true, ct);

    async Task<JsonNode> ReceiveAsync(CancellationToken ct)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new ObsException(_socket.CloseStatus == (WebSocketCloseStatus)4009 ? "OBS rejected the password." : $"OBS closed the connection: {_socket.CloseStatusDescription}", connection: true);
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return JsonNode.Parse(message.ToArray())!;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = Deadline(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch (Exception) { }
        _socket.Dispose();
    }
}
