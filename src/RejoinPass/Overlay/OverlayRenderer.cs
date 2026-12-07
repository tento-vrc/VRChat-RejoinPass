using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;
using RejoinPass.Localization;
using RejoinPass.Models;
using RejoinPass.Services;

namespace RejoinPass.Overlay;

public enum OverlayHitKind
{
    None,

    /// <summary>The whole row. Pressing it sends an invite.</summary>
    World,

    /// <summary>The row's "…" button.</summary>
    More,

    MenuOpenPage,
    MenuExclude,
    MenuRemove,

    /// <summary>Outside the menu (closes the menu).</summary>
    MenuDismiss,

    SignIn,
    Settings,
    OpenWeb,
}

public readonly record struct OverlayHit(OverlayHitKind Kind, int Index = -1);

public sealed record OverlayViewState(
    IReadOnlyList<WorldVisit> Worlds,
    IReadOnlyDictionary<string, string> UserCounts,
    bool IsSignedIn,
    OverlayHit Hover,
    OverlayHit Pressed,
    int MenuIndex,
    float ScrollOffset,
    string? StatusTitle,
    string? StatusMessage,
    bool StatusIsError,
    OverlayHit Flash,
    string? InviteLocation,
    Views.InviteState InviteState);

/// <summary>Draws the SteamVR dashboard screen with Win2D. The height follows the content.</summary>
public sealed class OverlayRenderer : IDisposable
{
    // Logical size (DIP), drawn at twice the resolution
    public const float Width = 800;

    /// <summary>How far the list can be pulled past either end.</summary>
    public const float MaxOverscroll = 120;

    private const float Dpi = 192;
    private const float Scale = Dpi / 96;
    public static int PixelWidth => (int)(Width * Scale);

    private const float MaxHeight = 760;
    private const float Padding = 24;
    private const float HeaderHeight = 76;
    private const float BottomPadding = 20;
    private const float IconButtonWidth = 56;
    private const float IconButtonHeight = 44;
    private const float BannerHeight = 56;
    private const float RowHeight = 100;
    private const float RowSpacing = 8;
    private const float EmptyHeight = 120;
    private const float ThumbWidth = 112;
    private const float ThumbHeight = 84;
    private const float MoreSize = 48;
    private const float MenuWidth = 300;
    private const float MenuItemHeight = 48;

    private static readonly (OverlayHitKind Kind, string Glyph, string TextKey)[] MenuItems =
    [
        (OverlayHitKind.MenuOpenPage, "", "World_OpenInstancePage"),
        (OverlayHitKind.MenuExclude, "", "World_Exclude"),
        (OverlayHitKind.MenuRemove, "", "World_RemoveFromHistory"),
    ];

    // WinUI dark theme colours
    private static readonly Color Background = Color.FromArgb(255, 32, 32, 32);
    private static readonly Color CardBackground = Color.FromArgb(255, 43, 43, 43);
    private static readonly Color CardHover = Color.FromArgb(255, 50, 50, 50);
    private static readonly Color CardPressed = Color.FromArgb(255, 39, 39, 39);
    private static readonly Color Stroke = Color.FromArgb(255, 58, 58, 58);
    private static readonly Color MenuBackground = Color.FromArgb(255, 44, 44, 44);
    private static readonly Color SubtleHover = Color.FromArgb(255, 60, 60, 60);
    private static readonly Color TextPrimary = Color.FromArgb(255, 255, 255, 255);
    private static readonly Color TextSecondary = Color.FromArgb(200, 255, 255, 255);
    private static readonly Color TextTertiary = Color.FromArgb(140, 255, 255, 255);
    private static readonly Color SuccessColor = Color.FromArgb(255, 108, 203, 95);
    private static readonly Color ErrorColor = Color.FromArgb(255, 255, 153, 164);
    private static readonly Color ButtonBackground = Color.FromArgb(255, 45, 45, 45);
    private static readonly Color ButtonHover = Color.FromArgb(255, 55, 55, 55);
    private static readonly Color Scrim = Color.FromArgb(90, 0, 0, 0);

    // Colours of the row whose invite was pressed
    private static readonly Color RowSending = Color.FromArgb(255, 36, 50, 62);
    private static readonly Color RowSent = Color.FromArgb(255, 57, 61, 27);
    private static readonly Color RowFailed = Color.FromArgb(255, 68, 39, 38);

    private readonly CanvasDevice _device = new();

    /// <summary>The D3D device used for drawing.</summary>
    public CanvasDevice Device => _device;
    private readonly Dictionary<string, CanvasBitmap?> _thumbnails = new();
    private readonly List<(Rect Rect, OverlayHit Hit)> _hitAreas = [];

