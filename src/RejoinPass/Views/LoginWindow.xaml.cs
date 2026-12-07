using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;
using RejoinPass.Localization;
using RejoinPass.Native;
using RejoinPass.Services;

namespace RejoinPass.Views;

public enum LoginView
{
    Credentials,
    Connecting,
    Attention,
}

/// <summary>Sign-in window, including two-factor entry.</summary>
public sealed partial class LoginWindow : Window
{
    private const int DefaultWidth = 460;
    private const int DefaultHeight = 640;
    private const int RetryCooldownSeconds = 60;

    // Back-off shortened to this while the window is shown
    private const int WatchedRetrySeconds = 30;

    // Status page check interval
    private const int StatusRecheckSeconds = 60;

    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcher;
    private TaskCompletionSource<string?>? _twoFactor;
    private DispatcherTimer? _cooldown;
    private DispatcherTimer? _resend;
    private DateTimeOffset _retryAllowedAt;
    private DateTimeOffset _statusCheckedAt;
    private bool _cancelled;
    private bool _busy;
    private bool _closed;

    // The user chose the password view
    private bool _passwordChosen;

    // Result of the last retry
    private SessionRestore _lastRetry = SessionRestore.SignedOut;

    public LoginWindow()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.SetIcon(AppPaths.AppIconIco);
        SizeAndCentre();

        UsernameBox.Text = AppCore.Api.SavedUsername ?? "";

