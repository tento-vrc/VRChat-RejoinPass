using RejoinPass.Models;

namespace RejoinPass.Services;

/// <summary>Stores past worlds, newest first.</summary>
public sealed class HistoryStore
{
    private const int MaxRecordedKeys = 1000;

    private sealed class HistoryFileModel
    {
        public List<WorldVisit> Visits { get; set; } = [];

        /// <summary>Visits already recorded.</summary>
        public List<string> RecordedKeys { get; set; } = [];
    }

    private readonly object _gate = new();
    private List<WorldVisit> _visits = [];
    private List<string> _recordedKeys = [];
    private HashSet<string> _recordedSet = [];

    public event Action? Changed;

    public void Load()
    {
        var model = JsonFile.Read<HistoryFileModel>(AppPaths.HistoryFile) ?? new HistoryFileModel();
        lock (_gate)
        {
            // Drop null entries
            _visits = (model.Visits ?? []).Where(v => v != null && VRChatLocation.IsValid(v.WorldId, v.InstanceId)).ToList();

            // Update thumbnail paths to the current location
            foreach (var visit in _visits)
            {
                visit.ThumbnailPath = WorldInfoService.CachedThumbnail(visit.WorldId);
            }

            _recordedKeys = (model.RecordedKeys ?? []).Where(k => k != null).ToList();
            _recordedSet = [.. _recordedKeys];
        }
    }

    public IReadOnlyList<WorldVisit> Snapshot()
    {
        lock (_gate) return _visits.Select(v => v.Clone()).ToList();
    }

    /// <summary>Records a visit and removes anything beyond <paramref name="keep"/>, not counting <paramref name="current"/>.</summary>
    /// <returns>True when the visit is in the history afterwards.</returns>
    public bool TryRecord(WorldVisit visit, int keep, string? current)
    {
        bool kept;
        lock (_gate)
        {
            if (!_recordedSet.Add(visit.VisitKey)) return false;
            _recordedKeys.Add(visit.VisitKey);
            if (_recordedKeys.Count > MaxRecordedKeys)
            {
                var removeCount = _recordedKeys.Count - MaxRecordedKeys;
                foreach (var key in _recordedKeys.Take(removeCount)) _recordedSet.Remove(key);
                _recordedKeys.RemoveRange(0, removeCount);
            }

            // One entry per instance
            var previous = _visits.FirstOrDefault(v => v.Location == visit.Location);
            if (previous != null && previous.LeftAt > visit.LeftAt)
            {
                // A newer visit is already there
                SaveLocked();
                return false;
            }

            _visits.RemoveAll(v => v.Location == visit.Location);
            if (string.IsNullOrEmpty(visit.ThumbnailPath))
            {
                // Reuse the world's thumbnail
                visit.ThumbnailPath = WorldInfoService.CachedThumbnail(visit.WorldId);
            }
            // Keep the order by leaving time
            var index = _visits.FindIndex(v => v.LeftAt < visit.LeftAt);
            _visits.Insert(index < 0 ? _visits.Count : index, visit.Clone());
            TrimLocked(keep, current);
            kept = _visits.Any(v => v.Location == visit.Location);
            SaveLocked();
        }

        if (kept) Changed?.Invoke();
        return kept;
    }

    public void Trim(int keep, string? current)
    {
        bool changed;
        lock (_gate)
        {
            changed = TrimLocked(keep, current);
            if (changed) SaveLocked();
        }

        if (changed) Changed?.Invoke();
    }

    /// <summary>Removes the history of one instance.</summary>
    public void RemoveVisit(string location)
    {
        lock (_gate)
        {
            if (_visits.RemoveAll(v => v.Location == location) == 0) return;
            SaveLocked();
        }

        Changed?.Invoke();
    }

    /// <summary>Removes every instance of a world.</summary>
    public void Remove(string worldId)
    {
        lock (_gate)
        {
            if (_visits.RemoveAll(v => v.WorldId == worldId) == 0) return;
            SaveLocked();
        }

        Changed?.Invoke();
    }

    public void UpdateWorldInfo(string worldId, string? name, string? thumbnailPath)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var visit in _visits.Where(v => v.WorldId == worldId))
            {
                // VRChat's name takes priority
                if (!string.IsNullOrEmpty(name) && visit.WorldName != name)
                {
                    visit.WorldName = name;
                    changed = true;
                }

                if (!string.IsNullOrEmpty(thumbnailPath) && visit.ThumbnailPath != thumbnailPath)
                {
                    visit.ThumbnailPath = thumbnailPath;
                    changed = true;
                }
            }

            if (!changed) return;
            SaveLocked();
        }

        Changed?.Invoke();
    }

    /// <summary>Keeps the newest <paramref name="keep"/>, plus the current instance.</summary>
    private bool TrimLocked(int keep, string? current)
    {
        var counted = 0;
        var before = _visits.Count;
        _visits = _visits.Where(v => v.Location == current || counted++ < keep).ToList();
        return _visits.Count != before;
    }

    private void SaveLocked()
    {
        JsonFile.Write(AppPaths.HistoryFile, new HistoryFileModel { Visits = _visits, RecordedKeys = _recordedKeys });
    }
}
