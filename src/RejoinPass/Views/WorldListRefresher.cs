using Microsoft.UI.Dispatching;
using RejoinPass.Localization;
using RejoinPass.Models;
using RejoinPass.Services;

namespace RejoinPass.Views;

/// <summary>Keeps a world list up to date, batching refresh requests on the UI thread.</summary>
public sealed class WorldListRefresher : IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<bool> _refresh;
    private readonly Action _refreshCounts;
    private readonly object _gate = new();
    private bool _pending;
    private bool _rebuild;

    /// <param name="refresh">Refreshes the list; the argument is whether to rebuild the rows.</param>
    /// <param name="refreshCounts">Updates only the user counts of the rows that are there.</param>
    public WorldListRefresher(DispatcherQueue dispatcher, Action<bool> refresh, Action refreshCounts)
    {
        _dispatcher = dispatcher;
        _refresh = refresh;
        _refreshCounts = refreshCounts;

        AppCore.DisplayChanged += OnDisplayChanged;
        AppCore.UserCountsChanged += OnUserCountsChanged;
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
    }

    public void Dispose()
    {
        AppCore.DisplayChanged -= OnDisplayChanged;
        AppCore.UserCountsChanged -= OnUserCountsChanged;
        Localizer.Instance.PropertyChanged -= OnLanguageChanged;
    }

    /// <summary>Requests user counts when <paramref name="visible"/> and returns the rows to show, or null when unchanged.</summary>
    public static List<WorldItem>? NewRows(object? shown, bool rebuild, bool visible, Func<WorldVisit, WorldItem> create)
    {
        var worlds = AppCore.GetDisplayWorlds();
        if (visible) AppCore.Instances.Refresh(worlds);
        if (rebuild || !WorldItem.ShowSame(shown as IEnumerable<WorldItem>, worlds)) return worlds.Select(create).ToList();

        RefreshUserCounts(shown);
        return null;
    }

    public static void RefreshUserCounts(object? shown)
    {
        if (shown is not IEnumerable<WorldItem> rows) return;
        foreach (var row in rows) row.RefreshUserCount();
    }

    private void OnDisplayChanged() => Request(rebuild: false);

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Request(rebuild: true);

    private void OnUserCountsChanged() => _dispatcher.TryEnqueue(() => _refreshCounts());

    private void Request(bool rebuild)
    {
        lock (_gate)
        {
            _rebuild |= rebuild;
            if (_pending) return;
            _pending = true;
        }

        _dispatcher.TryEnqueue(() =>
        {
            bool rebuildRows;
            lock (_gate)
            {
                _pending = false;
                rebuildRows = _rebuild;
                _rebuild = false;
            }

            _refresh(rebuildRows);
        });
    }
}
