using RejoinPass.Models;

namespace RejoinPass.Services;

public enum AppPage
{
    History,
    Excluded,
    Settings,
}

/// <summary>Holds the app's services and provides the history, exclusion and invite behaviour.</summary>
public static class AppCore
{
    private static ConfigService Config { get; } = new();
    public static HistoryStore History { get; } = new();
    public static ExcludedWorldStore Excluded { get; } = new();
    private static VRChatLogWatcher Watcher { get; } = new();
    public static VRChatApiClient Api { get; } = new();
    public static WorldInfoService Worlds { get; } = new(Api);
    public static InstanceStatusService Instances { get; } = new(Api);
    public static AppUpdater Updater { get; } = new();
    private static AppSettings Settings { get; set; } = new();

    private static bool _wasSignedIn;

    /// <summary>History, current world or sign-in state changed. May be raised on any thread.</summary>
    public static event Action? DisplayChanged;

    /// <summary>Only user counts changed. May be raised on any thread.</summary>
    public static event Action? UserCountsChanged;

    /// <summary>Request to open the main window from outside the UI thread.</summary>
    public static event Action<AppPage>? OpenAppRequested;

    public static void Initialize()
    {
        AppPaths.EnsureCreated();
        Settings = AppSettings.Load();
        Config.Load();
        History.Load();
        Excluded.Load();

        if (!Settings.StartupInitialized)
        {
            // First run: start with Windows
            try { StartupService.SetEnabled(true); }
            catch (Exception ex) { Log.Write($"[App] Could not register start with Windows: {ex.Message}"); }
            Settings.StartupInitialized = true;
            Settings.Save();
        }
        else
        {
            try { StartupService.RefreshPathIfEnabled(); } catch { }
        }

        History.Trim(Config.MaxHistoryCount, null);

        Config.Changed += () =>
        {
            History.Trim(Config.MaxHistoryCount, CurrentLocation);
            RaiseDisplayChanged();
        };
        History.Changed += RaiseDisplayChanged;
        Excluded.Changed += RaiseDisplayChanged;
        Instances.Changed += () => UserCountsChanged?.Invoke();
        Api.AuthStateChanged += () =>
        {
            // On sign-in: fetch missing thumbnails and the home world
            var signedIn = Api.IsSignedIn;
            if (signedIn && !_wasSignedIn)
            {
                FetchMissingThumbnails();
                if (Api.CurrentUser?.HomeWorldId is { } home) UpdateHomeWorld(home);
            }

            _wasSignedIn = signedIn;
            RaiseDisplayChanged();
        };
        Watcher.CurrentWorldChanged += OnCurrentWorldChanged;
        Watcher.WorldLeft += OnWorldLeft;
        Watcher.GoingHome += OnGoingHome;

        // Fetch missing thumbnails after the start-up re-read
        Watcher.CatchUpCompleted += FetchMissingThumbnails;

        _ = Task.Run(AppPaths.CleanUpOldExtractions);
        Watcher.Start();
    }

    public static CurrentWorld? CurrentWorld => Watcher.CurrentWorld;

    private static string? CurrentLocation => Watcher.CurrentWorld?.Location;

    /// <summary>Past instances to show, excluding the current instance and excluded worlds, up to maxHistoryCount.</summary>
    public static IReadOnlyList<WorldVisit> GetDisplayWorlds()
    {
        var currentLocation = CurrentLocation;
        return History.Snapshot()
            .Where(v => v.Location != currentLocation && !IsExcluded(v.WorldId))
            .Take(Config.MaxHistoryCount)
            .ToList();
    }

    private static readonly TimeSpan InviteRepeatInterval = TimeSpan.FromSeconds(10);
    private static readonly object InviteGate = new();
    private static bool _inviting;
    private static string? _lastInvitedLocation;
    private static DateTime _lastInvitedUtc;

