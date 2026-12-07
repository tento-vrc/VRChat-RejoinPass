using Velopack;
using Velopack.Sources;
using RejoinPass.Localization;

namespace RejoinPass.Services;

public enum UpdateCheckResult
{
    /// <summary>No repository is configured.</summary>
    NotConfigured,

    /// <summary>Not installed by Velopack.</summary>
    NotInstalled,
    UpToDate,
    Failed,

    /// <summary>A new version is ready; the app exits and restarts after the update.</summary>
    Installing,
}

/// <summary>Checks the GitHub releases through Velopack, then downloads and applies updates.</summary>
public sealed class AppUpdater
{
    // GitHub repository holding the releases. Empty disables checks.
    private const string RepositoryUrl = "https://github.com/tento-vrc/VRChat-RejoinPass";

    private readonly SemaphoreSlim _gate = new(1, 1);

    public static Version CurrentVersion { get; } = typeof(AppUpdater).Assembly.GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0))
        : new Version(1, 0, 0);

    public static bool IsConfigured => RepositoryUrl.Length > 0;

    /// <summary>The update is ready and the app should exit. Raised off the UI thread.</summary>
    public event Action? RestartRequired;

    /// <summary>Progress messages. Raised off the UI thread.</summary>
    public event Action<string>? Progress;

    public async Task<UpdateCheckResult> CheckAndInstallAsync()
    {
        if (!IsConfigured) return UpdateCheckResult.NotConfigured;
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return UpdateCheckResult.Failed;

        try
        {
            var manager = new UpdateManager(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false));
            if (!manager.IsInstalled) return UpdateCheckResult.NotInstalled;

            Progress?.Invoke(L.Get("Update_Checking"));
            var update = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (update == null) return UpdateCheckResult.UpToDate;

            var version = update.TargetFullRelease.Version.ToString();
            Log.Write($"[Update] {version} is available ({CurrentVersion.ToString(3)} is running)");
            Progress?.Invoke(L.Format("Update_Downloading", version));
            await manager.DownloadUpdatesAsync(update).ConfigureAwait(false);

            // Apply after this process exits, then restart with --background
            Progress?.Invoke(L.Format("Update_Installing", version));
            manager.WaitExitThenApplyUpdates(update.TargetFullRelease, silent: true, restart: true, [StartupService.BackgroundArgument]);
            RestartRequired?.Invoke();
            return UpdateCheckResult.Installing;
        }
        catch (Exception ex)
        {
            Log.Write($"[Update] Update failed: {ex.Message}");
            return UpdateCheckResult.Failed;
        }
        finally
        {
            _gate.Release();
        }
    }
}
