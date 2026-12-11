namespace Syzygy.Client;

/// <summary>Simple rolling file log plus an in-memory "recent activity" list for the UI. Never pass tokens here.</summary>
public static class Log
{
    const long MaxBytes = 1_000_000;
    static readonly object Gate = new();
    static readonly string Dir = Path.Combine(AppPaths.DataDir, "logs");
    static readonly string FilePath = Path.Combine(Dir, "client.log");
    static readonly LinkedList<string> Recent = new();

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    // Expected HTTP failures (404/403/429) are one line; everything else keeps its stack trace.
    public static void Error(string msg, Exception? ex = null) =>
        Write(Feedback.IsExpectedHttp(ex) ? "WARN" : "ERROR", ex is null ? msg : $"{msg}: {(Feedback.IsExpectedHttp(ex) ? ex.Message : ex.ToString())}");

    static readonly RateLimiter ActivityLimiter = new(TimeSpan.FromSeconds(10));

    /// <summary>Like <see cref="Activity"/>, but repeats of the same key within 10 s collapse into "(and N more)" on the next one.</summary>
    public static void ActivityLimited(string msg, string? key = null)
    {
        if (ActivityLimiter.Offer(msg, key) is { } m) Activity(m);
    }

    /// <summary>Logs and also shows in the status window's activity list.</summary>
    public static void Activity(string msg)
    {
        Write("INFO", msg);
        lock (Gate)
        {
            Recent.AddFirst($"{DateTime.Now:HH:mm:ss}  {Clean(msg)}");
            if (Recent.Count > 200) Recent.RemoveLast();
        }
    }

    public static string[] RecentActivity()
    {
        lock (Gate) return [.. Recent];
    }

    // Cloud names and server error text end up in messages: no CR/LF or bidi tricks may forge log lines.
    static string Clean(string s) => string.Create(s.Length, s, (span, src) => { for (var i = 0; i < src.Length; i++) span[i] = Pure.IsControl(src[i]) ? ' ' : src[i]; });

    static void Write(string level, string msg)
    {
        msg = Clean(msg);
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                {
                    File.Move(FilePath, FilePath + ".1", overwrite: true);
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}{Environment.NewLine}");
            }
            catch { /* logging must never break the app */ }
        }
    }
}

public static class AppPaths
{
    public static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Syzygy");
}
