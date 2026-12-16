using Avalonia;
using Avalonia.Media;
using Gheychi.App.Services;

namespace Gheychi.App.Theming;

/// <summary>Layout tokens for the optional One UI inspired appearance, resolved once per process.</summary>
public static class MessageAppearance
{
    public static bool Original => !OneUi;
    public static IBrush ComposerFill => OneUi ? Palette.Pick("#F0F0F0", "#252525") : Surface;
    public static FontFamily Font { get; } = new("One UI Sans, SamsungOne, SamsungOneUI, sans-serif");
    public static IBrush ChromeText => Palette.Pick("#3B4954", "#BCC8D0");
    public static IBrush ChromeFill => Palette.Pick("#F9F9F9", "#252525");
    public static IBrush BottomSelection => Palette.Pick("#DDDDDD", "#3D3D3D");
    public static IBrush ChromeSelection => Palette.Pick("#D9DDE0", "#3C4347");
    public static IBrush Unread => Palette.Brush("#F36C16");
    public static Thickness InboxContentMargin => OneUi ? new(0, 240, 0, 80) : new(0, 10, 0, 0);
    public static double InboxHeroHeight => OneUi ? 240 : 0;
    public static double ChatBodySize => OneUi ? Math.Round(14 * TextScale.Current / TextScale.Steps[TextScale.DefaultStep] * 2) / 2 : TextScale.Body;
    public static double ChatLineHeight => ChatBodySize * 23 / 14;
    public static double ChatMetaSize => OneUi ? 10.5 : TextScale.Meta;
    public static IBrush ChatCanvas => OneUi ? Palette.Pick("#FCFCFC", "#171717") : Canvas;
    public static IBrush IncomingBubble => OneUi ? Palette.Pick("#DFE4EA", "#273033") : Palette.Pick("#FFFFFF", "#1C1F24");
    public static IBrush OutgoingBubble => OneUi ? Palette.Brush("#687D80") : Palette.Accent(AccentRole.Bubble);
    public static IBrush IncomingText => OneUi ? Palette.Pick("#000000", "#FFFFFF") : Palette.Pick("#1B1E24", "#E8EAED");
    public static IBrush OutgoingText => OneUi ? Palette.Brush("#FFFFFF") : Palette.Accent(AccentRole.OnBubble);
    public static CornerRadius BubbleRadius => new(OneUi ? 14 : 16);
    public static bool OneUi { get; } = AppPreferences.UseOneUi;
    public static double HeaderHeight => OneUi ? 80 : 62;
    public static double HeaderTarget => OneUi ? 48 : 40;
    public static double HeaderSpacing => OneUi ? 8 : 0;
    public static Thickness HeaderMargin => OneUi ? new(24, 16, 16, 16) : new(22, 10, 10, 12);
    public static Thickness AvatarMargin => OneUi ? new(16, 0, 0, 0) : new(15, 0, 0, 0);
    public static Thickness TimeMargin => OneUi ? new(0, 0, 16, 0) : new(0, 0, 17, 0);
    public static double RowHeight => OneUi ? 72 : 76;
    public static double NameSize => OneUi ? 14 : 15;
    public static double PreviewSize => OneUi ? 12 : 13.5;
    public static double MetaSize => OneUi ? 12 : 11.5;
    public static double ColumnSpacing => OneUi ? 14 : 15;
    public static double AvatarSize => OneUi ? 30 : 50;
    public static double RowTextSpacing => OneUi ? 4 : 2;
    public static int PreviewLines => OneUi ? 2 : 1;
    public static TextWrapping PreviewWrapping => OneUi ? TextWrapping.Wrap : TextWrapping.NoWrap;
    public static Thickness ListMargin => OneUi ? new(9, 0, 9, 0) : default;
    public static CornerRadius ListRadius => OneUi ? default : new(28, 28, 0, 0);
    public static string CanvasHex => OneUi ? (ThemeState.IsDark ? "#000000" : "#EFF0F2") : (ThemeState.IsDark ? "#121212" : "#F1F3F4");
    public static IBrush Canvas => Palette.Brush(CanvasHex);
    public static IBrush Surface => OneUi ? Palette.Pick("#FCFCFC", "#1C1C1C") : Palette.Pick("#FFFFFF", "#1E1F22");
    public static IBrush ListBackground => OneUi ? Palette.Transparent : Surface;
    public static IBrush Separator => Palette.Pick("#E2E2E2", "#3A3A3A");
    public static IBrush Secondary => Palette.Pick("#919191", "#999999");
    public static IBrush Name => Palette.Pick("#000000", "#FAFAFA");
}
