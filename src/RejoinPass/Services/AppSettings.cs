namespace RejoinPass.Services;

/// <summary>Settings the app manages itself (separate from config.json).</summary>
public sealed class AppSettings
{
    public bool StartupInitialized { get; set; }

    /// <summary>The tray icon has been put on the taskbar.</summary>
    public bool TrayIconPromoted { get; set; }

    /// <summary>Display language (a code from the Language folder). "auto" follows Windows.</summary>
    public string Language { get; set; } = "auto";

    /// <summary>Update automatically at start-up. On by default.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Do not save the home world. On by default.</summary>
    public bool ExcludeHomeWorld { get; set; } = true;

    /// <summary>The home world, from the VRChat API.</summary>
    public string? HomeWorldId { get; set; }

    public string? HomeWorldName { get; set; }

    public static AppSettings Load() => JsonFile.Read<AppSettings>(AppPaths.SettingsFile) ?? new AppSettings();

    public void Save() => JsonFile.Write(AppPaths.SettingsFile, this);
}
