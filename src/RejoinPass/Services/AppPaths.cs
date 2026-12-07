namespace RejoinPass.Services;

/// <summary>Every file the app writes lives in %LOCALAPPDATA%\RejoinPass-Data.</summary>
public static class AppPaths
{
    /// <summary>The official name, used for folders and registrations.</summary>
    public const string AppName = "RejoinPass";

    /// <summary>The displayed name (windows, the tray, SteamVR, the installer).</summary>
    public const string DisplayName = "VRC RejoinPass";

    /// <summary>%LOCALAPPDATA%\RejoinPass-Data.</summary>
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName + "-Data");

    public static string ThumbnailDir { get; } = Path.Combine(DataDir, "Thumbnails");

    /// <summary>Language files. The bundled ones are written here at start-up.</summary>
    public static string LanguageDir { get; } = Path.Combine(DataDir, "Language");

    /// <summary>Settings file the user edits by hand.</summary>
    public static string ConfigFile { get; } = Path.Combine(DataDir, "config.json");

    public static string SettingsFile { get; } = Path.Combine(DataDir, "settings.json");
    public static string HistoryFile { get; } = Path.Combine(DataDir, "history.json");
    public static string ExcludedFile { get; } = Path.Combine(DataDir, "excluded-worlds.json");
    public static string LogStateFile { get; } = Path.Combine(DataDir, "log-state.json");
    public static string AuthFile { get; } = Path.Combine(DataDir, "account.bin");
    public static string DiagnosticLogFile { get; } = Path.Combine(DataDir, "app.log");

    public static string VRChatLogDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "VRChat", "VRChat");

    public static string ExePath { get; } = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RejoinPass.exe");

    /// <summary>Parent of the folder the single-file build unpacks into (%TEMP%\.net\RejoinPass). Null when not unpacked.</summary>
    public static string? ExtractionRoot { get; } = FindExtractionRoot();

    /// <summary>Whether the folder is the unpacking folder and not a link.</summary>
    private static string? FindExtractionRoot()
    {
        if (string.Equals(BaseDirectory, Path.GetDirectoryName(Path.GetFullPath(ExePath)), StringComparison.OrdinalIgnoreCase)) return null;
        if (Path.GetDirectoryName(BaseDirectory) is not { } root || Path.GetDirectoryName(root) is not { } parent) return null;
        if (!string.Equals(Path.GetFileName(root), AppName, StringComparison.OrdinalIgnoreCase)) return null;

        var baseDir = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR");
        var expected = string.IsNullOrEmpty(baseDir) ? Path.Combine(Path.GetTempPath(), ".net") : baseDir;
        if (!string.Equals(Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(expected).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Never the install folder
        var exe = Path.GetFullPath(ExePath);
        if (exe.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || File.Exists(Path.Combine(root, "Update.exe"))
            || Directory.Exists(Path.Combine(root, "current")))
        {
            return null;
        }

        return IsLink(root) ? null : root;
    }

    private static bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint); }
        catch { return true; }
    }

    private static string BaseDirectory => Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);

    public static string AppIconIco { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
    public static string AppIconPng { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ThumbnailDir);
    }

    /// <summary>Removes old unpacked folders except the current one.</summary>
    public static void CleanUpOldExtractions()
    {
        if (ExtractionRoot == null) return;
        var current = BaseDirectory;
        foreach (var directory in Directory.EnumerateDirectories(ExtractionRoot))
        {
            if (string.Equals(Path.GetFullPath(directory), current, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsLink(directory)) continue;
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception ex) { Log.Write($"[App] Could not remove an old unpacked folder: {ex.Message}"); }
        }
    }
}
