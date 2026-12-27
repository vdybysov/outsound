using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace Outsound;

/// <summary>settings.json next to the program, plus the Windows autostart entry.</summary>
sealed class Settings
{
    static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Hotkey { get; set; } = "Alt+`";
    /// <summary>Names of devices hidden from the panel. Names, because Windows gives the same device new ids.</summary>
    public HashSet<string> Hidden { get; set; } = [];
    /// <summary>Names in the order of the panel. The position is also the number key, so names are never removed on their own.</summary>
    public List<string> Order { get; set; } = [];

    /// <summary>What renamed devices were called before, by output id or Bluetooth container: an empty name brings it back.</summary>
    public Dictionary<string, string> OriginalNames { get; set; } = [];

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Log.Write("settings not read: " + e.Message); }
        return new Settings();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("settings not saved: " + e.Message); }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Autostart
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Outsound") is string value && value == AutostartCommand;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Outsound", AutostartCommand);
            else key.DeleteValue("Outsound", throwOnMissingValue: false);
        }
    }

    static string AutostartCommand => $"\"{Environment.ProcessPath}\"";
}

/// <summary>Writes outsound.log next to the program, only when the OUTSOUND_LOG variable is set.</summary>
static class Log
{
    static readonly string? FilePath = Environment.GetEnvironmentVariable("OUTSOUND_LOG") is { Length: > 0 }
        ? Path.Combine(AppContext.BaseDirectory, "outsound.log") : null;
    static readonly Lock Gate = new();

    public static void Write(string message)
    {
        if (FilePath == null) return;
        lock (Gate) File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
    }
}
