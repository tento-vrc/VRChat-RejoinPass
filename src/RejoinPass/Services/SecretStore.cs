using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RejoinPass.Services;

/// <summary>VRChat session cookies and username, encrypted with DPAPI. The password is not stored.</summary>
public sealed class SecretStore
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Extra entropy for DPAPI.</summary>
    private static readonly byte[] Entropy = "RejoinPass/account.bin"u8.ToArray();

    private readonly object _sync = new();
    private Payload? _payload;

    private SecretStore()
    {
    }

    public static SecretStore Instance { get; } = new();

    /// <summary>Whether a usable auth cookie is stored.</summary>
    public bool HasSession
    {
        get
        {
            lock (_sync)
            {
                return Read().Cookies.Any(c =>
                    string.Equals(c.Name, "auth", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(c.Value)
                    && !IsExpired(c.Expires));
            }
        }
    }

    public string? Username
    {
        get
        {
            lock (_sync) return Read().Username;
        }
    }

    public void SaveUsername(string username)
    {
        lock (_sync)
        {
            var payload = Read();
            payload.Username = string.IsNullOrWhiteSpace(username) ? null : username;
            Write(payload);
        }
    }

    public void SaveCookies(IEnumerable<Cookie> cookies)
    {
        var stored = cookies
            .Where(c => !string.IsNullOrEmpty(c.Name) && !string.IsNullOrEmpty(c.Domain))
            .Select(c => new StoredCookie
            {
                Name = c.Name,
                Value = c.Value,
                Domain = c.Domain,
                Path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path,
                Expires = c.Expires == DateTime.MinValue ? null : c.Expires,
                Secure = c.Secure,
                HttpOnly = c.HttpOnly,
            })
            .ToList();

        lock (_sync)
        {
            var payload = Read();
            payload.Cookies = stored;
            Write(payload);
        }
    }

    public List<Cookie> LoadCookies()
    {
        List<StoredCookie> stored;
        lock (_sync) stored = Read().Cookies;

        var result = new List<Cookie>(stored.Count);
        foreach (var item in stored)
        {
            if (string.IsNullOrEmpty(item.Name) || string.IsNullOrEmpty(item.Domain) || IsExpired(item.Expires)) continue;

            var cookie = new Cookie(item.Name, item.Value, string.IsNullOrEmpty(item.Path) ? "/" : item.Path, item.Domain)
            {
                Secure = item.Secure,
                HttpOnly = item.HttpOnly,
            };
            if (item.Expires.HasValue) cookie.Expires = item.Expires.Value;
            result.Add(cookie);
        }

        return result;
    }

    public void Clear()
    {
        lock (_sync)
        {
            _payload = new Payload();
            Delete();
        }
    }

    private static bool IsExpired(DateTime? expires) => expires.HasValue && expires.Value <= DateTime.Now;

    private Payload Read()
    {
        if (_payload != null) return _payload;

        _payload = new Payload();
        if (!File.Exists(AppPaths.AuthFile)) return _payload;

        try
        {
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(AppPaths.AuthFile), Entropy, DataProtectionScope.CurrentUser);
            var loaded = JsonSerializer.Deserialize<Payload>(Encoding.UTF8.GetString(raw), Options);
            if (loaded != null) _payload = loaded;
        }
        catch (Exception ex)
        {
            Log.Write($"[Secret] Could not read the sign-in data: {ex.Message}");
        }

        return _payload;
    }

    private void Write(Payload payload)
    {
        _payload = payload;
        if (payload.Username == null && payload.Cookies.Count == 0)
        {
            Delete();
            return;
        }

        try
        {
            var raw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, Options));
            var encrypted = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
            // Flush to disk before replacing the old file
            JsonFile.WriteAtomic(AppPaths.AuthFile, stream => stream.Write(encrypted));
        }
        catch (Exception ex)
        {
            Log.Write($"[Secret] Could not save the sign-in data: {ex.Message}");
        }
    }

    private static void Delete()
    {
        try
        {
            File.Delete(AppPaths.AuthFile);
        }
        catch (Exception ex)
        {
            Log.Write($"[Secret] Could not delete the sign-in data: {ex.Message}");
        }
    }

    private sealed class Payload
    {
        public string? Username { get; set; }
        public List<StoredCookie> Cookies { get; set; } = [];
    }

    private sealed class StoredCookie
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public string Domain { get; set; } = "";
        public string Path { get; set; } = "/";
        public DateTime? Expires { get; set; }
        public bool Secure { get; set; }
        public bool HttpOnly { get; set; }
    }
}
