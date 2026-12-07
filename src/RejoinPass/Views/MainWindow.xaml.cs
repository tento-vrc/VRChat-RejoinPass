using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using RejoinPass.Native;
using RejoinPass.Services;

namespace RejoinPass.Views;

public sealed partial class MainWindow : Window
{
    private int _previousIndex = -1;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();

        AppWindow.SetIcon(AppPaths.AppIconIco);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        var scale = WindowHelper.GetScale(this);
        WindowHelper.CenterOnWorkArea(AppWindow, new SizeInt32((int)(820 * scale), (int)(680 * scale)));

        // The close button hides the window
        AppWindow.Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;
            AppWindow.Hide();
        };
    }

    public bool IsVisible => AppWindow.IsVisible;

    public void ShowPage(AppPage page)
    {
        Tabs.SelectedItem = Tabs.Items.First(i => (string)i.Tag == page.ToString());
        (ContentFrame.Content as HistoryPage)?.RefreshVisitTimes();
        AppWindow.Show(true);
        Activate();
        WindowHelper.BringToFront(this);
    }

    public void HideWindow() => AppWindow.Hide();

    public void CloseForExit()
    {
        _exiting = true;
        Close();
    }

    private void OnTabSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var item = sender.SelectedItem;
        var index = sender.Items.IndexOf(item);
        var pageType = (item?.Tag as string) switch
        {
            "Excluded" => typeof(ExcludedWorldsPage),
            "Settings" => typeof(SettingsPage),
            _ => typeof(HistoryPage),
        };

        if (ContentFrame.CurrentSourcePageType == pageType) return;

        // Slide left or right by tab position
        var effect = index > _previousIndex ? SlideNavigationTransitionEffect.FromRight : SlideNavigationTransitionEffect.FromLeft;
        ContentFrame.Navigate(pageType, null, _previousIndex < 0
            ? new SuppressNavigationTransitionInfo()
            : new SlideNavigationTransitionInfo { Effect = effect });
        _previousIndex = index;
    }
}
