using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.Services;
using Gheychi.App.Theming;
using Gheychi.Core.Services;

namespace Gheychi.App.Ui;

/// <summary>The wallpaper sheet shared by the chat profile (a thread) and Appearance settings (thread 0).</summary>
public static class WallpaperPicker
{
    private const int Columns = 4;

    public static string Describe(ChatWallpaper wallpaper, bool global)
    {
        var loc = LocalizationManager.Instance;
        return wallpaper.Kind switch
        {
            WallpaperKind.Preset => WallpaperPresets.All.FirstOrDefault(p => p.Id == wallpaper.Id).NameKey is { } key ? loc[key] : loc["Wallpaper_None"],
            WallpaperKind.File => loc["Wallpaper_Photo"],
            WallpaperKind.None => loc["Wallpaper_None"],
            _ => global ? loc["Wallpaper_None"] : loc["Wallpaper_Default"]
        };
    }

    public static async Task ChooseAsync(long threadId)
    {
        var current = ChatWallpapers.Stored(threadId);
        if (threadId == 0 && current.Kind == WallpaperKind.Default)
            current = ChatWallpaper.None;

        // null: dismissed; Kind File with no id: pick a new photo.
        var picked = await Sheet.ShowAsync<ChatWallpaper?>(finish => Build(threadId, current, finish), null);
        if (picked is not { } value)
            return;

        if (value.Kind != WallpaperKind.File || value.Id.Length > 0)
        {
            if (value != current)
                ChatWallpapers.Set(threadId, value);
            return;
        }

        var name = ChatWallpapers.FileName(threadId);
        if (await WallpaperFiles.PickAsync() is { } uri && await WallpaperFiles.SaveAsync(uri, name))
            MainThread.BeginInvokeOnMainThread(() => ChatWallpapers.Set(threadId, ChatWallpaper.File(name)));
    }

