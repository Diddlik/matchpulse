using System.Globalization;
using Xunit.Abstractions;

namespace MatchPulse.Tests;

// Evaluates whole REDSEC recordings, which are far too large for the repository. It does nothing unless MATCHPULSE_SAMPLES
// names a folder; see docs/poc/01-report.md, "Evaluating recordings". It judges nothing by itself: whether a value is
// right shows only in the video.
public class SampleRecordingTests(ITestOutputHelper output)
{
    static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Recordings_are_evaluated_check_by_check()
    {
        if (Environment.GetEnvironmentVariable("MATCHPULSE_SAMPLES") is not { Length: > 0 } folder) return;
        var language = Environment.GetEnvironmentVariable("MATCHPULSE_SAMPLES_LANGUAGE") is { Length: > 0 } set ? set : "de";
        var pattern = Environment.GetEnvironmentVariable("MATCHPULSE_SAMPLES_FILES") is { Length: > 0 } files ? files : "*";
        var videos = Directory.GetFiles(folder, pattern).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".mkv" or ".mp4" or ".webm").Order().ToList();
        Assert.NotEmpty(videos);
        var results = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "TestResults", "samples")).FullName;

        // Decoding uses several threads per video already.
        Parallel.ForEach(videos, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 8) }, video =>
        {
            var summary = Evaluate(video, language, Path.Combine(results, Path.GetFileName(video) + ".csv"));
            lock (output) output.WriteLine(summary);
        });
        output.WriteLine($"Every check: {results}");
    }

    // Writes one line per check and returns what was confirmed, with the unread stretches in between.
    static string Evaluate(string video, string language, string csv)
    {
        var detector = new MatchDetector(gameLanguage: language);
        PlayerState? state = null;
        detector.StateChanged += s => state = s;
        using var checks = new StreamWriter(csv);
        checks.WriteLine("seconds,plates,health,events,state");
        var summary = new List<(double At, string Text)>();
        var (count, read, end) = (0, 0, 0.0);
        double? unreadSince = null;
        var (size, last) = ("", (PlayerState?)null);
        void Unread(double until)
        {
            if (unreadSince is { } since && until - since >= 1)
                summary.Add((since, string.Create(CultureInfo.InvariantCulture, $"no health read for {until - since:F1} s")));
            unreadSince = null;
        }
        foreach (var frame in ReplayFrameSource.Read(video, Start, checksPerSecond: 10))
            using (frame.Image)
            {
                var at = (frame.Timestamp - Start).TotalSeconds;
                var events = detector.Process(frame);
                if (events.Any(e => e.Type is "match_started" or "match_ended")) state = last = null; // the state ends with the Match
                var (plates, health) = detector.LastReading;
                var shown = state is null ? "" : $"{state.Plates?.ToString() ?? "?"} plates {state.Health ?? "?"}{(state.Dead ? " dead" : "")}";
                checks.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{at:F2},{plates},{health},{string.Join(' ', events.Select(e => e.Type))},{shown}"));

                foreach (var e in events) summary.Add(((e.OccurredAt - Start).TotalSeconds, $"{e.Type} {string.Join(' ', e.Data.Values)}"));
                if (state != last) summary.Add((at, $"state: {shown}"));
                last = state;
                if (health is null) unreadSince ??= at;
                else
                {
                    Unread(at);
                    read++;
                }
                end = at;
                count++;
                size = $"{frame.Image.Width}x{frame.Image.Height}";
            }
        Unread(end);
        return $"{Path.GetFileName(video)}: {size}, {count} checks, health read in {read}\n{string.Join('\n', summary.OrderBy(l => l.At).Select(l => string.Create(CultureInfo.InvariantCulture, $"  {l.At,8:F1} s  {l.Text}")))}\n";
    }
}
