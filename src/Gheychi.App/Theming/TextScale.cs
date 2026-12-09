namespace Gheychi.App.Theming;

/// <summary>
/// How big the text of a conversation is. Like the theme and the accent it is fixed for the life of the process
/// (changing it restarts the app), so the sizes are plain numbers put in the app's resources once.
/// </summary>
public static class TextScale
{
    public const int DefaultStep = 1;

    // Stored as an index: a step keeps its place when its size changes.
    public static readonly double[] Steps = [0.82, 0.9, 1.12, 1.25];

    public static double Current { get; private set; } = Steps[DefaultStep];

    public static void Resolve()
    {
        var step = Services.AppPreferences.TextSize;
        Current = Steps[step >= 0 && step < Steps.Length ? step : DefaultStep];
    }

    public static double Body => Scaled(14.5);

    public static double Meta => Scaled(11.5);

    public static double Reaction => Scaled(13);

    /// <summary>The size of a message that is only <paramref name="count"/> emoji (1 to 3): fewer are bigger.</summary>
    public static double Emoji(int count) => Scaled(count switch { 1 => 44, 2 => 38, _ => 32 });

    private static double Scaled(double size) => Math.Round(size * Current * 2) / 2;
}
