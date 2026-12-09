using Avalonia;
using Avalonia.Media;

namespace Gheychi.App.Theming;

/// <summary>Built-in chat wallpapers, a light and a dark variant each so they follow the theme.</summary>
public static class WallpaperPresets
{
    // Ids are stored in preferences: keep them when a colour changes.
    private static readonly (string Id, string NameKey, string Light, string Dark, string? Light2, string? Dark2)[] Presets =
    [
        ("sand", "Wallpaper_Sand", "#F8F1E4", "#2A2620", "#EEDFC6", "#1E1B16"),
        ("peach", "Wallpaper_Peach", "#FFEDE1", "#2F2119", "#FFD6BE", "#221711"),
        ("rose", "Wallpaper_Rose", "#FDEBEF", "#301D23", "#F5CFD9", "#221418"),
        ("lavender", "Wallpaper_Lavender", "#F1ECFD", "#241E36", "#DBD0F7", "#191527"),
        ("sky", "Wallpaper_Sky", "#E8F3FF", "#14243A", "#C9E0FB", "#0E1929"),
        ("mint", "Wallpaper_Mint", "#E6F8EE", "#13291F", "#C6ECD8", "#0D1D16"),
        ("graphite", "Wallpaper_Graphite", "#EDEFF2", "#1C1F24", "#D3D8DF", "#111317"),
        ("dusk", "Wallpaper_Dusk", "#FCD9C2", "#33203A", "#CDC2F4", "#121C3A"),
        ("ocean", "Wallpaper_Ocean", "#C5EEF3", "#0D2E37", "#C9D1FA", "#13193A"),
        ("aurora", "Wallpaper_Aurora", "#CDF5E6", "#0E2D2A", "#DCD2FC", "#24173D"),
        ("forest", "Wallpaper_Forest", "#D9EFD2", "#15291C", "#F4ECCF", "#282C18")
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
