using System.Collections.Concurrent;
using RejoinPass.Models;

namespace RejoinPass.Services;

/// <summary>User count of an instance at the time it was read.</summary>
public sealed record InstanceStatus(int? UserCount, int? Capacity, bool Closed)
{
    /// <summary>Display text such as "3/10". Null when unknown.</summary>
    public string? Text => Closed
        ? Localization.L.Get("Instance_Closed")
        : UserCount is { } users
            ? Capacity is { } capacity and > 0 ? $"{users}/{capacity}" : $"{users}"
            : null;
}

/// <summary>Reads and caches the user counts of the instances on screen, re-reading stale entries.</summary>
public sealed class InstanceStatusService(VRChatApiClient api)
{
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromSeconds(60);
    private const int MaxTracked = 10;

    private readonly ConcurrentDictionary<string, InstanceStatus> _cache = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _attempted = new();
    private readonly ConcurrentDictionary<string, byte> _inflight = new();

    /// <summary>A user count changed. Raised off the UI thread.</summary>
    public event Action? Changed;

    public InstanceStatus? Get(string location) => _cache.TryGetValue(location, out var status) ? status : null;

    /// <summary>Re-reads stale entries.</summary>
    public void Refresh(IEnumerable<WorldVisit> visits, TimeSpan? maxAge = null)
    {
        if (!api.IsSignedIn) return;

        var age = maxAge ?? DefaultMaxAge;
        var now = DateTimeOffset.UtcNow;
        // Only the top MaxTracked entries
        foreach (var visit in visits.Take(MaxTracked))
        {
            var location = visit.Location;
            if (_attempted.TryGetValue(location, out var last) && now - last < age) continue;
            if (!_inflight.TryAdd(location, 0)) continue;

            _attempted[location] = now;
            _ = FetchAsync(visit.WorldId, visit.InstanceId, location);
        }
    }

    private async Task FetchAsync(string worldId, string instanceId, string location)
    {
        try
        {
            var status = await api.GetInstanceAsync(worldId, instanceId).ConfigureAwait(false);
            if (status == null) return;

            var previous = Get(location);
            _cache[location] = status;
            if (previous?.Text != status.Text) Changed?.Invoke();
        }
        finally
        {
            _inflight.TryRemove(location, out _);
        }
    }
}
