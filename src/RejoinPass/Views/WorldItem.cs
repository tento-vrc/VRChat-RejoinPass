using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using RejoinPass.Models;
using RejoinPass.Services;

namespace RejoinPass.Views;

/// <summary>State of an invite.</summary>
public enum InviteState
{
    None,
    Sending,
    Sent,
    Failed,
}

/// <summary>One row of the world list (shared by the flyout and the main window).</summary>
public sealed class WorldItem : INotifyPropertyChanged
{
    private InviteState _inviteState;

    public WorldItem(WorldVisit visit, int decodeWidth, InviteState inviteState = InviteState.None)
    {
        _inviteState = inviteState;
        Visit = visit;
        Name = visit.DisplayName;
        InstanceText = DisplayFormat.DescribeInstance(visit.InstanceId);
        VisitTimeText = DisplayFormat.FormatVisitTime(visit.LeftAt);
        VisitTimeDetail = FormatVisitTimeDetail(visit);
        UserCountText = AppCore.Instances.Get(visit.Location)?.Text ?? "";

        if (!string.IsNullOrEmpty(visit.ThumbnailPath) && File.Exists(visit.ThumbnailPath))
        {
            Thumbnail = new BitmapImage
            {
                DecodePixelWidth = decodeWidth,
                CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                UriSource = new Uri(visit.ThumbnailPath),
            };
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public WorldItem Self => this;

    public WorldVisit Visit { get; }

    public string Name { get; }

    public string InstanceText { get; }

    /// <summary>Shown only in the flyout.</summary>
    public string VisitTimeText { get; }

    public string VisitTimeDetail { get; private set; }

    /// <summary>Updates the relative time ("5 minutes ago").</summary>
    public void RefreshVisitTime()
    {
        var detail = FormatVisitTimeDetail(Visit);
        if (detail == VisitTimeDetail) return;
        VisitTimeDetail = detail;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(VisitTimeDetail)));
    }

    private static string FormatVisitTimeDetail(WorldVisit visit) =>
        Localization.L.Format("World_LastVisitedDetail", DisplayFormat.FormatVisitTime(visit.LeftAt), DisplayFormat.FormatRelative(visit.LeftAt));

    /// <summary>Users in the instance ("3/10"). Empty until it has been read.</summary>
    public string UserCountText { get; private set; }

    public Visibility UserCountVisibility => UserCountText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Whether the rows already show these worlds.</summary>
    public static bool ShowSame(IEnumerable<WorldItem>? rows, IReadOnlyList<WorldVisit> worlds)
    {
        if (rows == null) return false;
        var list = rows as IReadOnlyList<WorldItem> ?? rows.ToList();
        if (list.Count != worlds.Count) return false;
        for (var i = 0; i < list.Count; i++)
        {
            var shown = list[i].Visit;
            var world = worlds[i];
            if (shown.Location != world.Location || shown.WorldName != world.WorldName
                || shown.ThumbnailPath != world.ThumbnailPath || shown.LeftAt != world.LeftAt)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Updates the user count without rebuilding the row.</summary>
    public void RefreshUserCount()
    {
        var text = AppCore.Instances.Get(Visit.Location)?.Text ?? "";
        if (text == UserCountText) return;
        UserCountText = text;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UserCountText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UserCountVisibility)));
    }

    public ImageSource? Thumbnail { get; }

    public Visibility PlaceholderVisibility => Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Invite state of the row (blue while sending, green on success, red on failure).</summary>
    public InviteState InviteState
    {
        get => _inviteState;
        set
        {
            if (_inviteState == value) return;
            _inviteState = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBackground)));
        }
    }

    public Brush? RowBackground => _inviteState switch
    {
        InviteState.Sending => SendingBrush(),
        InviteState.Sent => Theme("SystemFillColorSuccessBackgroundBrush"),
        InviteState.Failed => Theme("SystemFillColorCriticalBackgroundBrush"),
        _ => Theme("SubtleFillColorTransparentBrush"),
    };

    /// <summary>Background while sending.</summary>
    private static Brush SendingBrush()
    {
        var accent = Application.Current.Resources.TryGetValue("SystemAccentColor", out var value) && value is Windows.UI.Color color
            ? color
            : Windows.UI.Color.FromArgb(255, 0, 120, 212);
        return new SolidColorBrush(Windows.UI.Color.FromArgb(56, accent.R, accent.G, accent.B));
    }

    internal static Brush? Theme(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;
}
