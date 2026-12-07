using Microsoft.Win32;
using RejoinPass.Services;

namespace RejoinPass.Tray;

/// <summary>Shows the tray icon on the taskbar on the first run (HKCU\Control Panel\NotifyIconSettings, IsPromoted).</summary>
public static class TrayPromotion
{
    private const string SettingsKey = @"Control Panel\NotifyIconSettings";
    private const int Attempts = 15;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);

    private enum Result
    {
        Done,
        NotYet,
        Unsupported,
    }

    public static async Task PromoteOnceAsync()
    {
        try
        {
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                switch (TryPromote())
                {
                    case Result.Done:
                    case Result.Unsupported:
                        AppCore.MarkTrayIconPromoted();
                        return;
                }

                await Task.Delay(RetryInterval).ConfigureAwait(false);
            }

            Log.Write("[Tray] Windows has not registered the icon yet; trying again at the next start");
        }
        catch (Exception ex)
        {
            Log.Write($"[Tray] Could not show the icon on the taskbar: {ex.Message}");
        }
    }

    private static Result TryPromote()
    {
        using var root = Registry.CurrentUser.OpenSubKey(SettingsKey);
        if (root == null) return Result.Unsupported;

        foreach (var name in root.GetSubKeyNames())
        {
            using (var entry = root.OpenSubKey(name))
            {
                if (entry?.GetValue("ExecutablePath") is not string path || !IsThisExe(path)) continue;
            }

            using var writable = root.OpenSubKey(name, writable: true);
            if (writable == null) return Result.NotYet;
            writable.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
            Log.Write("[Tray] The icon now shows on the taskbar");
            return Result.Done;
        }

        return Result.NotYet;
    }

    private static bool IsThisExe(string path)
    {
        try
        {
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(AppPaths.ExePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            // Skip paths written with a known-folder GUID
            return false;
        }
    }
}