    // Render target
    private CanvasRenderTarget? _target;

    public float Height { get; private set; }

    public int PixelHeight => (int)(Height * Scale);

    public float MaxScroll { get; private set; }

    /// <summary>The list's area from the top.</summary>
    public float ListTop { get; private set; }

    public float ListBottom { get; private set; }

    /// <summary>The scroll as drawn, limited to <see cref="MaxOverscroll"/> past either end.</summary>
    private float ClampScroll(float scroll) => Math.Clamp(scroll, -MaxOverscroll, MaxScroll + MaxOverscroll);

    /// <summary>Returns the drawn render target (BGRA, premultiplied alpha).</summary>
    public CanvasRenderTarget Render(OverlayViewState state)
    {
        Height = Measure(state);
        var target = _target;
        if (target == null || Math.Abs(target.Size.Height - Height) > 0.5)
        {
            target?.Dispose();
            target = _target = new CanvasRenderTarget(_device, Width, Height, Dpi);
        }

        _hitAreas.Clear();
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Background);
            DrawHeader(ds, state);
            var listTop = DrawBanner(ds, state, HeaderHeight);
            ListTop = listTop;
            ListBottom = Height - BottomPadding;
            DrawList(ds, state, listTop, ListBottom);
            DrawMenu(ds, state, listTop);
        }

        return target;
    }

    /// <summary>Returns the drawing as RGBA bytes.</summary>
    public static byte[] ToRgba(CanvasRenderTarget target)
    {
        var pixels = target.GetPixelBytes();
        for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        return pixels;
    }

    public OverlayHit HitTest(float x, float y)
    {
        foreach (var (rect, hit) in _hitAreas)
        {
            if (rect.Contains(new Point(x, y))) return hit;
        }

        return default;
    }

    /// <summary>Height that fits the content, up to the limit.</summary>
    private static float Measure(OverlayViewState state)
    {
        var height = HeaderHeight;
        if (!state.IsSignedIn) height += BannerHeight + RowSpacing;
        height += state.Worlds.Count == 0 ? EmptyHeight : state.Worlds.Count * (RowHeight + RowSpacing) - RowSpacing;
        height += BottomPadding;
        return Math.Min(height, MaxHeight);
    }

    /// <summary>Top bar: app name, status, and the VRChat Web and settings buttons.</summary>
    private void DrawHeader(CanvasDrawingSession ds, OverlayViewState state)
    {
        var icon = LoadBitmap(AppPaths.AppIconPng);
        if (icon != null) ds.DrawImage(icon, new Rect(Padding, (HeaderHeight - 28) / 2, 28, 28));

        using var title = TextFormat(20, bold: true);
        ds.DrawText(L.Get("World_RecentTitle"), new Rect(Padding + 40, 0, 200, HeaderHeight), TextPrimary, title);

        var y = (HeaderHeight - IconButtonHeight) / 2;
        var settingsRect = new Rect(Width - Padding - IconButtonWidth, y, IconButtonWidth, IconButtonHeight);
        var webRect = new Rect(settingsRect.X - 8 - IconButtonWidth, y, IconButtonWidth, IconButtonHeight);
        DrawIconButton(ds, state, webRect, OverlayHitKind.OpenWeb, "");
        DrawIconButton(ds, state, settingsRect, OverlayHitKind.Settings, "");

        // Status area
        var area = new Rect(Padding + 220, 8, webRect.X - 16 - (Padding + 220), HeaderHeight - 16);
        string? line1 = null, line2 = null;
        var color = TextSecondary;
        Color? dot = null;
        if (state.StatusTitle != null)
        {
            line1 = state.StatusTitle;
            line2 = string.IsNullOrEmpty(state.StatusMessage) ? null : state.StatusMessage;
            dot = state.StatusIsError ? ErrorColor : SuccessColor;
            color = TextPrimary;
        }
        else if (state.MenuIndex < 0)
        {
            // Describe the hovered button
            line1 = state.Hover.Kind switch
            {
                OverlayHitKind.OpenWeb => L.Get("Overlay_OpenWebHint"),
                OverlayHitKind.Settings => L.Get("Overlay_OpenSettingsHint"),
                _ => null,
            };
        }

        if (line1 == null) return;

        using var format1 = TextFormat(14, bold: state.StatusTitle != null);
        format1.HorizontalAlignment = CanvasHorizontalAlignment.Right;
        using var format2 = TextFormat(12);
        format2.HorizontalAlignment = CanvasHorizontalAlignment.Right;
        var textRight = (float)area.Right;
        if (line2 == null)
        {
            ds.DrawText(line1, area, color, format1);
        }
        else
        {
            ds.DrawText(line1, new Rect(area.X, area.Y + 2, area.Width, area.Height / 2), color, format1);
            ds.DrawText(line2, new Rect(area.X, area.Y + area.Height / 2, area.Width, area.Height / 2 - 2), TextSecondary, format2);
        }

        if (dot is { } dotColor)
        {
            using var layout = new CanvasTextLayout(ds, line1, format1, (float)area.Width, (float)area.Height / 2);
            var textLeft = textRight - (float)Math.Min(layout.LayoutBounds.Width, area.Width);
            var dotY = line2 == null ? (float)(area.Y + area.Height / 2) : (float)(area.Y + 2 + area.Height / 4);
            ds.FillCircle(new Vector2(textLeft - 12, dotY), 5, dotColor);
        }
    }

    /// <summary>An icon-only button. Shows a green check after something opens.</summary>
    private void DrawIconButton(CanvasDrawingSession ds, OverlayViewState state, Rect rect, OverlayHitKind kind, string glyph)
    {
        var opened = state.Flash.Kind == kind;
        var hovered = !opened && state.MenuIndex < 0 && state.Hover.Kind == kind;
        var pressed = hovered && state.Pressed.Kind == kind;
        // Background only while hovered
        if (pressed) ds.FillRoundedRectangle(rect, 6, 6, CardPressed);
        else if (hovered) ds.FillRoundedRectangle(rect, 6, 6, SubtleHover);
        using var format = IconFormat(opened ? 20 : 18);
        ds.DrawText(opened ? "" : glyph, rect, opened ? SuccessColor : TextPrimary, format);
        AddHit(state, rect, new OverlayHit(kind));
    }

    /// <summary>Prompt shown when not signed in. Returns where the list starts.</summary>
    private float DrawBanner(CanvasDrawingSession ds, OverlayViewState state, float y)
    {
        if (state.IsSignedIn) return y;

        var bannerRect = new Rect(Padding, y, Width - Padding * 2, BannerHeight);
        ds.FillRoundedRectangle(bannerRect, 8, 8, CardPressed);
        ds.DrawRoundedRectangle(bannerRect, 8, 8, Stroke, 1);
        using var info = TextFormat(14);
        ds.DrawText(L.Get("Overlay_SignInBanner"),
            new Rect(Padding + 16, y, Width - Padding * 2 - 180, BannerHeight), TextSecondary, info);
        var buttonRect = new Rect(Width - Padding - 140, y + 10, 124, 36);
        DrawButton(ds, buttonRect, L.Get("Common_SignIn"), state.Hover.Kind == OverlayHitKind.SignIn && state.MenuIndex < 0);
        AddHit(state, buttonRect, new OverlayHit(OverlayHitKind.SignIn));
        return y + BannerHeight + RowSpacing;
    }

    private void DrawList(CanvasDrawingSession ds, OverlayViewState state, float listTop, float listBottom)
    {
        if (state.Worlds.Count == 0)
        {
            using var empty = TextFormat(18, bold: true);
            empty.HorizontalAlignment = CanvasHorizontalAlignment.Center;
            using var emptySub = TextFormat(14);
            emptySub.HorizontalAlignment = CanvasHorizontalAlignment.Center;
            var mid = listTop + (listBottom - listTop) / 2;
            ds.DrawText(L.Get("World_Empty_Title"), new Rect(0, mid - 34, Width, 32), TextPrimary, empty);
            ds.DrawText(L.Get("World_Empty_Body"), new Rect(0, mid + 2, Width, 28), TextSecondary, emptySub);
            MaxScroll = 0;
            return;
        }

        var contentHeight = state.Worlds.Count * (RowHeight + RowSpacing) - RowSpacing;
        MaxScroll = Math.Max(0, contentHeight - (listBottom - listTop));
        var scroll = ClampScroll(state.ScrollOffset);

        using var clip = ds.CreateLayer(1f, new Rect(0, listTop, Width, listBottom - listTop));
        using var nameFormat = TextFormat(18, bold: true);
        using var subFormat = TextFormat(14);
        using var iconFormat = IconFormat(14);

        for (var i = 0; i < state.Worlds.Count; i++)
        {
            var rowY = listTop + i * (RowHeight + RowSpacing) - scroll;
            if (rowY + RowHeight < listTop || rowY > listBottom) continue;

            var world = state.Worlds[i];
            var rowRect = new Rect(Padding, rowY, Width - Padding * 2, RowHeight);
            var menuOpen = state.MenuIndex >= 0;
            var rowHovered = !menuOpen && state.Hover.Kind == OverlayHitKind.World && state.Hover.Index == i;
            var rowPressed = !menuOpen && state.Pressed.Kind == OverlayHitKind.World && state.Pressed.Index == i;

            var rowColor = state.InviteLocation == world.Location
                ? state.InviteState switch
                {
                    Views.InviteState.Sending => RowSending,
                    Views.InviteState.Sent => RowSent,
                    Views.InviteState.Failed => RowFailed,
                    _ => (Color?)null,
                }
                : null;
            ds.FillRoundedRectangle(rowRect, 8, 8, rowColor ?? (rowPressed ? CardPressed : rowHovered ? CardHover : CardBackground));
            ds.DrawRoundedRectangle(rowRect, 8, 8, Stroke, 1);

            // Thumbnail
            var thumbRect = new Rect(rowRect.X + 8, rowY + (RowHeight - ThumbHeight) / 2, ThumbWidth, ThumbHeight);
            var thumb = world.ThumbnailPath != null ? LoadBitmap(world.ThumbnailPath) : null;
            using (var geometry = CanvasGeometry.CreateRoundedRectangle(_device, thumbRect, 6, 6))
            using (ds.CreateLayer(1f, geometry))
            {
                ds.FillRectangle(thumbRect, Stroke);
                if (thumb != null) ds.DrawImage(thumb, thumbRect, UniformToFill(thumb.Size, thumbRect));
            }

            // Text (name / instance type and user count / last visit)
            var textX = (float)thumbRect.Right + 16;
            var textWidth = (float)rowRect.Right - textX - MoreSize - 24;
            ds.DrawText(world.DisplayName, new Rect(textX, rowY + 14, textWidth, 28), TextPrimary, nameFormat);

            var instanceText = DisplayFormat.DescribeInstance(world.InstanceId);
            ds.DrawText(instanceText, new Rect(textX, rowY + 44, textWidth, 22), TextSecondary, subFormat);
            if (state.UserCounts.TryGetValue(world.Location, out var count))
            {
                using var layout = new CanvasTextLayout(ds, instanceText, subFormat, textWidth, 22);
                var countX = textX + (float)layout.LayoutBounds.Width + 14;
                ds.DrawText("", new Rect(countX, rowY + 44, 20, 22), TextSecondary, iconFormat);
                ds.DrawText(count, new Rect(countX + 20, rowY + 44, 120, 22), TextSecondary, subFormat);
            }

            ds.DrawText(L.Format("World_LastVisited", DisplayFormat.FormatVisitTime(world.LeftAt)), new Rect(textX, rowY + 66, textWidth, 22), TextTertiary, subFormat);

            // "…" button
            var moreRect = MoreRect(rowRect);
            var moreActive = state.MenuIndex == i || (!menuOpen && state.Hover.Kind == OverlayHitKind.More && state.Hover.Index == i);
            // Green check after the instance page opens
            var moreOpened = state.Flash.Kind == OverlayHitKind.MenuOpenPage && state.Flash.Index == i;
            if (!moreOpened && moreActive) ds.FillRoundedRectangle(moreRect, 6, 6, SubtleHover);
            using (var moreFormat = IconFormat(moreOpened ? 20 : 18))
            {
                ds.DrawText(moreOpened ? "" : "", moreRect, moreOpened ? SuccessColor : TextPrimary, moreFormat);
            }

            var visibleTop = Math.Max(rowRect.Y, listTop);
            var visibleHeight = Math.Min(rowRect.Bottom, listBottom) - visibleTop;
            if (visibleHeight <= 0) continue;

            // Only the visible part reacts
            var visibleMore = moreRect;
            visibleMore.Intersect(new Rect(0, listTop, Width, listBottom - listTop));
            if (!visibleMore.IsEmpty && visibleMore.Height > 0) AddHit(state, visibleMore, new OverlayHit(OverlayHitKind.More, i));
            AddHit(state, new Rect(rowRect.X, visibleTop, rowRect.Width, visibleHeight), new OverlayHit(OverlayHitKind.World, i));
        }
    }

    private static Rect MoreRect(Rect rowRect) =>
        new(rowRect.Right - MoreSize - 12, rowRect.Y + (RowHeight - MoreSize) / 2, MoreSize, MoreSize);

    /// <summary>The menu opened from "…", shown to the left of the button.</summary>
    private void DrawMenu(CanvasDrawingSession ds, OverlayViewState state, float listTop)
    {
        if (state.MenuIndex < 0 || state.MenuIndex >= state.Worlds.Count) return;

        var rowY = listTop + state.MenuIndex * (RowHeight + RowSpacing) - ClampScroll(state.ScrollOffset);
        var more = MoreRect(new Rect(Padding, rowY, Width - Padding * 2, RowHeight));
        var menuHeight = MenuItems.Length * MenuItemHeight + 8;
        var menuY = Math.Clamp((float)more.Y - 20, 8, Height - menuHeight - 8);
        var menuRect = new Rect(more.X - 8 - MenuWidth, menuY, MenuWidth, menuHeight);

        ds.FillRectangle(new Rect(0, 0, Width, Height), Scrim);
        ds.FillRoundedRectangle(menuRect, 8, 8, MenuBackground);
        ds.DrawRoundedRectangle(menuRect, 8, 8, Stroke, 1);

        using var textFormat = TextFormat(15);
        using var iconFormat = IconFormat(16);
        for (var i = 0; i < MenuItems.Length; i++)
        {
            var (kind, glyph, textKey) = MenuItems[i];
            var text = L.Get(textKey);
            var itemRect = new Rect(menuRect.X + 4, menuRect.Y + 4 + i * MenuItemHeight, MenuWidth - 8, MenuItemHeight);
            if (state.Hover.Kind == kind) ds.FillRoundedRectangle(itemRect, 4, 4, SubtleHover);
            ds.DrawText(glyph, new Rect(itemRect.X + 12, itemRect.Y, 24, MenuItemHeight), TextPrimary, iconFormat);
            ds.DrawText(text, new Rect(itemRect.X + 48, itemRect.Y, itemRect.Width - 56, MenuItemHeight), TextPrimary, textFormat);
            _hitAreas.Insert(i, (itemRect, new OverlayHit(kind, state.MenuIndex)));
        }

        // Pressing outside closes the menu
        _hitAreas.Insert(MenuItems.Length, (new Rect(0, 0, Width, Height), new OverlayHit(OverlayHitKind.MenuDismiss)));
    }

    /// <summary>Only the menu reacts while it is open.</summary>
    private void AddHit(OverlayViewState state, Rect rect, OverlayHit hit)
    {
        if (state.MenuIndex < 0) _hitAreas.Add((rect, hit));
    }

    private static void DrawButton(CanvasDrawingSession ds, Rect rect, string text, bool hovered)
    {
        ds.FillRoundedRectangle(rect, 6, 6, hovered ? ButtonHover : ButtonBackground);
        ds.DrawRoundedRectangle(rect, 6, 6, Stroke, 1);
        using var format = TextFormat(15);
        format.HorizontalAlignment = CanvasHorizontalAlignment.Center;
        ds.DrawText(text, rect, TextPrimary, format);
    }

    private static CanvasTextFormat TextFormat(float size, bool bold = false) => new()
    {
        FontFamily = "Segoe UI Variable Text",
        FontSize = size,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        VerticalAlignment = CanvasVerticalAlignment.Center,
        WordWrapping = CanvasWordWrapping.NoWrap,
        TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
        TrimmingSign = CanvasTrimmingSign.Ellipsis,
    };

    private static CanvasTextFormat IconFormat(float size) => new()
    {
        FontFamily = "Segoe Fluent Icons",
        FontSize = size,
        HorizontalAlignment = CanvasHorizontalAlignment.Center,
        VerticalAlignment = CanvasVerticalAlignment.Center,
        WordWrapping = CanvasWordWrapping.NoWrap,
    };

    private static Rect UniformToFill(Size source, Rect destination)
    {
        var scale = Math.Max(destination.Width / source.Width, destination.Height / source.Height);
        var w = destination.Width / scale;
        var h = destination.Height / scale;
        return new Rect((source.Width - w) / 2, (source.Height - h) / 2, w, h);
    }

    private CanvasBitmap? LoadBitmap(string path)
    {
        var key = path + "|" + (File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0);
        if (_thumbnails.TryGetValue(key, out var cached)) return cached;

        CanvasBitmap? bitmap = null;
        try
        {
            if (File.Exists(path)) bitmap = CanvasBitmap.LoadAsync(_device, path, 96).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Write($"[Overlay] Could not load the image ({path}): {ex.Message}");
        }

        if (_thumbnails.Count > 64)
        {
            foreach (var b in _thumbnails.Values) b?.Dispose();
            _thumbnails.Clear();
        }

        _thumbnails[key] = bitmap;
        return bitmap;
    }

    public void Dispose()
    {
        foreach (var b in _thumbnails.Values) b?.Dispose();
        _thumbnails.Clear();
        _target?.Dispose();
        _device.Dispose();
    }
}
