using Microsoft.Extensions.Logging;

namespace MatchPulse;

internal sealed class CaptureProtectionLog(ILogger log)
{
    IntPtr _window;
    string? _state;

    public void Observe(IntPtr window, string state, bool foreground, bool active, bool inMatch, GameEvent? lastEvent)
    {
        if (_window == window && _state == state) return;

        var previous = _window == window && _state != null ? _state : "first observation";
        log.LogInformation("bf6 capture protection: {Previous} -> {State}; window {Window}, foreground {Foreground}, watcher active {Active}, match detected {InMatch}, last game event {Event} at {EventTime:O}",
            previous, state, window, foreground, active, inMatch, lastEvent?.Type ?? "none", lastEvent?.OccurredAt);
        _window = window;
        _state = state;
    }
}
