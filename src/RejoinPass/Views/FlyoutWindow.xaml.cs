using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using RejoinPass.Localization;
using RejoinPass.Native;
using RejoinPass.Services;

namespace RejoinPass.Views;

/// <summary>The small window shown when the notification-area icon is clicked.</summary>
public sealed partial class FlyoutWindow : Window
{
    private const double FlyoutWidth = 360;
    private const double MaxFlyoutHeight = 600;
    private const double MinFlyoutHeight = 120;
    private const double ScreenMargin = 12;

    private DateTime _lastHiddenAt = DateTime.MinValue;
    private bool _isShown;
    private int _inviteToken;
    private readonly Dictionary<string, InviteState> _rowStates = new();
    private (int X, int Y) _anchor;

    public FlyoutWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        AppWindow.IsShownInSwitchers = false;
        AppWindow.SetIcon(AppPaths.AppIconIco);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
            presenter.SetBorderAndTitleBar(true, false);
        }

        WindowHelper.SetRoundedCorners(this);

        Activated += OnActivated;
        AppWindow.Closing += (_, e) =>
        {
            // Hide instead of closing
            e.Cancel = true;
            HideFlyout();
        };

        _ = new WorldListRefresher(DispatcherQueue, Refresh, RefreshUserCounts);
        SignInInfoBar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => ScheduleFit());
        Refresh(rebuild: true);
    }

    public void Toggle()
    {
        if (_isShown)
        {
            HideFlyout();
            return;
        }

        // Do not reopen right after closing
        if (DateTime.UtcNow - _lastHiddenAt < TimeSpan.FromMilliseconds(300)) return;

        ShowFlyout();
    }

    private void ShowFlyout()
    {
        _anchor = WindowHelper.GetCursorPosition();
        Refresh(rebuild: true);
        _isShown = true;
        AppCore.Instances.Refresh(AppCore.GetDisplayWorlds(), TimeSpan.FromSeconds(30));
        FitToContent(estimate: true);
        AppWindow.Show(true);
        Activate();
        WindowHelper.BringToFront(this);
        ScheduleFit();
    }

    public void HideFlyout()
    {
        if (!_isShown) return;
        _isShown = false;
        _lastHiddenAt = DateTime.UtcNow;
        AppWindow.Hide();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) HideFlyout();
    }

    private void RefreshUserCounts() => WorldListRefresher.RefreshUserCounts(WorldList.ItemsSource);

    /// <param name="rebuild">Rebuild the rows even when the worlds are the same.</param>
    private void Refresh(bool rebuild = false)
    {
        SignInInfoBar.IsOpen = !AppCore.Api.IsSignedIn;
        // Refresh user counts while shown
        if (WorldListRefresher.NewRows(WorldList.ItemsSource, rebuild, _isShown, v => new WorldItem(v, 160, _rowStates.GetValueOrDefault(v.Location))) is not { } items) return;

        WorldList.ItemsSource = items;
        WorldList.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        ScheduleFit();
    }

    private void ScheduleFit()
    {
        if (!_isShown) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (_isShown) FitToContent(); });
        // Fit again after animations
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => { if (_isShown) FitToContent(); };
        timer.Start();
    }

    /// <summary>Sizes the window to its content and places it next to the taskbar.</summary>
    private void FitToContent(bool estimate = false)
    {
        var scale = WindowHelper.GetScale(this);
        double height;
        if (estimate || RootGrid.ActualHeight == 0)
        {
            var count = WorldList.Items.Count;
            height = 44 + 49 + (count == 0 ? 150 : count * 76 + 2)
                     + (SignInInfoBar.IsOpen ? 116 : 0);
        }
        else
        {
            // Sum of the row heights
            var content = WorldList.Visibility == Visibility.Visible
                ? WorldList.ActualHeight
                : EmptyPanel.ActualHeight + EmptyPanel.Margin.Top + EmptyPanel.Margin.Bottom;
            height = HeaderText.ActualHeight + HeaderText.Margin.Top + HeaderText.Margin.Bottom
                     + InfoPanel.ActualHeight + InfoPanel.Margin.Top + InfoPanel.Margin.Bottom
                     + content + FooterGrid.ActualHeight;
        }

        height = Math.Clamp(height, MinFlyoutHeight, MaxFlyoutHeight);

        var display = DisplayArea.GetFromPoint(new PointInt32(_anchor.X, _anchor.Y), DisplayAreaFallback.Primary);
        var work = display.WorkArea;
        var outer = display.OuterBounds;

        var w = (int)Math.Round(FlyoutWidth * scale);
        var frame = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);
        var h = (int)Math.Round(height * scale) + frame;
        var margin = (int)Math.Round(ScreenMargin * scale);

        // Follow the taskbar position
        var x = work.X + work.Width - w - margin;
        var y = work.Y + work.Height - h - margin;
        if (work.Y > outer.Y) y = work.Y + margin;
        if (work.X > outer.X) x = work.X + margin;

        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
    }

    private async void OnWorldClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is WorldItem item) await InviteAsync(item);
    }

    private async Task InviteAsync(WorldItem item)
    {
        if (!AppCore.Api.IsSignedIn)
        {
            WorldActions.SignIn();
            return;
        }

        var location = item.Visit.Location;
        var token = ++_inviteToken;

        // Highlight the pressed row
        _rowStates.Clear();
        SetRowState(location, InviteState.Sending);
        var sending = WorldActions.InviteStatus(InviteState.Sending, item.Visit);
        ShowInviteStatus(InviteState.Sending, sending.Title, sending.Message);

        var result = await AppCore.InviteAsync(item.Visit);
        if (token != _inviteToken) return;

        var state = result.Succeeded ? InviteState.Sent : InviteState.Failed;
        SetRowState(location, state);
        if (result.Succeeded)
        {
            var sent = WorldActions.InviteStatus(state, item.Visit);
            ShowInviteStatus(state, sent.Title, sent.Message);
        }
        else
        {
            // Show the error as the text
            ShowInviteStatus(state, result.Error ?? L.Get("Invite_Failed"), L.Format("Invite_FailedDetail", result.Error ?? ""));
        }

        await Task.Delay(TimeSpan.FromSeconds(result.Succeeded ? 8 : 15));
        if (token != _inviteToken) return;
        InviteStatusPanel.Visibility = Visibility.Collapsed;
        SetRowState(location, InviteState.None);
    }

    private void SetRowState(string location, InviteState state)
    {
        if (state == InviteState.None) _rowStates.Remove(location);
        else _rowStates[location] = state;

        foreach (var row in WorldList.Items.OfType<WorldItem>())
        {
            row.InviteState = _rowStates.GetValueOrDefault(row.Visit.Location);
        }
    }

    /// <summary>Shows the invite result in the footer. Long text is cut; the full text is in the tooltip.</summary>
    private void ShowInviteStatus(InviteState state, string text, string detail)
    {
        var sending = state == InviteState.Sending;
        var color = WorldItem.Theme(sending ? "TextFillColorSecondaryBrush"
            : state == InviteState.Sent ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");

        InviteProgress.IsActive = sending;
        InviteProgress.Visibility = sending ? Visibility.Visible : Visibility.Collapsed;
        InviteResultIcon.Visibility = sending ? Visibility.Collapsed : Visibility.Visible;
        InviteResultIcon.Glyph = state == InviteState.Sent ? "" : "";
        InviteResultIcon.Foreground = color;

        InviteStatusText.Text = text;
        InviteStatusText.Foreground = color;
        InviteStatusText.FontWeight = sending ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold;
        ToolTipService.SetToolTip(InviteStatusPanel, detail);
        InviteStatusPanel.Visibility = Visibility.Visible;
    }

    private void OnSignInClick(object sender, RoutedEventArgs e) => WorldActions.SignIn();

    private void OnOpenWebClick(object sender, RoutedEventArgs e)
    {
        HideFlyout();
        WorldActions.OpenVRChatWeb();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => App.Current.ShowMainWindow(AppPage.Settings);

    private void OnEscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        HideFlyout();
    }
}