    private static Control Build(long threadId, ChatWallpaper current, Action<ChatWallpaper?> finish)
    {
        var loc = LocalizationManager.Instance;
        var selected = current;

        var options = new List<(string Label, ChatWallpaper Value)>();
        if (threadId != 0)
            options.Add((loc["Wallpaper_Default"], ChatWallpaper.Default));
        options.Add((loc["Wallpaper_None"], ChatWallpaper.None));
        options.AddRange(WallpaperPresets.All.Select(p => (loc[p.NameKey], ChatWallpaper.Preset(p.Id))));
        if (current.Kind == WallpaperKind.File)
            options.Add((loc["Wallpaper_Photo"], current));

        var preview = new PreviewPane();
        preview.Show(selected);

        var rings = new List<(Border Ring, ChatWallpaper Value)>();
        void Select(ChatWallpaper value)
        {
            selected = value;
            preview.Show(value);
            foreach (var (ring, v) in rings)
                ring.BorderBrush = v == value ? Palette.Accent(AccentRole.Solid) : Palette.Transparent;
        }

        var grid = new UniformGrid { Columns = Columns, Margin = new Thickness(14, 4, 14, 0) };
        foreach (var (label, value) in options)
        {
            var (tile, ring) = Tile(label, Swatch(value), () => Select(value));
            ring.BorderBrush = value == selected ? Palette.Accent(AccentRole.Solid) : Palette.Transparent;
            rings.Add((ring, value));
            grid.Children.Add(tile);
        }

        var add = new Icon
        {
            Data = IconCatalog.Find("plus.png"),
            Width = 24,
            Height = 24,
            Foreground = Sheet.Soft,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var photoSwatch = new Border { Background = Sheet.Field, Child = add };
        grid.Children.Add(Tile(loc["Wallpaper_ChoosePhoto"], photoSwatch, () => finish(new ChatWallpaper(WallpaperKind.File, string.Empty))).Tile);

        var buttons = Sheet.CardButtons();
        buttons.Margin = new Thickness(0, 6, 14, 0);
        buttons.Children.Add(Sheet.Button(loc["Chat_Cancel"], filled: false, () => finish(null), Sheet.Muted));
        buttons.Children.Add(Sheet.Button(loc["Wallpaper_Apply"], filled: true, () => finish(selected)));

        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        stack.Children.Add(Sheet.Grabber());
        stack.Children.Add(Sheet.Heading(loc["Wallpaper_Title"]));
        stack.Children.Add(preview.Root);
        stack.Children.Add(new ScrollViewer
        {
            MaxHeight = Sheet.MaxBodyHeight() - PreviewPane.Height,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = grid
        });
        stack.Children.Add(buttons);
        return stack;
    }

    private static (Control Tile, Border Ring) Tile(string label, Border swatch, Action tap)
    {
        swatch.Width = swatch.Height = 56;
        swatch.CornerRadius = new CornerRadius(16);
        swatch.BorderBrush = Sheet.Line;
        swatch.BorderThickness = new Thickness(1);
        swatch.ClipToBounds = true;

        var ring = new Border
        {
            Padding = new Thickness(3),
            CornerRadius = new CornerRadius(19),
            BorderThickness = new Thickness(2),
            BorderBrush = Palette.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = swatch
        };

        var caption = Sheet.Label(label, 11.5, Sheet.Soft);
        caption.TextWrapping = TextWrapping.NoWrap;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.HorizontalAlignment = HorizontalAlignment.Center;

        var column = new StackPanel { Spacing = 4, Margin = new Thickness(2, 4, 2, 8), Children = { ring, caption } };
        var tile = new Border { Background = Palette.Transparent, Child = column };
        tile.Tapped += (_, e) =>
        {
            e.Handled = true;
            tap();
        };
        return (tile, ring);
    }

    /// <summary>A small square showing what <paramref name="value"/> looks like; Default shows the global choice.</summary>
    private static Border Swatch(ChatWallpaper value)
    {
        var shown = value.Kind == WallpaperKind.Default ? ChatWallpaper.Effective(null, AppPreferences.ChatWallpaper) : value;
        var swatch = new Border { Background = Fill(shown) };
        if (shown.Kind == WallpaperKind.File && Photo(shown) is { } photo)
            swatch.Child = new Image { Source = photo, Stretch = Stretch.UniformToFill };
        return swatch;
    }

    private static IBrush Fill(ChatWallpaper value) =>
        (value.Kind == WallpaperKind.Preset ? WallpaperPresets.Brush(value.Id) : null) ?? ChatBackground;

    private static Bitmap? Photo(ChatWallpaper value) =>
        value.Kind == WallpaperKind.File && value.Id.Length > 0 ? WallpaperFiles.Load(value.Id) : null;

    // The chat page's own background (ChatView.axaml PageContent), what "None" leaves.
    private static IBrush ChatBackground => Palette.Pick("#F1F3F4", "#121212");

    /// <summary>A strip of the chat drawn on the chosen wallpaper: one received and one sent bubble.</summary>
    private sealed class PreviewPane
    {
        public const double Height = 150;

        private readonly Border _fill = new();
        private readonly Image _photo = new() { Stretch = Stretch.UniformToFill };
        private readonly Border _scrim = new() { Background = Palette.Brush("#59000000") };

        public Border Root { get; }

        public PreviewPane()
        {
            var loc = LocalizationManager.Instance;
            var bubbles = new StackPanel
            {
                Spacing = 8,
                Margin = new Thickness(14),
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    Bubble(loc["Wallpaper_Preview_In"], Palette.Pick("#FFFFFF", "#1C1F24"), Sheet.Ink, HorizontalAlignment.Left),
                    Bubble(loc["Wallpaper_Preview_Out"], Palette.Accent(AccentRole.Bubble), Palette.Accent(AccentRole.OnBubble), HorizontalAlignment.Right)
                }
            };

            Root = new Border
            {
                Height = Height,
                Margin = new Thickness(20, 4, 20, 8),
                CornerRadius = new CornerRadius(18),
                BorderBrush = Sheet.Line,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Child = new Panel { Children = { _fill, _photo, _scrim, bubbles } }
            };
        }

        public void Show(ChatWallpaper value)
        {
            var shown = value.Kind == WallpaperKind.Default ? ChatWallpaper.Effective(null, AppPreferences.ChatWallpaper) : value;
            var photo = Photo(shown);
            _fill.Background = Fill(shown);
            _photo.Source = photo;
            _photo.IsVisible = photo is not null;
            _scrim.IsVisible = photo is not null && ThemeState.IsDark;
        }

        private static Border Bubble(string text, IBrush background, IBrush foreground, HorizontalAlignment side) => new()
        {
            Background = background,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 8),
            MaxWidth = 220,
            HorizontalAlignment = side,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 14,
                FontFamily = AppFonts.Message,
                Foreground = foreground,
                TextWrapping = TextWrapping.Wrap
            }
        };
    }
}