    /// <summary>Sends yourself an invite. Ignored while one is in flight; the same instance is not sent again within <see cref="InviteRepeatInterval"/>.</summary>
    public static async Task<ApiResult> InviteAsync(WorldVisit visit)
    {
        lock (InviteGate)
        {
            if (_inviting) return new ApiResult(false, Localization.L.Get("Invite_Busy"));
            if (_lastInvitedLocation == visit.Location && DateTime.UtcNow - _lastInvitedUtc < InviteRepeatInterval)
            {
                return new ApiResult(true, null);
            }

            _inviting = true;
        }

        try
        {
            var result = await Api.InviteSelfAsync(visit.WorldId, visit.InstanceId).ConfigureAwait(false);
            if (result.Succeeded)
            {
                lock (InviteGate)
                {
                    _lastInvitedLocation = visit.Location;
                    _lastInvitedUtc = DateTime.UtcNow;
                }
            }

            return result;
        }
        finally
        {
            lock (InviteGate) _inviting = false;
        }
    }

    private static readonly object SettingsGate = new();

    /// <summary>Whether a world is excluded (in the list, or the home world).</summary>
    public static bool IsExcluded(string worldId)
    {
        if (Excluded.Contains(worldId)) return true;
        lock (SettingsGate) return Settings.ExcludeHomeWorld && Settings.HomeWorldId == worldId;
    }

    public static string Language
    {
        get { lock (SettingsGate) return Settings.Language; }
        set
        {
            lock (SettingsGate)
            {
                Settings.Language = value;
                Settings.Save();
            }
        }
    }

    public static bool AutoUpdate
    {
        get { lock (SettingsGate) return Settings.AutoUpdate; }
        set
        {
            lock (SettingsGate)
            {
                Settings.AutoUpdate = value;
                Settings.Save();
            }
        }
    }

    public static bool TrayIconPromoted
    {
        get { lock (SettingsGate) return Settings.TrayIconPromoted; }
    }

    public static void MarkTrayIconPromoted()
    {
        lock (SettingsGate)
        {
            Settings.TrayIconPromoted = true;
            Settings.Save();
        }
    }

    public static bool ExcludeHomeWorld
    {
        get { lock (SettingsGate) return Settings.ExcludeHomeWorld; }
    }

    /// <summary>The last known home world. Id is null until known.</summary>
    public static (string? Id, string? Name) HomeWorld
    {
        get { lock (SettingsGate) return (Settings.HomeWorldId, Settings.HomeWorldName); }
    }

    public static void SetExcludeHomeWorld(bool value)
    {
        string? home;
        lock (SettingsGate)
        {
            if (Settings.ExcludeHomeWorld == value) return;
            Settings.ExcludeHomeWorld = value;
            Settings.Save();
            home = Settings.HomeWorldId;
        }

        if (value && home != null) History.Remove(home);
        RaiseDisplayChanged();
    }

    /// <summary>Stores the home world and updates the exclusion.</summary>
    private static void UpdateHomeWorld(string worldId)
    {
        bool changed;
        lock (SettingsGate)
        {
            changed = Settings.HomeWorldId != worldId;
            if (!changed && !string.IsNullOrEmpty(Settings.HomeWorldName)) return;
            Settings.HomeWorldId = worldId;
            if (changed) Settings.HomeWorldName = null;
            Settings.Save();
        }

        if (changed)
        {
            Log.Write($"[Home] Home world: {worldId}");
            if (ExcludeHomeWorld) History.Remove(worldId);
        }

        FetchNameLater(worldId, name =>
        {
            lock (SettingsGate)
            {
                if (Settings.HomeWorldId != worldId) return;
                Settings.HomeWorldName = name;
                Settings.Save();
            }

            RaiseDisplayChanged();
        });
        RaiseDisplayChanged();
    }

    private static DateTime _homeCheckedUtc = DateTime.MinValue;

