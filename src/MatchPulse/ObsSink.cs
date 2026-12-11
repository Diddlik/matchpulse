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
/// With <see cref="ObsSettings.HighlightReel"/>, the replays saved in a Match are joined into a video at <c>match_ended</c>
/// (see <see cref="HighlightReel"/>). With <see cref="ObsSettings.RecordMatches"/>, each Match is recorded and its Outcome runs at its end.
/// What is worth a line in the log (a highlight video, a moved recording, ...) goes to <paramref name="log"/>.
/// <paramref name="recycle"/> replaces the Recycle Bin, <paramref name="press"/> the key press of a shortcut in tests.
/// <paramref name="recording"/> keeps the Match Recording across settings saves, which build a new ObsSink.
/// Disposing waits for the Outcome's file actions still running (the Event Dispatcher does so when it completes or replaces the sink).
public sealed class ObsSink(ObsSettings settings, Action<IEventSink, Exception?>? later = null, Action<string>? log = null,
    Func<string, Task>? recycle = null, Action<string>? press = null, MatchRecording? recording = null) : IEventSink, IAsyncDisposable
{
    public ObsSettings Settings => settings;

    readonly Lock _lock = new();
    // Per Match: the next Match may start before a highlight video has taken its replays (2026-12-06 23:23:55).
    readonly Dictionary<string, List<HighlightReel.Replay>> _replays = [];

    const int ReplayBufferOff = 501; // OBS: OutputNotRunning

    readonly MatchRecording _recording = recording ?? new();
    readonly List<Task> _fileActions = []; // under _lock

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (_lock) pending = [.. _fileActions];
        await Task.WhenAll(pending); // Background reports their errors to later
    }

    public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
    {
        var rules = settings.Rules.Where(r => ObsSettings.Matches(r.Event, gameEvent)).ToList();
        // Replays saved later for match_ended (e.g. a delayed REDSEC victory) still go into its highlight video.
        var delayedReplays = rules.Where(r => r.DelaySeconds > 0)
            .Select(rule => (rule, task: Later(TimeSpan.FromSeconds(rule.DelaySeconds), session => RunAsync(session, rule, gameEvent), rule.Action == "save_replay")))
            .Where(x => x.rule.Action == "save_replay").Select(x => x.task).ToList();
        try
        {
            // The recording first: at match_ended it is stopped before a rule of the Player's can stop it, so its file is known.
            // Its file action (a move can take long) runs after the rules: in the background when there is later to report
            // to, else before SendAsync returns, so its error is not lost.
            Func<Task>? fileAction = null;
            List<Exception> errors = [];
            try { fileAction = await RecordAsync(gameEvent, cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException) { errors.Add(e); }
            try { await RunNowAsync(rules.Where(r => r.DelaySeconds <= 0).ToList(), gameEvent, cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException) { errors.Add(e); }
            if (fileAction is not null && later is not null) Track(Background(fileAction));
            else if (fileAction is not null)
                try { await fileAction(); }
                catch (Exception e) { errors.Add(e); }
            if (errors.Count == 1) ExceptionDispatchInfo.Throw(errors[0]);
            if (errors.Count > 1) throw new AggregateException(errors);
        }
        finally { if (gameEvent is { Type: "match_ended", MatchId: { } matchId }) Reel(gameEvent, matchId, delayedReplays); }
    }

    async Task RunNowAsync(List<ObsRule> now, GameEvent gameEvent, CancellationToken cancellationToken)
    {
        if (now.Count == 0) return;

        await using var session = await ObsSession.ConnectAsync(settings, now.Any(r => r.Action == "save_replay"), cancellationToken);
        var errors = new List<Exception>();
        foreach (var rule in now)
            try { await RunAsync(session, rule, gameEvent); }
            catch (Exception e) when (e is ObsException) { errors.Add(e); }
        if (errors.Count > 0) throw new ObsException(string.Join(" ", errors.Select(e => e.Message)), errors.OfType<ObsException>().Select(e => e.Code).FirstOrDefault(c => c is not null));
    }

    // Match Recording: started at match_started of a selected game, stopped at its match_ended, which then runs its Outcome.
    // A Match without end (no match_ended, or one for a closed game or a stopped MatchPulse) is stopped and logged, without Outcome.
    // Returns the Outcome's file action, if any.
    // The old and the new ObsSink of a settings save share the Match Recording: one changes it at a time.
    async Task<Func<Task>?> RecordAsync(GameEvent e, CancellationToken cancellationToken)
    {
        await _recording.Gate.WaitAsync(cancellationToken);
        try { return await RecordLockedAsync(e, cancellationToken); }
        finally { _recording.Gate.Release(); }
    }

    async Task<Func<Task>?> RecordLockedAsync(GameEvent e, CancellationToken cancellationToken)
    {
        if (e.Type == "match_started")
        {
            var record = settings.RecordMatches && (settings.RecordGames == "both" || e.Data.GetValueOrDefault("game") == settings.RecordGames);
            if (_recording.Match is not null)
            {
                await using var obs = await ObsSession.ConnectAsync(settings, false, cancellationToken);
                await obs.RequestAsync("StopRecord", alreadyDone: true);
                log?.Invoke(_recording.StopFailed
                    ? "Match Recording stopped at the start of the next Match: stopping it at the end of its Match had failed."
                    : "Match Recording stopped at the start of the next Match: its Match had no end.");
                (_recording.Match, _recording.StopFailed) = (null, false);
            }
            else if (_recording.ObsStopsSince is { } handoff)
            {
                // Checked once: OBS not answering counts as not recording. Only the recording of the last Match is stopped,
                // not one the Player started after it (it ran for less time than has passed since the handoff).
                _recording.ObsStopsSince = null;
                try
                {
                    await using var obs = await ObsSession.ConnectAsync(settings, false, cancellationToken);
                    var since = DateTimeOffset.UtcNow - handoff; // before asking, so a recording from before the handoff ran longer
                    var status = await obs.RequestAsync("GetRecordStatus");
                    var ran = TimeSpan.FromMilliseconds((long?)status?["outputDuration"] ?? 0);
                    if ((bool?)status?["outputActive"] == true && ran > since)
                    {
                        await obs.RequestAsync("StopRecord", alreadyDone: true);
                        log?.Invoke("Match Recording stopped at the start of the next Match: OBS did not stop it for its Outcome.");
                    }
                }
                catch (Exception x) when (x is not OperationCanceledException)
                {
                    log?.Invoke($"Could not check that OBS stopped the Match Recording for its Outcome: {x.Message}");
                }
            }
            if (!record) return null;
            await using (var obs = await ObsSession.ConnectAsync(settings, false, cancellationToken))
                await obs.RequestAsync("StartRecord", alreadyDone: true);
            _recording.Match = e.MatchId;
        }
        // An Outcome handled by OBS presses its shortcut also without Match Recording (RecordMatches off).
        else if (e is { Type: "match_ended", MatchId: { } match } && (match == _recording.Match || !settings.RecordMatches))
        {
            var withoutEnd = e.Data.GetValueOrDefault("reason") is "game_exited" or "stopped";
            var (name, outcome) = settings.OutcomeOf(e);
            if (!withoutEnd && outcome.Handler == "obs")
            {
                if (outcome.Shortcut != "") (press ?? Hotkey.Press)(outcome.Shortcut); // OBS stops the recording itself
                if (match == _recording.Match) (_recording.Match, _recording.ObsStopsSince) = (null, DateTimeOffset.UtcNow);
                return null;
            }
            if (match != _recording.Match) return null;
            string? path;
            _recording.StopFailed = true; // until StopRecord succeeded
            await using (var obs = await ObsSession.ConnectAsync(settings, false, cancellationToken))
                path = (string?)(await obs.RequestAsync("StopRecord", alreadyDone: true))?["outputPath"];
            (_recording.Match, _recording.StopFailed) = (null, false);
            if (withoutEnd) log?.Invoke($"Match Recording {path} stopped: the Match had no end ({e.Data["reason"]}).");
            else if (outcome.FileAction != "keep")
            {
                if (path is null || !File.Exists(path)) throw new ObsException($"Match Recording {path} is not on this PC, so its Outcome did not run.");
                return () => ApplyAsync(outcome, path, e, name switch { "victory" => "Victory", "kills" => $"{settings.KillThreshold}+ Kills", _ => "Other" });
            }
        }
        return null;
    }

    // Moves or deletes the Match Recording at path; defaultFolder is the move's folder when the Outcome names none or it fills to "".
    async Task ApplyAsync(ObsOutcome outcome, string path, GameEvent ended, string defaultFolder)
    {
        path = Path.GetFullPath(path); // OBS reports paths with forward slashes
        // OBS may hold the file for a moment after StopRecord. Only a writer counts: readers (a virus scanner, Explorer) do not.
        for (var attempt = 1; ; attempt++)
            try { using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) break; }
            catch (IOException) when (attempt < 5) { await Task.Delay(1000); }
        if (outcome.FileAction == "move")
        {
            var filled = ObsTemplate.Fill(outcome.Folder, ended);
            var root = Path.GetPathRoot(filled) ?? "";
            // "C:x" or "\\x" would depend on the current folder of a drive: only full paths and relative ones.
            if (root != "" && !Path.IsPathFullyQualified(filled))
                throw new ObsException($"Match Recording {path} not moved: its folder {filled} is neither a full path nor relative.");
            // "." and ".." are dropped, so a relative folder stays inside the recording's folder.
            var segments = filled[root.Length..].Split('/', '\\').Select(SafeName).Where(s => s is not ("" or "." or "..")).ToArray();
            var relative = segments.Length == 0 && root == "" ? defaultFolder : Path.Combine([root, .. segments]);
            var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, relative)).FullName;
            var name = Path.GetFileNameWithoutExtension(path);
            var target = Path.Combine(folder, Path.GetFileName(path));
            for (var n = 2; File.Exists(target); n++) target = Path.Combine(folder, $"{name} ({n}){Path.GetExtension(path)}");
            File.Move(path, target);
            log?.Invoke($"Match Recording moved to {target}");
            return;
        }
        try { await (recycle ?? HighlightReel.RecycleFileAsync)(path); }
        catch (TooBigForRecycleBinException e)
        {
            if (!settings.DeleteTooBig)
            {
                log?.Invoke($"Match Recording {path} kept: it could not go to the Recycle Bin ({e.Message}).");
                return;
            }
            File.Delete(path);
            log?.Invoke($"Match Recording {path} deleted for good: it could not go to the Recycle Bin ({e.Message}).");
        }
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
                catch (ObsException off) when (off.Code == ReplayBufferOff)
                {
                    // The replay buffer was not running (e.g. no match_started in multiplayer): start it for the next kills.
                    await obs.RequestAsync("StartReplayBuffer", alreadyDone: true);
                    throw new ObsException("The replay buffer was off in OBS. MatchPulse started it now: this clip is missing, the next ones are saved.", ReplayBufferOff);
                }
                if (rule.Param is "" && !settings.HighlightReel) break;
                var saved = await obs.WaitForReplayAsync();
                if (rule.Param is not "") saved = RenameReplay(saved, ObsTemplate.Fill(rule.Param, e));
                if (settings.HighlightReel && e.MatchId is { } match)
                    lock (_lock)
                    {
                        if (!_replays.TryGetValue(match, out var list)) _replays[match] = list = [];
                        list.Add(new(saved, DateTimeOffset.Now));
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

    Task Later(TimeSpan delay, Func<ObsSession, Task> action, bool replayEvents) => Background(async () =>
    {
        await Task.Delay(delay);
        await using var session = await ObsSession.ConnectAsync(settings, replayEvents, CancellationToken.None);
        await action(session);
    });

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

    // The Match ended: builds its highlight video in the background.
    void Reel(GameEvent ended, string matchId, List<Task> delayedReplays)
    {
        if (!settings.HighlightReel)
        {
            lock (_lock) _replays.Remove(matchId);
            return;
        }
        _ = Task.Run(async () =>
        {
            await Task.WhenAll(delayedReplays); // they report their own errors
            List<HighlightReel.Replay>? replays;
            lock (_lock) _replays.Remove(matchId, out replays);
            if (replays is null) return;
            try
            {
                var reel = await HighlightReel.BuildAsync(replays, settings.ClipSeconds, ended.OccurredAt, matchId, ObsTemplate.Fill(settings.ReelFolder, ended));
                log?.Invoke($"Highlight video {reel}");
                if (settings.DeleteReplays) await HighlightReel.RecycleAsync(replays, recycle);
                later?.Invoke(this, null);
            }
            catch (Exception e)
            {
                later?.Invoke(this, e);
            }
        });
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

/// <summary>The Match Recording that MatchPulse started, kept outside <see cref="ObsSink"/> so a settings save does not lose it.</summary>
public sealed class MatchRecording
{
    /// <summary>The Match whose recording MatchPulse started and has not stopped.</summary>
    public string? Match { get; set; }
    /// <summary>Stopping the recording at the end of its Match failed; the next Match stops it.</summary>
    public bool StopFailed { get; set; }
    /// <summary>When the Outcome of the last Match left stopping the recording to OBS; the next Match checks that OBS did.</summary>
    public DateTimeOffset? ObsStopsSince { get; set; }
    /// <summary>Held while an ObsSink changes the Match Recording: after a settings save, the old and the new one may run at once.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);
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
public sealed class ObsException(string message, int? code = null) : Exception(message)
{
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
            if ((int?)(await session.ReceiveAsync(timeout.Token))["op"] != 2) throw new ObsException("OBS did not accept the connection.");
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
                throw new ObsException(_socket.CloseStatus == (WebSocketCloseStatus)4009 ? "OBS rejected the password." : $"OBS closed the connection: {_socket.CloseStatusDescription}");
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
