using System.Collections.Concurrent;
using Windows.Graphics.Imaging;

namespace RejoinPass.Services;

/// <summary>Downloads world thumbnails and caches them locally.</summary>
public sealed class WorldInfoService(VRChatApiClient api)
{
    // Maximum thumbnail size
    private const uint MaxImageSide = 4096;

    private readonly ConcurrentDictionary<string, Task<(string? Name, string? ThumbnailPath)>> _inflight = new();

    private static string GetThumbnailPath(string worldId) => Path.Combine(AppPaths.ThumbnailDir, worldId + ".img");

    /// <summary>The cached thumbnail of a world, or null when there is none.</summary>
    public static string? CachedThumbnail(string worldId)
    {
        var path = GetThumbnailPath(worldId);
        return File.Exists(path) ? path : null;
    }

    public Task<(string? Name, string? ThumbnailPath)> EnsureAsync(string worldId)
    {
        var task = _inflight.GetOrAdd(worldId, id => Task.Run(() => FetchAsync(id)));
        // Remove only this task
        task.ContinueWith(_ => _inflight.TryRemove(new KeyValuePair<string, Task<(string?, string?)>>(worldId, task)), TaskScheduler.Default);
        return task;
    }

    private async Task<(string? Name, string? ThumbnailPath)> FetchAsync(string worldId)
    {
        var path = GetThumbnailPath(worldId);
        // Use a thumbnail fetched within 7 days
        if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(7)) return (null, path);

        var world = await api.GetWorldAsync(worldId).ConfigureAwait(false);
        if (world == null) return (null, CachedThumbnail(worldId));
        if (string.IsNullOrEmpty(world.ThumbnailImageUrl)) return (world.Name, CachedThumbnail(worldId));

        var bytes = await api.DownloadImageAsync(world.ThumbnailImageUrl).ConfigureAwait(false);
        if (bytes is { Length: > 0 } && await HasSaneSizeAsync(bytes).ConfigureAwait(false))
        {
            try
            {
                JsonFile.WriteAtomic(path, stream => stream.Write(bytes));
            }
            catch (Exception ex)
            {
                Log.Write($"[World] Could not save the thumbnail: {ex.Message}");
            }
        }

        return (world.Name, CachedThumbnail(worldId));
    }

    /// <summary>Keeps the image only if it decodes and its pixel size is within the limit.</summary>
    private static async Task<bool> HasSaneSizeAsync(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth <= MaxImageSide && decoder.PixelHeight <= MaxImageSide) return true;
            Log.Write($"[World] Skipped a thumbnail of {decoder.PixelWidth}x{decoder.PixelHeight}");
        }
        catch (Exception ex)
        {
            Log.Write($"[World] Skipped a thumbnail that could not be read: {ex.Message}");
        }

        return false;
    }

    /// <summary>Deletes thumbnails of every world not in <paramref name="keepWorldIds"/>.</summary>
    public static void CleanUp(IEnumerable<string> keepWorldIds)
    {
        try
        {
            var keep = new HashSet<string>(keepWorldIds, StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(AppPaths.ThumbnailDir, "*.img"))
            {
                if (!keep.Contains(Path.GetFileNameWithoutExtension(file))) File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"[World] Could not clean up thumbnails: {ex.Message}");
        }
    }
}
