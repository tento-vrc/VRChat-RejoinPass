using RejoinPass.Models;

namespace RejoinPass.Services;

/// <summary>Worlds that are never recorded.</summary>
public sealed class ExcludedWorldStore
{
    private readonly object _gate = new();
    private List<ExcludedWorld> _worlds = [];

    public event Action? Changed;

    public void Load()
    {
        var list = JsonFile.Read<List<ExcludedWorld>>(AppPaths.ExcludedFile) ?? [];
        lock (_gate) _worlds = list.Where(w => !string.IsNullOrEmpty(w.WorldId)).ToList();
    }

    public IReadOnlyList<ExcludedWorld> Snapshot()
    {
        lock (_gate) return _worlds.ToList();
    }

    public bool Contains(string worldId)
    {
        lock (_gate) return _worlds.Any(w => w.WorldId == worldId);
    }

    public void Add(string worldId, string name)
    {
        lock (_gate)
        {
            if (_worlds.Any(w => w.WorldId == worldId)) return;
            _worlds.Insert(0, new ExcludedWorld { WorldId = worldId, Name = name });
            Save();
        }

        Changed?.Invoke();
    }

    public void UpdateName(string worldId, string name)
    {
        lock (_gate)
        {
            var world = _worlds.FirstOrDefault(w => w.WorldId == worldId);
            if (world == null || world.Name == name || string.IsNullOrEmpty(name)) return;
            world.Name = name;
            Save();
        }

        Changed?.Invoke();
    }

    public void Remove(string worldId)
    {
        lock (_gate)
        {
            if (_worlds.RemoveAll(w => w.WorldId == worldId) == 0) return;
            Save();
        }

        Changed?.Invoke();
    }

    private void Save() => JsonFile.Write(AppPaths.ExcludedFile, _worlds);
}
