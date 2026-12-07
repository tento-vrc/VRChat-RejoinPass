using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RejoinPass.Localization;
using RejoinPass.Services;

namespace RejoinPass.Views;

public sealed record LanguageOption(string Code, string Label);

public sealed partial class SettingsPage : Page
{
    private bool _loading;
    private string? _updateStatusKey;
    private string? _updateStatusText;

    public SettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        AppCore.Api.AuthStateChanged += OnAuthStateChanged;
        AppCore.Updater.Progress += OnUpdateProgress;
        Localizer.Instance.PropertyChanged += OnLanguageChanged;

        _loading = true;
        StartupToggle.IsOn = StartupService.IsEnabled;
        AutoUpdateToggle.IsOn = AppCore.AutoUpdate;
        FillLanguages(AppCore.Language);
        _loading = false;

        Refresh();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        AppCore.Api.AuthStateChanged -= OnAuthStateChanged;
        AppCore.Updater.Progress -= OnUpdateProgress;
        Localizer.Instance.PropertyChanged -= OnLanguageChanged;
    }

    private void OnAuthStateChanged() => DispatcherQueue.TryEnqueue(Refresh);

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void OnUpdateProgress(string message) => DispatcherQueue.TryEnqueue(() =>
    {
        _updateStatusKey = null;
        _updateStatusText = message;
        Refresh();
    });

    /// <summary>Sets strings from code. Also called when the language changes.</summary>
    private void Refresh()
    {
        var user = AppCore.Api.CurrentUser;
        AccountCard.Description = user == null ? L.Get("Settings_NotSignedIn") : L.Format("Settings_SignedInAs", user.DisplayName);
        SignOutButton.IsEnabled = user != null;

        var version = L.Format("Settings_Version", AppUpdater.CurrentVersion.ToString(3));
        var status = _updateStatusKey != null ? L.Get(_updateStatusKey) : _updateStatusText;
        VersionCard.Description = string.IsNullOrEmpty(status) ? version : $"{version}　{status}";
    }

    /// <summary>"Match Windows" plus the languages in the Language folder.</summary>
    private void FillLanguages(string selected)
    {
        Localizer.Instance.RefreshAvailable();
        var options = new List<LanguageOption> { new(Localizer.AutoCode, L.Get("Settings_Language_Auto")) };
        options.AddRange(Localizer.Instance.Available.Select(l => new LanguageOption(l.Code, l.Name)));
        LanguagePicker.ItemsSource = options;
        LanguagePicker.SelectedItem = options.FirstOrDefault(o => o.Code.Equals(selected, StringComparison.OrdinalIgnoreCase)) ?? options[0];
    }

    private void OnLanguageSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguagePicker.SelectedItem is not LanguageOption option) return;

        AppCore.Language = option.Code;
        Localizer.Instance.Apply(option.Code);

        // Rebuild the choices
        _loading = true;
        FillLanguages(option.Code);
        _loading = false;
    }

    private void OnAutoUpdateToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppCore.AutoUpdate = AutoUpdateToggle.IsOn;
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateProgress.IsActive = true;
        try
        {
            var result = await AppCore.Updater.CheckAndInstallAsync();
            _updateStatusText = null;
            _updateStatusKey = result switch
            {
                UpdateCheckResult.UpToDate => "Update_UpToDate",
                UpdateCheckResult.NotConfigured => "Update_NotConfigured",
                UpdateCheckResult.NotInstalled => "Update_NotInstalled",
                UpdateCheckResult.Installing => "Update_Restarting",
                _ => "Update_Failed",
            };
            Refresh();
        }
        finally
        {
            UpdateProgress.IsActive = false;
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L.Get("SignOut_Title"),
            Content = L.Get("SignOut_Body"),
            PrimaryButtonText = L.Get("Settings_SignOut"),
            CloseButtonText = L.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        SignOutButton.IsEnabled = false;
        try
        {
            await App.Current.SignOutAsync();
        }
        finally
        {
            SignOutButton.IsEnabled = true;
        }
    }

    private void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            StartupService.SetEnabled(StartupToggle.IsOn);
        }
        catch (Exception ex)
        {
            Log.Write($"[App] Could not change start with Windows: {ex.Message}");
            _loading = true;
            StartupToggle.IsOn = StartupService.IsEnabled;
            _loading = false;
        }
    }
}
