using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using RejoinPass.Localization;
using RejoinPass.Models;
using RejoinPass.Services;

namespace RejoinPass.Views;

public sealed partial class ExcludedWorldsPage : Page
{
    private bool _refreshPending;
    private bool _updatingToggle;
    private readonly System.Collections.ObjectModel.ObservableCollection<ExcludedWorld> _items = [];

    public ExcludedWorldsPage()
    {
        InitializeComponent();
        ExcludedItems.ItemsSource = _items;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        AppCore.DisplayChanged += OnDisplayChanged;
        Localizer.Instance.PropertyChanged += OnLanguageChanged;
        Refresh();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Localizer.Instance.PropertyChanged -= OnLanguageChanged;
        AppCore.DisplayChanged -= OnDisplayChanged;
    }

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => OnDisplayChanged();

    private void OnDisplayChanged()
    {
        if (_refreshPending) return;
        _refreshPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _refreshPending = false;
            Refresh();
        });
    }

    private void Refresh()
    {
        UpdateList();

        // The home world is excluded by setting, not added to the list
        var (homeId, homeName) = AppCore.HomeWorld;
        var excludeHome = AppCore.ExcludeHomeWorld;
        if (HomeWorldToggle.IsOn != excludeHome)
        {
            _updatingToggle = true;
            HomeWorldToggle.IsOn = excludeHome;
            _updatingToggle = false;
        }

        HomeWorldCard.Description = homeId == null
            ? L.Get("Excluded_Home_Unknown")
            : L.Format("Excluded_Home_Known", DisplayFormat.WorldNameOrId(homeName ?? "", homeId));

        // Current world
        var current = AppCore.CurrentWorld;
        if (current == null)
        {
            CurrentWorldCard.Description = L.Get("Excluded_CurrentWorld_None");
            AddCurrentButton.IsEnabled = false;
            return;
        }

        var name = DisplayFormat.WorldNameOrId(current.WorldName, current.WorldId);
        if (AppCore.Excluded.Contains(current.WorldId))
        {
            CurrentWorldCard.Description = L.Format("Excluded_CurrentWorld_Added", name);
            AddCurrentButton.IsEnabled = false;
        }
        else if (excludeHome && current.WorldId == homeId)
        {
            CurrentWorldCard.Description = L.Format("Excluded_CurrentWorld_Home", name);
            AddCurrentButton.IsEnabled = false;
        }
        else
        {
            CurrentWorldCard.Description = name;
            AddCurrentButton.IsEnabled = true;
        }
    }

    /// <summary>Applies only added and removed rows.</summary>
    private void UpdateList()
    {
        var latest = AppCore.Excluded.Snapshot()
            .Select(w => new ExcludedWorld { WorldId = w.WorldId, Name = DisplayFormat.WorldNameOrId(w.Name, w.WorldId) })
            .ToList();

        for (var i = _items.Count - 1; i >= 0; i--)
        {
            if (latest.All(w => w.WorldId != _items[i].WorldId)) _items.RemoveAt(i);
        }

        for (var i = 0; i < latest.Count; i++)
        {
            var existing = -1;
            for (var j = i; j < _items.Count; j++)
            {
                if (_items[j].WorldId == latest[i].WorldId)
                {
                    existing = j;
                    break;
                }
            }

            if (existing < 0) _items.Insert(i, latest[i]);
            else
            {
                if (existing != i) _items.Move(existing, i);
                if (_items[i].Name != latest[i].Name) _items[i] = latest[i];
            }
        }
    }

    private void OnHomeWorldToggled(object sender, RoutedEventArgs e)
    {
        if (_updatingToggle) return;
        AppCore.SetExcludeHomeWorld(HomeWorldToggle.IsOn);
    }

    private void OnAddByIdClick(object sender, RoutedEventArgs e) => AddById();

    private void OnWorldIdKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        AddById();
    }

    private void AddById()
    {
        var worldId = DisplayFormat.ExtractWorldId(WorldIdTextBox.Text);
        if (worldId == null)
        {
            ShowIdResult(success: false, L.Get("Excluded_ById_Invalid"));
            return;
        }

        if (AppCore.Excluded.Contains(worldId))
        {
            ShowIdResult(success: false, L.Get("Excluded_ById_Duplicate"));
            return;
        }

        // The name is fetched afterwards
        AppCore.ExcludeWorld(worldId, "");
        WorldIdTextBox.Text = "";
        ShowIdResult(success: true, L.Format("Excluded_ById_Added", worldId));
    }

    private void OnAddCurrentClick(object sender, RoutedEventArgs e)
    {
        if (AppCore.CurrentWorld is not { } current) return;
        AppCore.ExcludeWorld(current.WorldId, current.WorldName);
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string worldId) AppCore.Excluded.Remove(worldId);
    }

    private int _idResultToken;

    /// <summary>Shows the result next to the text box for a few seconds.</summary>
    private async void ShowIdResult(bool success, string text)
    {
        var token = ++_idResultToken;
        IdResultText.Text = text;
        IdResultText.Foreground = WorldItem.Theme(success ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        ToolTipService.SetToolTip(IdResultText, text);

        await Task.Delay(TimeSpan.FromSeconds(5));
        if (token != _idResultToken) return;
        IdResultText.Text = "";
        ToolTipService.SetToolTip(IdResultText, null);
    }
}
