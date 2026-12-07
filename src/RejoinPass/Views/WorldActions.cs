using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using RejoinPass.Localization;
using RejoinPass.Models;
using RejoinPass.Services;

namespace RejoinPass.Views;

/// <summary>Actions shared by the flyout, the main window and the overlay.</summary>
public static class WorldActions
{
    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Write($"[App] Could not open the URL: {ex.Message}");
        }
    }

    public static void OpenVRChatWeb() => OpenUrl("https://vrchat.com/home");

    /// <summary>Opens the instance page on the VRChat website.</summary>
    public static void OpenInstancePage(WorldVisit visit) =>
        OpenUrl($"https://vrchat.com/home/launch?worldId={Uri.EscapeDataString(visit.WorldId)}&instanceId={Uri.EscapeDataString(visit.InstanceId)}");

    /// <summary>Excludes the world and removes it from the history.</summary>
    public static void Exclude(WorldVisit visit) => AppCore.ExcludeWorld(visit.WorldId, visit.WorldName);

    /// <summary>Removes only this instance from the history.</summary>
    public static void Remove(WorldVisit visit) => AppCore.History.RemoveVisit(visit.Location);

    /// <summary>Sign-in button of a list.</summary>
    public static void SignIn() => App.Current.ShowMainWindow(AppPage.History);

    /// <summary>Invite status text (title, message).</summary>
    public static (string Title, string Message) InviteStatus(InviteState state, WorldVisit visit, string? error = null) => state switch
    {
        InviteState.Sending => (L.Get("Invite_Sending"), visit.DisplayName),
        InviteState.Sent => (L.Get("Invite_Sent"), L.Format("Invite_SentDetail", visit.DisplayName)),
        _ => (L.Get("Invite_Failed"), error ?? ""),
    };

    /// <summary>Sends yourself an invite and shows the result in the InfoBar.</summary>
    public static async Task InviteAsync(WorldVisit visit, InfoBar infoBar)
    {
        ShowStatus(infoBar, InfoBarSeverity.Informational, InviteStatus(InviteState.Sending, visit), closable: false);

        var result = await AppCore.InviteAsync(visit);
        if (result.Succeeded)
        {
            ShowStatus(infoBar, InfoBarSeverity.Success, InviteStatus(InviteState.Sent, visit), closable: true);
            _ = CloseLaterAsync(infoBar);
        }
        else
        {
            ShowStatus(infoBar, InfoBarSeverity.Error, InviteStatus(InviteState.Failed, visit, result.Error), closable: true);
        }
    }

    private static async Task CloseLaterAsync(InfoBar infoBar)
    {
        var token = infoBar.Tag = new object();
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (ReferenceEquals(infoBar.Tag, token)) infoBar.IsOpen = false;
    }

    private static void ShowStatus(InfoBar infoBar, InfoBarSeverity severity, (string Title, string Message) text, bool closable)
    {
        var (title, message) = text;
        infoBar.Tag = null;
        infoBar.Severity = severity;
        infoBar.Title = title;
        infoBar.Message = message;
        infoBar.IsClosable = closable;
        infoBar.IsOpen = true;
    }
}
