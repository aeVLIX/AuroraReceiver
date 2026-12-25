using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace AuroraReceiver.Services;

public sealed class AppSettings
{
    public string Theme { get; set; } = "System"; // System | Light | Dark
    public bool CloseToTray { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool Notifications { get; set; } = true;
    public bool SmoothPlayback { get; set; } = true;
    public bool TrayHintShown { get; set; }
    public bool AiNoticeShown { get; set; }
    public List<string> AutoConnectIds { get; set; } = new();

    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuroraReceiver");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings();
        }
        catch { /* corrupt file: fall back to defaults */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch { /* not fatal */ }
    }
}

/// <summary>Start with Windows via the per-user Run key (starts hidden in the tray).</summary>
public static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AuroraReceiver";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        if (enabled) key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --tray");
        else key.DeleteValue(ValueName, false);
    }
}
