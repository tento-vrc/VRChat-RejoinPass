using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RejoinPass.Services;

namespace RejoinPass.Views;

public sealed partial class HistoryPage : Page
{
    private WorldListRefresher? _refresher;
    private DispatcherTimer? _countTimer;

    public HistoryPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _refresher = new WorldListRefresher(DispatcherQueue, Refresh, RefreshUserCounts);
        Refresh(rebuild: true);

        // While open, refresh user counts and visit times once a minute
        _countTimer = new DispatcherTimer { Interval = InstanceStatusService.DefaultMaxAge };
        _countTimer.Tick += (_, _) =>
        {
            RefreshVisitTimes();
            if (XamlRoot?.IsHostVisible == true) AppCore.Instances.Refresh(AppCore.GetDisplayWorlds());
        };
        _countTimer.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _countTimer?.Stop();
        _countTimer = null;
        _refresher?.Dispose();
        _refresher = null;
    }

    private void RefreshUserCounts() => WorldListRefresher.RefreshUserCounts(WorldItems.ItemsSource);

    /// <summary>Updates the relative times ("5 minutes ago").</summary>
    public void RefreshVisitTimes()
    {
        if (WorldItems.ItemsSource is not IEnumerable<WorldItem> items) return;
        foreach (var item in items) item.RefreshVisitTime();
    }

    /// <param name="rebuild">Rebuild the rows even when the worlds are the same.</param>
    private void Refresh(bool rebuild = false)
    {
        SignInInfoBar.IsOpen = !AppCore.Api.IsSignedIn;
        if (WorldListRefresher.NewRows(WorldItems.ItemsSource, rebuild, XamlRoot?.IsHostVisible != false, v => new WorldItem(v, 256)) is not { } items) return;

        WorldItems.ItemsSource = items;
        EmptyPanel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnInviteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not WorldItem item) return;
        if (!AppCore.Api.IsSignedIn)
        {
            WorldActions.SignIn();
            return;
        }

        if (sender is Button button) button.IsEnabled = false;
        try
        {
            await WorldActions.InviteAsync(item.Visit, StatusInfoBar);
        }
        finally
        {
            if (sender is Button b) b.IsEnabled = true;
        }
    }

    private void OnSignInClick(object sender, RoutedEventArgs e) => WorldActions.SignIn();
}
