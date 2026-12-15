using Avalonia;
using Avalonia.Media;
using Gheychi.App.Services;

namespace Gheychi.App.Theming;

/// <summary>Layout tokens for the optional One UI inspired appearance, resolved once per process.</summary>
public static class MessageAppearance
{
    public static bool OneUi { get; } = AppPreferences.UseOneUi;
    public static double HeaderHeight => OneUi ? 80 : 62;
    public static double HeaderTarget => OneUi ? 48 : 40;
    public static double HeaderSpacing => OneUi ? 8 : 0;
    public static Thickness HeaderMargin => OneUi ? new(24, 16, 16, 16) : new(22, 10, 10, 12);
    public static Thickness AvatarMargin => OneUi ? new(16, 0, 0, 0) : new(15, 0, 0, 0);
    public static Thickness TimeMargin => OneUi ? new(0, 0, 16, 0) : new(0, 0, 17, 0);
    public static double RowHeight => OneUi ? 104 : 76;
    public static double NameSize => OneUi ? 16 : 15;
    public static double PreviewSize => OneUi ? 14 : 13.5;
    public static double MetaSize => OneUi ? 12 : 11.5;
    public static double ColumnSpacing => OneUi ? 16 : 15;
    public static double AvatarSize => OneUi ? 48 : 50;
    public static double RowTextSpacing => OneUi ? 4 : 2;
    public static int PreviewLines => OneUi ? 2 : 1;
    public static TextWrapping PreviewWrapping => OneUi ? TextWrapping.Wrap : TextWrapping.NoWrap;
    public static Thickness ListMargin => OneUi ? new(12, 0, 12, 0) : default;
    public static CornerRadius ListRadius => OneUi ? default : new(28, 28, 0, 0);
    public static string CanvasHex => OneUi ? (ThemeState.IsDark ? "#080808" : "#F4F4F4") : (ThemeState.IsDark ? "#121212" : "#F1F3F4");
    public static IBrush Canvas => Palette.Brush(CanvasHex);
    public static IBrush Surface => OneUi ? Palette.Pick("#FFFFFF", "#1C1C1E") : Palette.Pick("#FFFFFF", "#1E1F22");
    public static IBrush ListBackground => OneUi ? Palette.Transparent : Surface;
    public static IBrush Separator => Palette.Pick("#E2E2E5", "#38383A");
    public static IBrush Secondary => Palette.Pick("#626268", "#A6A6AD");
    public static IBrush Name => Palette.Pick("#202024", "#F5F5F7");
}
