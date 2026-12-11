using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Syzygy.Client;

/// <summary>settings.json; the device token is stored DPAPI-protected (CurrentUser). Thread-safe.</summary>
public sealed class Settings
{
    public const double MinPollSeconds = 2.5;
    static readonly string FilePath = Path.Combine(AppPaths.DataDir, "settings.json");
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    readonly object _gate = new();

    string _serverUrl = "";
    string _deviceToken = "";
    double _poll = 5;
    string _syncRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Syzygy");
    bool _startAtLogin;

    public string ServerUrl { get { lock (_gate) return _serverUrl; } }
    public string DeviceToken { get { lock (_gate) return _deviceToken; } }
    public double PollIntervalSeconds { get { lock (_gate) return _poll; } }
    public string SyncRootPath { get { lock (_gate) return _syncRoot; } }
    public bool StartAtLogin { get { lock (_gate) return _startAtLogin; } }
    public bool IsPaired => ServerUrl.Length > 0 && DeviceToken.Length > 0;

    // On-disk shape. deviceToken holds base64(DPAPI(token)).
    sealed record Dto(string? ServerUrl, string? DeviceToken, double PollIntervalSeconds, string? SyncRootPath, bool StartAtLogin);

    public static Settings Load()
    {
        var s = new Settings();
        try
        {
            if (File.Exists(FilePath))
            {
                var d = JsonSerializer.Deserialize<Dto>(File.ReadAllText(FilePath), Json);
                if (d is not null)
                {
                    s._serverUrl = d.ServerUrl ?? "";
                    s._poll = Math.Max(MinPollSeconds, d.PollIntervalSeconds);
                    if (!string.IsNullOrWhiteSpace(d.SyncRootPath)) s._syncRoot = d.SyncRootPath;
                    s._startAtLogin = d.StartAtLogin;
                    if (!string.IsNullOrEmpty(d.DeviceToken))
                        s._deviceToken = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                            Convert.FromBase64String(d.DeviceToken), null, DataProtectionScope.CurrentUser));
                }
            }
        }
        catch (Exception ex) { Log.Error("Could not read settings.json (using defaults)", ex); }
        return s;
    }

    public void SetPaired(string serverUrl, string deviceToken)
    {
        lock (_gate) { _serverUrl = serverUrl; _deviceToken = deviceToken; Save(); }
    }

    public void SetServerUrl(string serverUrl) { lock (_gate) { _serverUrl = serverUrl; Save(); } }

    public void SetPollInterval(double seconds) { lock (_gate) { _poll = Math.Max(MinPollSeconds, seconds); Save(); } }

    public void SetStartAtLogin(bool on)
    {
        lock (_gate) { _startAtLogin = on; Save(); }
        Autostart.Set(on);
    }

    void Save()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        var protectedToken = _deviceToken.Length == 0 ? "" : Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(_deviceToken), null, DataProtectionScope.CurrentUser));
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Dto(_serverUrl, protectedToken, _poll, _syncRoot, _startAtLogin), Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsOn()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("Syzygy") is string;
    }

    /// <summary>A run key pointing into a OneDrive-synced folder breaks (or gets synced to other PCs), so it is not written there.</summary>
    public static bool BlockedByOneDrive { get; } = Pure.IsUnderAny(Environment.ProcessPath ?? AppContext.BaseDirectory,
        new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable));

    public static void Set(bool on)
    {
        if (on && BlockedByOneDrive) { Log.Warn("Start at login not enabled: Syzygy runs from inside OneDrive"); return; }
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue("Syzygy", $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue("Syzygy", throwOnMissingValue: false);
        }
        catch (Exception ex) { Log.Error("Could not update the startup registry entry", ex); }
    }
}
