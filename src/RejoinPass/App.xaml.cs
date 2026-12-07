using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using RejoinPass.Localization;
using RejoinPass.Overlay;
using RejoinPass.Services;
using RejoinPass.Tray;
using RejoinPass.Views;

namespace RejoinPass;

public partial class App : Application
{
    // Wait slice while restoring the session
    private static readonly TimeSpan WaitSlice = TimeSpan.FromMilliseconds(500);

    private readonly string[] _args;
    private DispatcherQueue _dispatcher = null!;
    private TrayIcon? _tray;
    private FlyoutWindow? _flyout;
    private MainWindow? _mainWindow;
    private LoginWindow? _login;
    private OverlayService? _overlay;
    private bool _restoring;

    // The connecting view was shown during the last restore
    private bool _connectingShown;
    private bool _startingVisible;
    private bool _exiting;

    public static new App Current => (App)Application.Current;

    public App(string[] args)
    {
        _args = args;
        InitializeComponent();

        // Keep running when every window is closed
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) =>
        {
            Log.Write($"[App] Unhandled exception: {e.Exception}");
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Write($"[App] Unobserved task exception: {e.Exception}");
            e.SetObserved();
        };
    }

    private bool StartedInBackground => _args.Contains(StartupService.BackgroundArgument, StringComparer.OrdinalIgnoreCase);

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        AppCore.Initialize();

        // Set the language before creating windows
        Resources["Loc"] = Localizer.Instance;
        Localizer.Instance.Apply(AppCore.Language);
        Localizer.Instance.PropertyChanged += (_, _) => BuildTrayMenu();
        AppCore.OpenAppRequested += page => _dispatcher.TryEnqueue(() => ShowMainWindow(page));
        AppCore.Api.SignInRequired += OnSignInRequired;
        AppCore.Api.SessionInterrupted += () => _dispatcher.TryEnqueue(() =>
        {
            if (!_restoring) _ = StartSessionAsync(resuming: true);
        });

        // Retry soon when the network comes back
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (_, e) =>
        {
            if (e.IsAvailable) AppCore.Api.NetworkChanged();
        };

        _tray = new TrayIcon(AppPaths.AppIconIco, AppPaths.DisplayName);
        _tray.Clicked += ToggleFlyout;
        _tray.BalloonClicked += OnBalloonClicked;
        BuildTrayMenu();

        // First run: show the icon on the taskbar
        if (!AppCore.TrayIconPromoted) _ = Task.Run(TrayPromotion.PromoteOnceAsync);

        // Create the flyout up front
        _flyout = new FlyoutWindow();

        _overlay = new OverlayService();
        _overlay.Start();

        _startingVisible = !StartedInBackground;
        _ = StartSessionAsync();

        // Exit when an update is ready
        AppCore.Updater.RestartRequired += () => _dispatcher.TryEnqueue(ExitApp);
        if (AppCore.AutoUpdate)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                await AppCore.Updater.CheckAndInstallAsync().ConfigureAwait(false);
            });
        }
    }

    /// <summary>Builds the tray right-click menu.</summary>
    private void BuildTrayMenu()
    {
        if (_tray == null) return;
        _tray.MenuItems.Clear();
        _tray.MenuItems.Add((L.Get("Tray_OpenSettings"), () => ShowMainWindow(AppPage.Settings), true));
        _tray.MenuItems.Add(null);
        _tray.MenuItems.Add((L.Get("Tray_Exit"), ExitApp, false));
    }

    /// <summary>Handles a launch redirected from a second process (off the UI thread).</summary>
    public static void OnRedirectedActivation(AppActivationArguments e)
    {
        var arguments = e.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch ? launch.Arguments ?? "" : "";
        if (arguments.Contains(StartupService.BackgroundArgument, StringComparison.OrdinalIgnoreCase)) return;

        if (Application.Current is App app)
        {
            app._dispatcher?.TryEnqueue(() => app.ShowMainWindow(AppPage.History));
        }
    }

    private void ToggleFlyout()
    {
        // Not signed in: open sign-in
        if (!AppCore.Api.IsSignedIn)
        {
            ShowMainWindow(AppPage.History);
            return;
        }

        _flyout?.Toggle();
    }

    /// <summary>Opens the main window when signed in, otherwise the sign-in window.</summary>
    public void ShowMainWindow(AppPage page)
    {
        _flyout?.HideFlyout();

        var client = AppCore.Api;
        if (!client.IsSignedIn)
        {
            ShowLogin(client.NeedsSignIn ? LoginView.Attention : _restoring ? LoginView.Connecting : LoginView.Credentials);
            return;
        }

        _mainWindow ??= new MainWindow();
        _mainWindow.ShowPage(page);
    }

    public async Task SignOutAsync()
    {
        await AppCore.Api.SignOutAsync();
        _mainWindow?.HideWindow();
        ShowLogin();
    }

    /// <summary>Restores the stored session or asks for sign-in. With <paramref name="resuming"/>, no window is opened unless one is showing.</summary>
    private async Task StartSessionAsync(bool resuming = false)
    {
        // Null: signed in with the password or exiting
        if (await RestoreSessionAsync() is not { } restored)
        {
            _startingVisible = false;
            return;
        }

        var quiet = resuming || StartedInBackground;

        _dispatcher.TryEnqueue(() =>
        {
            _startingVisible = false;

            if (restored != SessionRestore.Restored)
            {
                // Nothing stored
                if (!AppCore.Api.NeedsSignIn)
                {
                    if (quiet && _login == null)
                    {
                        // Started with Windows: notify from the tray
                        _tray?.Notify(L.Get("Notify_NotSignedIn_Title"), L.Get("Notify_NotSignedIn_Body"));
                    }
                    else
                    {
                        ShowLogin();
                        _login?.ShowCredentials();
                    }
                }

                return;
            }

            // Do not open a window if the connecting view was closed
            var dismissed = _connectingShown && _login == null;
            _login?.Close();
            if (!quiet && !dismissed) ShowMainWindow(AppPage.History);
        });
    }

    /// <summary>Retries the stored session until VRChat answers, waiting out the back-off before each attempt.</summary>
    private async Task<SessionRestore?> RestoreSessionAsync()
    {
        var client = AppCore.Api;
        var connectingAsked = false;
        _connectingShown = false;
        _restoring = true;
        try
        {
            while (!_exiting)
            {
                if (client.BackoffRemaining > TimeSpan.Zero)
                {
                    Log.Write($"[App] Trying the stored session again in {client.BackoffRemaining.TotalSeconds:F0}s");
                }

                while (!_exiting && (client.BackoffRemaining > TimeSpan.Zero || client.IsSigningIn))
                {
                    var remaining = client.BackoffRemaining;
                    await Task.Delay(remaining > TimeSpan.Zero && remaining < WaitSlice ? remaining : WaitSlice);
                }

                if (_exiting || client.IsSignedIn) break;

                var result = await client.RestoreSessionAsync();
                if (result != SessionRestore.Unavailable) return result;

                // Show the connecting view when started by hand
                if (_startingVisible && !connectingAsked)
                {
                    connectingAsked = true;
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_restoring || client.IsSignedIn || client.NeedsSignIn) return;
                        _connectingShown = true;
                        ShowLogin(LoginView.Connecting);
                    });
                }
            }

            return null;
        }
        finally
        {
            _restoring = false;
        }
    }

    private void ShowLogin(LoginView view = LoginView.Credentials)
    {
        if (_login == null)
        {
            _login = new LoginWindow();
            _login.SignedIn += OnSignedIn;
            _login.Closed += OnLoginWindowClosed;
        }

        switch (view)
        {
            case LoginView.Attention:
                _login.ShowAttention();
                break;
            case LoginView.Connecting:
                _login.ShowConnecting();
                break;
            case LoginView.Credentials when _login.IsConnecting:
                _login.ShowCredentials();
                break;
        }

        _login.BringToFront();
    }

    private void OnSignedIn() => _dispatcher.TryEnqueue(() =>
    {
        _startingVisible = false;
        ShowMainWindow(AppPage.History);
    });

    private void OnLoginWindowClosed(object sender, WindowEventArgs args)
    {
        if (_login != null)
        {
            _login.SignedIn -= OnSignedIn;
            _login.Closed -= OnLoginWindowClosed;
            _login = null;
        }
    }

    /// <summary>The stored session was refused twice: show sign-in if a window is open, otherwise notify.</summary>
    private void OnSignInRequired() => _dispatcher.TryEnqueue(() =>
    {
        if (!AppCore.Api.NeedsSignIn) return;

        if (_login != null || _mainWindow?.IsVisible == true || _startingVisible)
        {
            ShowLogin(LoginView.Attention);
            return;
        }

        var outage = AppCore.Api.Health == ServiceHealth.Incident;
        _tray?.Notify(
            L.Get(outage ? "Login_Outage_Title" : "Notify_SignedOut_Title"),
            L.Get(outage ? "Notify_Outage_Body" : "Notify_SignedOut_Body"),
            warning: true);
    });

    /// <summary>Opens sign-in or the main window from a notification click.</summary>
    private void OnBalloonClicked()
    {
        if (AppCore.Api.NeedsSignIn) ShowLogin(LoginView.Attention);
        else ShowMainWindow(AppPage.History);
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _overlay?.Dispose();
        _tray?.Dispose();
        AppCore.Shutdown();
        _flyout?.Close();
        _mainWindow?.CloseForExit();
        _login?.Close();
        Exit();
    }
}
