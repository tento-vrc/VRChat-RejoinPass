using System.Diagnostics;
using System.Net;

namespace RejoinPass.Services;

/// <summary>Called by Velopack before uninstalling. Removes everything the app created.</summary>
public static class Uninstaller
{
    public static void Run()
    {
        Step("startup registration", () => StartupService.SetEnabled(false));
        Step("VRChat session", RevokeVRChatSession);
        Step("data folder", () =>
        {
            if (Directory.Exists(AppPaths.DataDir)) Directory.Delete(AppPaths.DataDir, recursive: true);
        });
        Step("unpacked files", ScheduleExtractionCleanup);
    }

    private static void Step(string name, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Uninstall] Could not remove the {name}: {ex.Message}");
        }
    }

    /// <summary>Deletes the folder unpacked into %TEMP% after this process exits.</summary>
    private static void ScheduleExtractionCleanup()
    {
        if (AppPaths.ExtractionRoot is not { } root) return;

        // Full path to cmd.exe
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        // The folder is passed through a variable; retried once
        const string Remove = "ping -n 6 127.0.0.1 >nul & rd /s /q \"%REJOINPASS_DIR%\"";

        // /d: skip AutoRun. Runs in System32 so the install folder is not held open.
        var start = new ProcessStartInfo(cmd, $"/d /c {Remove} & if exist \"%REJOINPASS_DIR%\" ({Remove})")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory,
        };
        start.Environment["REJOINPASS_DIR"] = root;
        Process.Start(start)?.Dispose();
    }

    /// <summary>Signs out on VRChat.</summary>
    private static void RevokeVRChatSession()
    {
        var cookies = SecretStore.Instance.LoadCookies();
        if (cookies.Count == 0) return;

        var container = new CookieContainer();
        foreach (var cookie in cookies) container.Add(cookie);

        using var http = VRChatApiClient.CreateClient(container);
        http.Timeout = TimeSpan.FromSeconds(5);
        using var response = http.PutAsync($"{VRChatApiClient.BaseUrl}/logout", null).GetAwaiter().GetResult();
    }
}
