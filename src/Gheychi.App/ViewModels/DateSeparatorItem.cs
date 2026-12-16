using Avalonia.Media;

namespace Gheychi.App.ViewModels;

public sealed record DateSeparatorItem(string Text)
{
    public string SamsungText => Text.Split(" · ", 2, StringSplitOptions.None)[0];

    public static IBrush Background { get; } = Palette.Pick("#DFE3E8", "#1C1F24");

    public static IBrush TextColor { get; } = Palette.Brush("#8A8F98");
}