        Activated += OnActivated;
        Closed += OnClosed;
        DrawOutageBanner();
    }

    /// <summary>Raised once sign-in completes, just before the window closes.</summary>
    public event Action? SignedIn;

    public bool IsConnecting => ConnectingPanel.Visibility == Visibility.Visible;

    /// <summary>Shows the connecting view and brings the next attempt forward.</summary>
    public void ShowConnecting()
    {
        if (_passwordChosen || IsSigningIn) return;

        ShowPanel(ConnectingPanel);
        AppCore.Api.HurryUp(TimeSpan.FromSeconds(WatchedRetrySeconds));
    }

    /// <summary>Shown when the stored session was refused twice: retry or sign in again.</summary>
    public void ShowAttention()
    {
        if (IsSigningIn) return;

        var outage = AppCore.Api.Health == ServiceHealth.Incident;
        AttentionGlyph.Glyph = outage ? "" : "";
        AttentionTitle.Text = L.Get(outage ? "Login_Outage_Title" : "Login_Attention_Expired_Title");
        AttentionMessage.Text = L.Get(outage ? "Login_Attention_Outage" : "Login_Attention_Expired");

        RetryButton.Visibility = outage ? Visibility.Visible : Visibility.Collapsed;
        SignInAgainButton.Style = outage ? null : (Style)Application.Current.Resources["AccentButtonStyle"];

        ShowPanel(AttentionPanel);
        DrawRetryButton();
    }

    /// <summary>A sign-in with the password is in progress.</summary>
    private bool IsSigningIn => _twoFactor != null || AppCore.Api.IsSigningIn;

    private void ShowPanel(UIElement panel)
    {
        foreach (var each in new UIElement[] { CredentialsPanel, ConnectingPanel, AttentionPanel, TwoFactorPanel })
        {
            each.Visibility = each == panel ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Shows the connecting view while the stored session is retried in the background.</summary>
    private void OnUsePasswordClick(object sender, RoutedEventArgs e)
    {
        _passwordChosen = true;
        ShowCredentials();
        FocusFirstField();
    }

    private void FocusFirstField()
    {
        if (UsernameBox.Text.Length > 0) PasswordField.Focus(FocusState.Programmatic);
        else UsernameBox.Focus(FocusState.Programmatic);
    }

    public void BringToFront()
    {
        AppWindow.Show(true);
        Activate();
        WindowHelper.BringToFront(this);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        Closed -= OnClosed;
        _closed = true;
        _cooldown?.Stop();
        _resend?.Stop();

        // Closing during code entry cancels the sign-in
        SubmitCode(null);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnActivated;
        FocusFirstField();
    }

    private void SizeAndCentre()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        var scale = WindowHelper.GetScale(this);
        WindowHelper.CenterOnWorkArea(AppWindow, new SizeInt32((int)(DefaultWidth * scale), (int)(DefaultHeight * scale)));
    }

    private void OnFieldKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && !_busy)
        {
            e.Handled = true;
            _ = SignInAsync();
        }
    }

    private void OnSignInClick(object sender, RoutedEventArgs e) => _ = SignInAsync();

    private async Task SignInAsync()
    {
        if (_busy) return;

        var username = UsernameBox.Text.Trim();
        var password = PasswordField.Password;

        ErrorInfo.IsOpen = false;
        _cancelled = false;
        SetBusy(true);

        var client = AppCore.Api;
        Func<TwoFactorRequest, Task<string?>> prompt = RequestCodeAsync;
        client.TwoFactorPrompt = prompt;

        try
        {
            await client.SignInAsync(username, password);
            if (_closed) return;
            PasswordField.Password = "";
            SignedIn?.Invoke();
            Close();
        }
        catch (Exception ex)
        {
            // Cancelled by the user
            if (!_cancelled) Log.Write($"[Login] Sign-in failed: {VRChatApiClient.ForLog(ex.Message)}");
            if (_closed) return;
            ShowCredentials();

            if (!_cancelled)
            {
                ErrorInfo.Message = L.Format("Login_Failed", ex.Message);
                ErrorInfo.IsOpen = true;
                _statusCheckedAt = default;
                DrawOutageBanner();
            }
        }
        finally
        {
            // Only if not replaced by another window
            if (client.TwoFactorPrompt == prompt) client.TwoFactorPrompt = null;
            SetBusy(false);
        }
    }

    /// <summary>Waits for the user to enter a code. Returns null when the window is closed.</summary>
    private Task<string?> RequestCodeAsync(TwoFactorRequest request)
    {
        if (_closed) return Task.FromResult<string?>(null);

        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _twoFactor = completion;
        if (!_dispatcher.TryEnqueue(() => ShowTwoFactor(request))) completion.TrySetResult(null);
        return completion.Task;
    }

    private void ShowTwoFactor(TwoFactorRequest request)
    {
        if (_closed)
        {
            SubmitCode(null);
            return;
        }

        var isEmail = request.Type.Equals("emailOtp", StringComparison.OrdinalIgnoreCase);

        TwoFactorMessage.Text = L.Get(isEmail ? "Login_TwoFactor_Email" : "Login_TwoFactor_App");
        ResendButton.Visibility = isEmail ? Visibility.Visible : Visibility.Collapsed;

        // Show a refused code's reason on this view
        TwoFactorError.Message = request.Error ?? "";
        TwoFactorError.IsOpen = request.Error != null;
        CodeBox.Text = "";

        ShowPanel(TwoFactorPanel);
        SetBusy(false);
        DrawResendButton();
        DrawOutageBanner();
        CodeBox.Focus(FocusState.Programmatic);
    }

    public void ShowCredentials()
    {
        if (_closed) return;

        ShowPanel(CredentialsPanel);
        DrawOutageBanner();
    }

    /// <summary>Shows a VRChat outage before sign-in.</summary>
    private async void DrawOutageBanner()
    {
        if (DateTimeOffset.UtcNow - _statusCheckedAt < TimeSpan.FromSeconds(StatusRecheckSeconds)) return;
        _statusCheckedAt = DateTimeOffset.UtcNow;

        try
        {
            var outage = await VRChatStatusPage.CheckAsync() == ServiceHealth.Incident;
            if (_closed) return;
            OutageInfo.IsOpen = outage && CredentialsPanel.Visibility == Visibility.Visible;
            TwoFactorOutage.IsOpen = outage && TwoFactorPanel.Visibility == Visibility.Visible;
        }
        catch (Exception ex)
        {
            Log.Write($"[Login] Could not show the outage banner: {ex.Message}");
        }
    }

    /// <summary>Retries the stored session, then shows the password view.</summary>
    private async void OnSignInAgainClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        if (DateTimeOffset.UtcNow >= _retryAllowedAt && await TryRetryAsync() == SessionRestore.Restored) return;
        if (_closed) return;

        StopCooldown();
        if (_lastRetry == SessionRestore.SignedOut) AppCore.Api.ForgetSession();
        UsernameBox.Text = AppCore.Api.SavedUsername ?? "";
        ShowCredentials();
        FocusFirstField();
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_busy || DateTimeOffset.UtcNow < _retryAllowedAt) return;
        if (await TryRetryAsync() == SessionRestore.Restored || _closed) return;

        // At most once a minute
        _retryAllowedAt = DateTimeOffset.UtcNow.AddSeconds(RetryCooldownSeconds);
        ShowAttention();
        _cooldown ??= CreateTimer(DrawRetryButton);
        _cooldown.Start();
    }

    /// <summary>Retries the stored session; the window closes on success.</summary>
    private async Task<SessionRestore> TryRetryAsync()
    {
        SetBusy(true);
        try
        {
            _lastRetry = await AppCore.Api.RetryAsync();
        }
        finally
        {
            SetBusy(false);
        }

        if (_lastRetry == SessionRestore.Restored && !_closed)
        {
            SignedIn?.Invoke();
            Close();
        }

        return _lastRetry;
    }

    private void DrawRetryButton()
    {
        var remaining = VRChatApiClient.SecondsUntil(_retryAllowedAt);
        if (remaining <= 0)
        {
            StopCooldown();
            RetryButton.Content = L.Get("Login_Retry");
            RetryButton.IsEnabled = !_busy;
            return;
        }

        RetryButton.Content = L.Format("Login_RetryWait", remaining);
        RetryButton.IsEnabled = false;
    }

    private void StopCooldown()
    {
        _cooldown?.Stop();
        _retryAllowedAt = default;
    }

    private void OnCodeChanged(object sender, TextChangedEventArgs e) => VerifyButton.IsEnabled = CodeBox.Text.Trim().Length > 0;

    private void OnCodeKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && VerifyButton.IsEnabled)
        {
            e.Handled = true;
            SubmitCode(CodeBox.Text.Trim());
        }
    }

    private void OnVerifyClick(object sender, RoutedEventArgs e) => SubmitCode(CodeBox.Text.Trim());

    private void OnBackClick(object sender, RoutedEventArgs e) => SubmitCode(null);

    private void SubmitCode(string? code)
    {
        var completion = _twoFactor;
        _twoFactor = null;
        if (code != null) SetBusy(true);
        else _cancelled = true;
        completion?.TrySetResult(code);
    }

    private void OnResendClick(object sender, RoutedEventArgs e)
    {
        if (AppCore.Api.ResendCooldownSeconds > 0) return;
        _ = AppCore.Api.ResendEmailOtpAsync();
        DrawResendButton();
    }

    /// <summary>Requests a new email code.</summary>
    private void DrawResendButton()
    {
        var remaining = AppCore.Api.ResendCooldownSeconds;
        if (remaining <= 0)
        {
            _resend?.Stop();
            ResendButton.Content = L.Get("Login_TwoFactor_Resend");
            ResendButton.IsEnabled = true;
            return;
        }

        ResendButton.Content = L.Format("Login_TwoFactor_ResendWait", remaining);
        ResendButton.IsEnabled = false;
        _resend ??= CreateTimer(DrawResendButton);
        _resend.Start();
    }

    private static DispatcherTimer CreateTimer(Action tick)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => tick();
        return timer;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (_closed) return;

        BusyRing.IsActive = busy;
        BusyValue.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignInButton.IsEnabled = !busy;
        UsernameBox.IsEnabled = !busy;
        PasswordField.IsEnabled = !busy;
        VerifyButton.IsEnabled = !busy && CodeBox.Text.Trim().Length > 0;
        CodeBox.IsEnabled = !busy;
        SignInAgainButton.IsEnabled = !busy;
        RetryButton.IsEnabled = !busy && DateTimeOffset.UtcNow >= _retryAllowedAt;
    }
}
