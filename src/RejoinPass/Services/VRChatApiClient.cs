using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RejoinPass.Localization;

namespace RejoinPass.Services;

public sealed record CurrentUserInfo(string DisplayName, string? HomeWorldId);

public sealed record ApiResult(bool Succeeded, string? Error);

public sealed record WorldInfo(string Name, string? ThumbnailImageUrl);

/// <summary>Request shown in the two-factor view, with the error from the previous attempt.</summary>
public readonly record struct TwoFactorRequest(string Type, string? Error);

public enum SessionRestore
{
    Restored,
    SignedOut,
    Unavailable,
}

public sealed class VRChatAuthException(string message) : Exception(message);

/// <summary>VRChat API client (https://api.vrchat.cloud/api/1).</summary>
public sealed class VRChatApiClient
{
    public const string BaseUrl = "https://api.vrchat.cloud/api/1";

    // Back-off: 15, 30, 60, 120, 240, 480, then 900 seconds
    private const int BackoffFirstSeconds = 15;
    private const int BackoffCeilingSeconds = 900;
    private const int BackoffSteps = 6;
    private const int RetryAfterCeilingSeconds = 3600;
    private const double JitterShare = 0.25;
    private const int JitterCeilingSeconds = 15;
    private const int UnauthorizedLimit = 2;
    private const int ResendIntervalSeconds = 60;

    // Delay before retrying after the network comes back
    private const int NetworkBackSeconds = 3;

    private const int MaxImageBytes = 10 * 1024 * 1024;
    private const int MaxImageRedirects = 5;

    private const int MaxResponseBytes = 4 * 1024 * 1024;

    // Minimum gap between two requests, shared by the whole app
    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(1);

    /// <summary>User-Agent sent with every request.</summary>
    private static readonly string UserAgent = $"RejoinPass/{AppUpdater.CurrentVersion.ToString(3)} https://github.com/tento-vrc";

    private readonly object _sync = new();
    private readonly object _paceGate = new();
    private readonly PriorityQueue<TaskCompletionSource, (int Priority, long Order)> _paceQueue = new();
    private long _paceOrder;
    private bool _pacing;
    private DateTime _lastRequestUtc;
    private readonly HttpClient _imageHttp;
    private CookieContainer _cookies = new();
    private HttpClient _http;

    private string? _username;
    private string? _password;
    private DateTimeOffset _backoffUntil;

    // Back-off end requested by VRChat (Retry-After)
    private DateTimeOffset _retryAfterUntil;
    private DateTimeOffset _resendAllowedAt;
    private DateTimeOffset _signInAllowedAt;
    private int _backoffStep;
    private int _unauthorized;

    /// <summary>The last restore could not reach VRChat.</summary>
    private bool _unreachable;

    private volatile bool _signingIn;

    // Incremented whenever the cookies are replaced
    private int _generation;

