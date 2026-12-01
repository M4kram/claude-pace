using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace ClaudePace;

/// <summary>Files under %LOCALAPPDATA%\ClaudePace.</summary>
internal static class Storage
{
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudePace");

    static Storage() => Directory.CreateDirectory(Dir);

    public static string UsageFile => Path.Combine(Dir, "last-usage.json");
    public static string SettingsFile => Path.Combine(Dir, "card.json");
    public static string LogFile => Path.Combine(Dir, "ClaudePace.log");

    public static UsageSnapshot? LoadSnapshot()
    {
        try { return JsonSerializer.Deserialize<UsageSnapshot>(File.ReadAllText(UsageFile), UsageSnapshot.Json); }
        catch { return null; }
    }

    public static void Save(UsageSnapshot snapshot)
    {
        try { WriteAtomic(UsageFile, JsonSerializer.Serialize(snapshot, UsageSnapshot.Json)); }
        catch (Exception e) { Log($"couldn't save usage: {e.Message}"); }
    }

    public static void WriteAtomic(string path, string text)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    public static void Log(string message)
    {
        try
        {
            var file = new FileInfo(LogFile);
            if (file.Exists && file.Length > 512_000) file.Delete();
            File.AppendAllText(LogFile, $"[{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ}] {message}{Environment.NewLine}");
        }
        catch { /* logging must never break the app */ }
    }
}

/// <summary>Card position, size and lock, plus tray choices. Always load-change-save so nothing is lost.</summary>
internal sealed class CardSettings
{
    public const double MinScale = 0.8;
    public const double MaxScale = 1.8;

    public double Scale { get; set; } = 1;
    public int? Left { get; set; }      // window position in screen pixels
    public int? Top { get; set; }
    public bool Locked { get; set; }
    public string Tray { get; set; } = "spark";   // spark | weekly | session
    public bool StartupConfigured { get; set; }

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static CardSettings Load()
    {
        try { return JsonSerializer.Deserialize<CardSettings>(File.ReadAllText(Storage.SettingsFile), Options) ?? new(); }
        catch { return new(); }
    }

    public static CardSettings Update(Action<CardSettings> change)
    {
        var settings = Load();
        change(settings);
        try { Storage.WriteAtomic(Storage.SettingsFile, JsonSerializer.Serialize(settings, Options)); }
        catch (Exception e) { Storage.Log($"couldn't save settings: {e.Message}"); }
        return settings;
    }
}

/// <summary>"Start with Windows" through the per-user Run key (no admin rights needed).</summary>
internal static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "ClaudePace";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Enable()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
    }

    public static void Disable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
