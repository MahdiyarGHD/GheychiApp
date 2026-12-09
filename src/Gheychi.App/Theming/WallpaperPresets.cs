using Avalonia;
using Avalonia.Media;

namespace Gheychi.App.Theming;

/// <summary>Built-in chat wallpapers, a light and a dark variant each so they follow the theme.</summary>
public static class WallpaperPresets
{
    private static readonly (string Id, string NameKey, string Light, string Dark, string? Light2, string? Dark2)[] Presets =
    [
        ("sand", "Wallpaper_Sand", "#F3EBDD", "#2A261F", null, null),
        ("mint", "Wallpaper_Mint", "#DFF1E8", "#1C2A24", null, null),
        ("sky", "Wallpaper_Sky", "#DDEBF7", "#1B2430", null, null),
        ("lavender", "Wallpaper_Lavender", "#E9E3F5", "#24202F", null, null),
        ("rose", "Wallpaper_Rose", "#F6E1E4", "#2E1F22", null, null),
        ("dusk", "Wallpaper_Dusk", "#F7D9C4", "#2B1E2E", "#D7C9EE", "#16213A"),
        ("ocean", "Wallpaper_Ocean", "#CDEBF0", "#0F2A33", "#D9DDF7", "#151B33"),
        ("forest", "Wallpaper_Forest", "#E1EEDB", "#16261B", "#F1EBD6", "#232A1A")
    ];

    public static IReadOnlyList<(string Id, string NameKey)> All { get; } = Presets.Select(p => (p.Id, p.NameKey)).ToList();

    public static IBrush? Brush(string id)
    {
        foreach (var p in Presets)
        {
            if (p.Id != id)
                continue;

            var dark = ThemeState.IsDark;
            var first = Color.Parse(dark ? p.Dark : p.Light);
            if ((dark ? p.Dark2 : p.Light2) is not { } second)
                return new SolidColorBrush(first);

            return new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(first, 0), new GradientStop(Color.Parse(second), 1) }
            };
        }

        return null;
    }
}