    public VRChatApiClient()
    {
        _http = CreateClient(_cookies);

        // Client for images: no cookies, redirects followed manually
        _imageHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = MaxImageBytes,
        };
        Identify(_imageHttp);
    }

    public static void Identify(HttpClient client) => client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);

    public CurrentUserInfo? CurrentUser { get; private set; }

    public bool IsSignedIn => CurrentUser != null;

    /// <summary>A sign-in with the password is in progress.</summary>
    public bool IsSigningIn => _signingIn;

    public string? SavedUsername => SecretStore.Instance.Username;

    /// <summary>The stored session was refused twice; automatic attempts are stopped.</summary>
    public bool NeedsSignIn { get; private set; }

    /// <summary>Status page result from the last refusal.</summary>
    public ServiceHealth Health { get; private set; } = ServiceHealth.Operational;

    /// <summary>Asks for the code; return null to give up signing in.</summary>
    public Func<TwoFactorRequest, Task<string?>>? TwoFactorPrompt { get; set; }

    /// <summary>Raised on sign-in, sign-out and session expiry. May be raised off the UI thread.</summary>
    public event Action? AuthStateChanged;

    /// <summary>Raised on the second refusal, after the status page has been checked.</summary>
    public event Action? SignInRequired;

    /// <summary>A request was refused once while signed in.</summary>
    public event Action? SessionInterrupted;

    public TimeSpan BackoffRemaining
    {
        get
        {
            lock (_sync)
            {
                var remaining = _backoffUntil - DateTimeOffset.UtcNow;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    public int ResendCooldownSeconds
    {
        // Includes the sign-in wait
        get { lock (_sync) return SecondsUntil(_resendAllowedAt > _signInAllowedAt ? _resendAllowedAt : _signInAllowedAt); }
    }

    /// <summary>Whole seconds left until <paramref name="at"/>, rounded up (0 once it has passed).</summary>
    public static int SecondsUntil(DateTimeOffset at)
    {
        var remaining = (at - DateTimeOffset.UtcNow).TotalSeconds;
        return remaining <= 0 ? 0 : (int)Math.Ceiling(remaining);
    }

    /// <summary>Formats a message for the log: one line, up to 300 characters, account IDs removed.</summary>
    public static string ForLog(string message)
    {
        var text = VRChatLocation.Redact(string.Concat(message.Select(c => char.IsControl(c) ? ' ' : c)));
        return text.Length > 300 ? text[..300] : text;
    }

    /// <summary>Shortens the back-off to at most <paramref name="within"/>, but not before Retry-After.</summary>
    public void HurryUp(TimeSpan within)
    {
        lock (_sync)
        {
            var limit = DateTimeOffset.UtcNow + within;
            if (limit < _retryAfterUntil) limit = _retryAfterUntil;
            if (_backoffUntil <= limit) return;
            _backoffUntil = limit;
        }
    }

    /// <summary>Brings the next restore forward if the last one could not reach VRChat.</summary>
    public void NetworkChanged()
    {
        lock (_sync)
        {
            if (!_unreachable) return;
        }

        HurryUp(TimeSpan.FromSeconds(NetworkBackSeconds));
    }

    /// <summary>Signs in again with the stored cookies.</summary>
    public async Task<SessionRestore> RestoreSessionAsync()
    {
        var cookies = SecretStore.Instance.LoadCookies();
        if (cookies.Count == 0) return SessionRestore.SignedOut;

        // Not while a password sign-in is in progress
        if (_signingIn) return SessionRestore.Unavailable;
        var generation = ResetHttp(cookies);

        try
        {
            if (!await PaceAsync("GET /auth/user (session restore)").ConfigureAwait(false)) return SessionRestore.Unavailable;
            using var response = await Client().GetAsync($"{BaseUrl}/auth/user").ConfigureAwait(false);
            Log.Write($"[VRChat] Session restore: HTTP {(int)response.StatusCode}");
            lock (_sync) _unreachable = false;

            // The cookies were replaced meanwhile
            if (IsStale(generation)) return SessionRestore.Unavailable;

            if (ShouldBackOff(response.StatusCode))
            {
                // VRChat is busy or down: wait and retry
                Backoff(response, $"Session restore held up: HTTP {(int)response.StatusCode}");
                return SessionRestore.Unavailable;
            }

            // Refused, or no account in the response
            var body = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync().ConfigureAwait(false) : "";
            if (ReadUser(body) is not { } user)
            {
                if (response.IsSuccessStatusCode) Log.Write("[VRChat] Session restore: the response named no account");

                await HandleUnauthorizedAsync(restoring: true).ConfigureAwait(false);
                return NeedsSignIn ? SessionRestore.SignedOut : SessionRestore.Unavailable;
            }

            Recovered();
            PersistCookies();
            SetCurrentUser(user);
            Log.Write("[VRChat] Signed in from the stored session");
            return SessionRestore.Restored;
        }
        catch (Exception ex)
        {
            if (IsStale(generation)) return SessionRestore.Unavailable;

            // No connection at all (not a timeout)
            lock (_sync) _unreachable = ex is HttpRequestException { StatusCode: null };
            Backoff(null, $"Session restore failed: {ex.Message}");
            return SessionRestore.Unavailable;
        }
    }

    /// <summary>Signs in with a username and password. Two-factor codes are asked for through <see cref="TwoFactorPrompt"/>.</summary>
    public async Task SignInAsync(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            throw new VRChatAuthException(L.Get("Login_EnterCredentials"));
        }

        // Wait requested by VRChat after the last attempt
        if (SignInWaitSeconds is var wait and > 0) throw new VRChatAuthException(L.Format("Error_RateLimited", wait));

        _signingIn = true;
        _username = username;
        _password = password;
        ResetHttp(null);

        try
        {
            var body = await AuthUserWithBasicAsync().ConfigureAwait(false);

            var twoFactor = ReadTwoFactorType(body);
            if (twoFactor != null)
            {
                Log.Write($"[VRChat] Two-factor authentication required ({twoFactor})");
                await VerifyTwoFactorAsync(twoFactor).ConfigureAwait(false);

                await PaceAsync("GET /auth/user (after two-factor)", urgent: true).ConfigureAwait(false);
                using var afterVerify = await Client().GetAsync($"{BaseUrl}/auth/user").ConfigureAwait(false);
                Log.Write($"[VRChat] /auth/user after two-factor: HTTP {(int)afterVerify.StatusCode}");
                if (ShouldBackOff(afterVerify.StatusCode)) HoldSignIn(afterVerify, $"Sign-in held up after two-factor: HTTP {(int)afterVerify.StatusCode}");
                body = await afterVerify.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!afterVerify.IsSuccessStatusCode) throw new VRChatAuthException(ErrorMessage(afterVerify.StatusCode, body));
            }

            if (ReadUser(body) is not { } user)
            {
                throw new VRChatAuthException(L.Get("Login_NoAccount"));
            }

            Recovered();
            SecretStore.Instance.SaveUsername(username);
            PersistCookies();
            SetCurrentUser(user);
            Log.Write("[VRChat] Signed in");
        }
        catch (HttpRequestException ex)
        {
            throw new VRChatAuthException(L.Format("Error_Connect", ex.Message));
        }
        catch (TaskCanceledException)
        {
            throw new VRChatAuthException(L.Get("Error_NoResponse"));
        }
        finally
        {
            // Forget the password
            _password = null;
            _signingIn = false;
        }
    }

    /// <summary>Requests a new email code by sending Basic auth again.</summary>
    public async Task ResendEmailOtpAsync()
    {
        if (_username == null || _password == null || ResendCooldownSeconds > 0) return;

        try
        {
            await AuthUserWithBasicAsync().ConfigureAwait(false);
            Log.Write("[VRChat] Requested a new email code");
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Could not request a new email code: {ForLog(ex.Message)}");
        }
    }

    /// <summary>Signs out on VRChat and removes the stored data.</summary>
    public async Task SignOutAsync()
    {
        try
        {
            if (IsSignedIn || SecretStore.Instance.HasSession)
            {
                await PaceAsync("PUT /logout", urgent: true).ConfigureAwait(false);
                using var _ = await Client().PutAsync($"{BaseUrl}/logout", null).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Sign-out request failed: {ex.Message}");
        }

        Recovered();
        _username = null;
        _password = null;
        SecretStore.Instance.Clear();
        ResetHttp(null);
        SetCurrentUser(null);
        Log.Write("[VRChat] Signed out");
    }

    /// <summary>Retries the stored session manually.</summary>
    public async Task<SessionRestore> RetryAsync()
    {
        ClearBackoff();

        // One refusal left before sign-in is required
        _unauthorized = UnauthorizedLimit - 1;
        NeedsSignIn = false;

        var result = await RestoreSessionAsync().ConfigureAwait(false);
        if (result == SessionRestore.Restored) return result;

        NeedsSignIn = true;
        AuthStateChanged?.Invoke();
        return result;
    }

    /// <summary>Discards the stored session.</summary>
    public void ForgetSession()
    {
        Recovered();
        SecretStore.Instance.SaveCookies([]);
        ResetHttp(null);
        SetCurrentUser(null);
        Log.Write("[VRChat] Stored session discarded at the user's request");
    }

    /// <summary>Reads the current home world ID. Null when it could not be read.</summary>
    public async Task<string?> GetHomeWorldIdAsync()
    {
        if (!IsSignedIn || BackoffRemaining > TimeSpan.Zero) return null;

        try
        {
            if (!await PaceAsync("GET /auth/user (home world)").ConfigureAwait(false)) return null;
            using var response = await Client().GetAsync($"{BaseUrl}/auth/user").ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Log.Write($"[VRChat] Home world: HTTP {(int)response.StatusCode}");
                if (ShouldBackOff(response.StatusCode)) Backoff(response, "Home world lookup held up");
                return null;
            }

            Succeeded();
            return ReadUser(await response.Content.ReadAsStringAsync().ConfigureAwait(false))?.HomeWorldId;
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Could not read the home world: {ex.Message}");
            return null;
        }
    }

    /// <summary>POST /invite/myself/to/{worldId}:{instanceId} — sends yourself an invite to the instance.</summary>
    public async Task<ApiResult> InviteSelfAsync(string worldId, string instanceId)
    {
        if (!IsSignedIn) return new ApiResult(false, L.Get("Invite_NotSignedIn"));
        if (!VRChatLocation.IsValid(worldId, instanceId)) return new ApiResult(false, L.Format("Invite_NotFound", VRChatLocation.ForLog(worldId, instanceId)));
        if (BackoffRemaining is { Ticks: > 0 } wait)
        {
            return new ApiResult(false, L.Format("Error_RateLimited", Math.Ceiling(wait.TotalSeconds)));
        }

        // "~", "(" and ")" are sent unescaped
        var location = VRChatLocation.Combine(worldId, instanceId);
        var logged = VRChatLocation.ForLog(worldId, instanceId);
        try
        {
            await PaceAsync($"POST /invite/myself/to/{logged}", urgent: true).ConfigureAwait(false);
            using var response = await Client().PostAsync($"{BaseUrl}/invite/myself/to/{location}", null).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var message = response.IsSuccessStatusCode ? "" : ErrorMessage(response.StatusCode, body);
            Log.Write($"[VRChat] Invite {logged}: HTTP {(int)response.StatusCode}"
                      + (response.IsSuccessStatusCode ? "" : $" {ForLog(message)}"));

            if (response.IsSuccessStatusCode)
            {
                Succeeded();
                _unauthorized = 0;
                PersistCookies();
                return new ApiResult(true, null);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await HandleUnauthorizedAsync(restoring: false).ConfigureAwait(false);
                return new ApiResult(false, L.Get("Invite_Rejected"));
            }

            if (ShouldBackOff(response.StatusCode)) Backoff(response, $"Invite held up: HTTP {(int)response.StatusCode}");

            var error = response.StatusCode switch
            {
                HttpStatusCode.NotFound => L.Format("Invite_NotFound", message),
                HttpStatusCode.Forbidden => L.Format("Invite_Forbidden", message),
                _ => message,
            };
            return new ApiResult(false, error);
        }
        catch (Exception ex)
        {
            Backoff(null, $"Invite failed: {ex.Message}");
            return new ApiResult(false, L.Format("Error_Connect", ex.Message));
        }
    }

    /// <summary>GET /instances/{worldId}:{instanceId}: user count and capacity. Null on failure.</summary>
    public async Task<InstanceStatus?> GetInstanceAsync(string worldId, string instanceId)
    {
        if (!IsSignedIn || BackoffRemaining > TimeSpan.Zero || !VRChatLocation.IsValid(worldId, instanceId)) return null;

        var location = VRChatLocation.Combine(worldId, instanceId);
        var logged = VRChatLocation.ForLog(worldId, instanceId);
        try
        {
            if (!await PaceAsync($"GET /instances/{logged}").ConfigureAwait(false)) return null;
            using var response = await Client().GetAsync($"{BaseUrl}/instances/{location}").ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return new InstanceStatus(null, null, Closed: true);
            if (!response.IsSuccessStatusCode)
            {
                Log.Write($"[VRChat] Instance {logged}: HTTP {(int)response.StatusCode}");
                if (ShouldBackOff(response.StatusCode)) Backoff(response, "Instance lookup held up");
                return null;
            }

            Succeeded();

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // An invalid instance ID returns "null"
            if (root.ValueKind != JsonValueKind.Object) return new InstanceStatus(null, null, Closed: true);

            var closed = root.TryGetProperty("closedAt", out var closedAt) && closedAt.ValueKind == JsonValueKind.String;
            // Prefer userCount over n_users
            var users = GetInt(root, "userCount") ?? GetInt(root, "n_users");
            var capacity = GetInt(root, "capacity") ?? GetInt(root, "recommendedCapacity");
            return new InstanceStatus(users, capacity, closed);
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Could not read the instance ({logged}): {ex.Message}");
            return null;
        }
    }

    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;

    /// <summary>GET /worlds/{worldId}: name and thumbnail URL.</summary>
    public async Task<WorldInfo?> GetWorldAsync(string worldId)
    {
        if (!IsSignedIn || BackoffRemaining > TimeSpan.Zero || !VRChatLocation.IsValidWorld(worldId)) return null;

        try
        {
            if (!await PaceAsync($"GET /worlds/{worldId}").ConfigureAwait(false)) return null;
            using var response = await Client().GetAsync($"{BaseUrl}/worlds/{worldId}").ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Log.Write($"[VRChat] World {worldId}: HTTP {(int)response.StatusCode}");
                if (ShouldBackOff(response.StatusCode)) Backoff(response, "World lookup held up");
                return null;
            }

            Succeeded();
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new WorldInfo(
                GetString(root, "name") ?? "",
                GetString(root, "thumbnailImageUrl") ?? GetString(root, "imageUrl"));
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Could not read the world ({worldId}): {ex.Message}");
            return null;
        }
    }

    /// <summary>Downloads an image hosted on VRChat's servers.</summary>
    public async Task<byte[]?> DownloadImageAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !IsVRChatHost(uri.Host))
        {
            Log.Write($"[VRChat] Skipped an image that is not on VRChat's servers: {(uri?.Host ?? "?")}");
            return null;
        }

        if (BackoffRemaining > TimeSpan.Zero) return null;

        try
        {
            if (!await PaceAsync("GET thumbnail image").ConfigureAwait(false)) return null;

            // Follow redirects, staying on VRChat's servers
            for (var hop = 0; hop <= MaxImageRedirects; hop++)
            {
                using var response = await _imageHttp.GetAsync(uri).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    if (response.Headers.Location is not { } location) return null;
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (uri.Scheme != Uri.UriSchemeHttps || !IsVRChatHost(uri.Host))
                    {
                        Log.Write($"[VRChat] Skipped an image redirected off VRChat's servers: {uri.Host}");
                        return null;
                    }

                    continue;
                }

                // Only 429 starts a back-off
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    Backoff(response, "Image download held up: HTTP 429");
                    return null;
                }

                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (IsImage(bytes)) return bytes;
                Log.Write("[VRChat] Skipped a download that is not an image");
                return null;
            }

            Log.Write("[VRChat] Skipped an image behind too many redirects");
            return null;
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Could not download the image: {ex.Message}");
            return null;
        }
    }

    /// <summary>Checks for PNG, JPEG, WebP or GIF by the first bytes.</summary>
    private static bool IsImage(ReadOnlySpan<byte> data) =>
        data.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G'])
        || data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])
        || (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
        || data.StartsWith("GIF8"u8);

    private static bool IsVRChatHost(string host) =>
        host is "vrchat.cloud" or "vrchat.com"
        || host.EndsWith(".vrchat.cloud", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".vrchat.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Handles a refused session: backs off the first time, requires sign-in the second time.</summary>
    private async Task HandleUnauthorizedAsync(bool restoring)
    {
        CurrentUser = null;

        if (++_unauthorized < UnauthorizedLimit)
        {
            Backoff(null, "VRChat refused the stored session");
            AuthStateChanged?.Invoke();
            if (!restoring) SessionInterrupted?.Invoke();
            return;
        }

        NeedsSignIn = true;
        Log.Write("[VRChat] The stored session was refused twice; waiting for the user");
        Health = await VRChatStatusPage.CheckAsync().ConfigureAwait(false);
        AuthStateChanged?.Invoke();
        SignInRequired?.Invoke();
    }

    private async Task<string> AuthUserWithBasicAsync()
    {
        lock (_sync) _resendAllowedAt = DateTimeOffset.UtcNow.AddSeconds(ResendIntervalSeconds);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/auth/user");

        // Username and password are percent-encoded before base64
        var credentials = $"{Uri.EscapeDataString(_username ?? "")}:{Uri.EscapeDataString(_password ?? "")}";
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));

        await PaceAsync("GET /auth/user (sign-in)", urgent: true).ConfigureAwait(false);
        using var response = await Client().SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Log.Write($"[VRChat] /auth/user: HTTP {(int)response.StatusCode}");

        if (ShouldBackOff(response.StatusCode)) HoldSignIn(response, $"Sign-in held up: HTTP {(int)response.StatusCode}");
        if (!response.IsSuccessStatusCode) throw new VRChatAuthException(ErrorMessage(response.StatusCode, body));
        return body;
    }

    /// <summary>Keeps asking until VRChat accepts a code or the user gives up.</summary>
    private async Task VerifyTwoFactorAsync(string type)
    {
        var prompt = TwoFactorPrompt ?? throw new VRChatAuthException(L.Get("Login_TwoFactor_Unavailable"));
        var path = type == "emailOtp" ? "/auth/twofactorauth/emailotp/verify" : "/auth/twofactorauth/totp/verify";
        string? error = null;

        while (true)
        {
            var code = await prompt(new TwoFactorRequest(type, error)).ConfigureAwait(false)
                       ?? throw new VRChatAuthException(L.Get("Login_TwoFactor_Cancelled"));

            code = code.Trim().Replace(" ", "");
            if (code.Length == 0)
            {
                error = L.Get("Login_TwoFactor_Empty");
                continue;
            }

            var payload = JsonSerializer.Serialize(new { code, rememberMe = true });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            await PaceAsync($"POST {path}", urgent: true).ConfigureAwait(false);
            using var response = await Client().PostAsync($"{BaseUrl}{path}", content).ConfigureAwait(false);
            Log.Write($"[VRChat] Two-factor verify: HTTP {(int)response.StatusCode}");

            if (response.IsSuccessStatusCode) return;

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var message = ErrorMessage(response.StatusCode, body);
            if (ShouldBackOff(response.StatusCode))
            {
                HoldSignIn(response, $"Two-factor verify refused: HTTP {(int)response.StatusCode}");
                throw new VRChatAuthException(message);
            }

            error = response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                ? L.Get("Login_TwoFactor_Wrong")
                : message;
        }
    }

    /// <summary>Sends requests one at a time, at least <see cref="MinRequestInterval"/> apart. Urgent requests go first; background ones return false during a back-off.</summary>
    private async Task<bool> PaceAsync(string what, bool urgent = false)
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_paceGate)
        {
            _paceQueue.Enqueue(turn, (urgent ? 0 : 1, _paceOrder++));
            if (!_pacing)
            {
                _pacing = true;
                _ = Task.Run(PumpPaceQueueAsync);
            }
        }

        await turn.Task.ConfigureAwait(false);
        if (!urgent && BackoffRemaining > TimeSpan.Zero) return false;
        Log.Write($"[VRChat] -> {what}");
        return true;
    }

    /// <summary>Releases one queued request per interval.</summary>
    private async Task PumpPaceQueueAsync()
    {
        while (true)
        {
            var wait = _lastRequestUtc + MinRequestInterval - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);

            TaskCompletionSource next;
            lock (_paceGate)
            {
                if (!_paceQueue.TryDequeue(out next!, out _))
                {
                    _pacing = false;
                    return;
                }
            }

            _lastRequestUtc = DateTime.UtcNow;
            next.SetResult();
        }
    }

    private void Backoff(HttpResponseMessage? response, string reason)
    {
        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            var asked = AskedFor(response);
            var wait = asked ?? TimeSpan.FromSeconds(Math.Min(BackoffFirstSeconds << _backoffStep, BackoffCeilingSeconds));
            wait += TimeSpan.FromSeconds(Random.Shared.NextDouble() * Math.Min(wait.TotalSeconds * JitterShare, JitterCeilingSeconds));

            // Requests failing together count as one failure
            if (_backoffUntil <= now && _backoffStep < BackoffSteps) _backoffStep++;

            var until = now + wait;
            if (until > _backoffUntil) _backoffUntil = until;
            if (asked != null && until > _retryAfterUntil) _retryAfterUntil = until;
            Log.Write($"[VRChat] {reason}; leaving it alone for {wait.TotalSeconds:F0}s" + (asked == null ? "" : " (Retry-After)"));
        }
    }

    /// <summary>Backs off and blocks sign-in until the back-off ends.</summary>
    private void HoldSignIn(HttpResponseMessage response, string reason)
    {
        Backoff(response, reason);
        lock (_sync) _signInAllowedAt = _backoffUntil;
    }

    private int SignInWaitSeconds
    {
        get { lock (_sync) return SecondsUntil(_signInAllowedAt); }
    }

    /// <summary>Resets the back-off step.</summary>
    private void Succeeded()
    {
        lock (_sync) _backoffStep = 0;
    }

    /// <summary>Clears the back-off, keeping Retry-After.</summary>
    private void ClearBackoff()
    {
        lock (_sync)
        {
            _backoffUntil = _retryAfterUntil;
            _backoffStep = 0;
        }
    }

    private void Recovered()
    {
        ClearBackoff();
        _unauthorized = 0;
        NeedsSignIn = false;
        Health = ServiceHealth.Operational;
    }

    private static bool ShouldBackOff(HttpStatusCode code) => code == HttpStatusCode.TooManyRequests || (int)code >= 500;

    private static TimeSpan? AskedFor(HttpResponseMessage? response)
    {
        var header = response?.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
        if (wait is not { } value || value <= TimeSpan.Zero) return null;
        var ceiling = TimeSpan.FromSeconds(RetryAfterCeilingSeconds);
        return value > ceiling ? ceiling : value;
    }

    private void SetCurrentUser(CurrentUserInfo? user)
    {
        CurrentUser = user;
        AuthStateChanged?.Invoke();
    }

    private HttpClient Client()
    {
        lock (_sync) return _http;
    }

    private bool IsStale(int generation)
    {
        if (_signingIn) return true;
        lock (_sync) return _generation != generation;
    }

    /// <returns>The generation of the new cookies.</returns>
    private int ResetHttp(IEnumerable<Cookie>? cookies)
    {
        var container = new CookieContainer();
        foreach (var cookie in cookies ?? [])
        {
            try { container.Add(cookie); }
            catch (Exception ex) { Log.Write($"[VRChat] Skipped a stored cookie: {ex.Message}"); }
        }

        var client = CreateClient(container);
        HttpClient previous;
        int generation;
        lock (_sync)
        {
            previous = _http;
            _cookies = container;
            _http = client;
            generation = ++_generation;
        }

        // Dispose the old client after a minute
        _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ => previous.Dispose(), TaskScheduler.Default);
        return generation;
    }

    private void PersistCookies()
    {
        try
        {
            CookieContainer container;
            lock (_sync) container = _cookies;
            SecretStore.Instance.SaveCookies(container.GetAllCookies());
        }
        catch (Exception ex)
        {
            Log.Write($"[VRChat] Could not store the session: {ex.Message}");
        }
    }

    internal static HttpClient CreateClient(CookieContainer cookies)
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxResponseBytes };
        Identify(client);
        return client;
    }

    private static CurrentUserInfo? ReadUser(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            // No ID: no account
            if (GetString(root, "id") is not { Length: > 0 }) return null;

            var home = GetString(root, "homeLocation")?.Split(':')[0];
            return new CurrentUserInfo(GetString(root, "displayName") ?? "", VRChatLocation.IsValidWorld(home) ? home : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadTwoFactorType(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("requiresTwoFactorAuth", out var methods)
                || methods.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            if (methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String
                                                  && string.Equals(m.GetString(), "emailOtp", StringComparison.OrdinalIgnoreCase)))
            {
                return "emailOtp";
            }

            return methods.GetArrayLength() > 0 ? "totp" : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Error message from the response. "Invalid Username/Email or Password" is translated.</summary>
    private static string ErrorMessage(HttpStatusCode status, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && GetString(error, "message")?.Trim().Trim('"') is { Length: > 0 } text)
            {
                return text.Equals("Invalid Username/Email or Password", StringComparison.Ordinal)
                    ? L.Get("Error_Credentials")
                    : text;
            }
        }
        catch (JsonException)
        {
        }

        if (status == HttpStatusCode.Unauthorized) return L.Get("Error_Credentials");
        return ShouldBackOff(status)
            ? L.Get("Error_NoResponse")
            : $"HTTP {(int)status}";
    }
}