    /// <summary>Reads the home world when going home, at most every 5 minutes.</summary>
    private static void OnGoingHome()
    {
        if (!Api.IsSignedIn || DateTime.UtcNow - _homeCheckedUtc < TimeSpan.FromMinutes(5)) return;
        _homeCheckedUtc = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            if (await Api.GetHomeWorldIdAsync().ConfigureAwait(false) is { } home) UpdateHomeWorld(home);
        });
    }

    public static void ExcludeWorld(string worldId, string name)
    {
        Excluded.Add(worldId, name);
        History.Remove(worldId);
        if (string.IsNullOrEmpty(name)) FetchNameLater(worldId, found => Excluded.UpdateName(worldId, found));
    }

    private static void FetchNameLater(string worldId, Action<string> save) => _ = Task.Run(async () =>
    {
        if (await Api.GetWorldAsync(worldId).ConfigureAwait(false) is { } info) save(info.Name);
    });

    public static void RequestOpenApp(AppPage page) => OpenAppRequested?.Invoke(page);

    /// <summary>Removes the current instance from the history (not while re-reading the logs).</summary>
    private static void OnCurrentWorldChanged()
    {
        if (!Watcher.IsCatchingUp && CurrentLocation is { } current) History.RemoveVisit(current);
        RaiseDisplayChanged();
    }

    private static void OnWorldLeft(WorldVisit visit)
    {
        if (IsExcluded(visit.WorldId))
        {
            Log.Write($"[History] Not recorded (excluded world): {visit.WorldName} ({visit.WorldId})");
            return;
        }

        if (!History.TryRecord(visit, Config.MaxHistoryCount, CurrentLocation)) return;
        Log.Write($"[History] Recorded: {visit.WorldName} ({VRChatLocation.ForLog(visit.WorldId, visit.InstanceId)})");
        if (!Watcher.IsCatchingUp) Fetch(new[] { visit.WorldId });
    }

    private static readonly object FetchGate = new();
    private static readonly HashSet<string> ToFetch = [];
    private static bool _fetching;

    /// <summary>Queues world name and thumbnail fetches, done one at a time, newest first.</summary>
    private static void Fetch(IEnumerable<string> worldIds)
    {
        lock (FetchGate)
        {
            ToFetch.UnionWith(worldIds);
            if (_fetching || ToFetch.Count == 0) return;
            _fetching = true;
        }

        _ = Task.Run(FetchQueuedAsync);
    }

    private static void FetchMissingThumbnails() =>
        Fetch(History.Snapshot().Where(v => string.IsNullOrEmpty(v.ThumbnailPath) || !File.Exists(v.ThumbnailPath)).Select(v => v.WorldId));

    private static async Task FetchQueuedAsync()
    {
        while (true)
        {
            string? worldId;
            lock (FetchGate)
            {
                // Newest first
                worldId = History.Snapshot().Select(v => v.WorldId).FirstOrDefault(ToFetch.Contains);
                if (worldId == null)
                {
                    ToFetch.Clear();
                    _fetching = false;
                    break;
                }

                ToFetch.Remove(worldId);
            }

            try
            {
                var (name, thumbnail) = await Worlds.EnsureAsync(worldId).ConfigureAwait(false);
                History.UpdateWorldInfo(worldId, name, thumbnail);
            }
            catch (Exception ex)
            {
                Log.Write($"[World] Could not fetch {worldId}: {ex.Message}");
            }
        }

        CleanUpThumbnails();
    }

    /// <summary>Deletes thumbnails not in the history or the current world.</summary>
    private static void CleanUpThumbnails()
    {
        var keep = History.Snapshot().Select(v => v.WorldId);
        if (Watcher.CurrentWorld is { } current) keep = keep.Append(current.WorldId);
        WorldInfoService.CleanUp(keep);
    }

    private static void RaiseDisplayChanged() => DisplayChanged?.Invoke();

    public static void Shutdown()
    {
        Watcher.Dispose();
        Config.Dispose();
    }
}
