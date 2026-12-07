using System.Text.Json;

namespace RejoinPass.Services;

/// <summary>Reads config.json, which the user edits by hand.</summary>
public sealed class ConfigService : IDisposable
{
    private const int DefaultMaxHistoryCount = 1;
    private const int MaxAllowedHistoryCount = 50;

    private static readonly string DefaultConfigText = $$"""
        {
          // Number of past worlds to keep (1 to {{MaxAllowedHistoryCount}}). The world you are in now is not counted.
          "maxHistoryCount": {{DefaultMaxHistoryCount}}
        }

        """;

    private sealed class ConfigFileModel
    {
        public int? MaxHistoryCount { get; set; }
    }

    private FileSystemWatcher? _watcher;
    private Timer? _debounce;

    public int MaxHistoryCount { get; private set; } = DefaultMaxHistoryCount;

    public event Action? Changed;

    public void Load()
    {
        if (!File.Exists(AppPaths.ConfigFile))
        {
            try { File.WriteAllText(AppPaths.ConfigFile, DefaultConfigText); }
            catch (Exception ex) { Log.Write($"[Config] Could not create config.json: {ex.Message}"); }
        }

        Reload(raiseEvent: false);

        _watcher = new FileSystemWatcher(AppPaths.DataDir, Path.GetFileName(AppPaths.ConfigFile))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        _watcher.Changed += (_, _) => ScheduleReload();
        _watcher.Created += (_, _) => ScheduleReload();
        _watcher.Renamed += (_, _) => ScheduleReload();
    }

    private void ScheduleReload()
    {
        _debounce?.Dispose();
        _debounce = new Timer(_ => Reload(raiseEvent: true), null, 500, Timeout.Infinite);
    }

    private void Reload(bool raiseEvent)
    {
        // Keep the previous value while the file is missing
        if (!File.Exists(AppPaths.ConfigFile)) return;

        var count = DefaultMaxHistoryCount;
        try
        {
            using var stream = new FileStream(AppPaths.ConfigFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var model = JsonSerializer.Deserialize<ConfigFileModel>(stream, JsonFile.Options);
            if (model?.MaxHistoryCount is int value)
            {
                count = Math.Clamp(value, 1, MaxAllowedHistoryCount);
            }
        }
        catch (Exception ex)
        {
            // Keep the previous value while the file is broken
            Log.Write($"[Config] Could not read config.json: {ex.Message}");
            return;
        }

        if (count == MaxHistoryCount) return;
        MaxHistoryCount = count;
        Log.Write($"maxHistoryCount = {count}");
        if (raiseEvent) Changed?.Invoke();
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
    }
}
