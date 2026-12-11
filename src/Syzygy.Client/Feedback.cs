using System.Diagnostics;
using System.Net;

namespace Syzygy.Client;

/// <summary>Pure helpers for sync feedback: status text, activity rate limiting, HTTP error classification.</summary>
public static class Feedback
{
    public static string Checking(int received) => received > 0 ? $"Checking for changes… {received:N0} received" : "Checking for changes…";
    public static string Applying(int done, int total) => $"Applying {done:N0} of {total:N0} changes…";
    public static string LargeChangeSet(int total, string provider) => $"Applying {total:N0} changes from {provider}…";
    public static string SkippedDeleted(int n, string provider) => $"Skipped {n:N0} file{(n == 1 ? "" : "s")} already deleted in {provider}";

    public static bool IsNotFound(Exception? ex) => ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound };

    /// <summary>Failures that are routine (deleted in cloud, not downloadable, throttled): logged as one line without a stack trace.</summary>
    public static bool IsExpectedHttp(Exception? ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests };
}

/// <summary>Lets one message per key through per window; the next one after the window carries "(and N more)".</summary>
public sealed class RateLimiter(TimeSpan window, Func<DateTime>? now = null)
{
    readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    readonly Dictionary<string, (DateTime Last, int Suppressed)> _state = [];

    public string? Offer(string message, string? key = null)
    {
        lock (_state)
        {
            key ??= message;
            var t = _now();
            if (_state.Count > 500) _state.Clear();
            if (_state.TryGetValue(key, out var s) && t - s.Last < window)
            {
                _state[key] = (s.Last, s.Suppressed + 1);
                return null;
            }
            _state[key] = (t, 0);
            return s.Suppressed > 0 ? $"{message} (and {s.Suppressed:N0} more)" : message;
        }
    }
}

/// <summary>Calls <paramref name="set"/> with the "Applying x of y" text at most once per interval (the final item always reports).</summary>
public sealed class ApplyProgress(Action<string> set, int total, int intervalMs = 250, Func<long>? clockMs = null)
{
    readonly Func<long> _clock = clockMs ?? (() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);
    long _last = long.MinValue;

    public void Report(int done)
    {
        var t = _clock();
        if (done < total && _last != long.MinValue && t - _last < intervalMs) return;
        _last = t;
        set(Feedback.Applying(done, total));
    }
}
