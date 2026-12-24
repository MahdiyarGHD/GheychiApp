using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Gheychi.App.ViewModels;
using Gheychi.Core.Services;

namespace Gheychi.App.Controls;

/// <summary>
/// <c>ctrl:SnippetText.Runs="{Binding SnippetRuns}"</c>: fills a TextBlock's inlines from the runs of a search snippet.
/// The runs are rebuilt only when the bound array changes, i.e. when a recycled row gets another item.
/// </summary>
public static class SnippetText
{
    public static readonly AttachedProperty<SnippetRun[]?> RunsProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, SnippetRun[]?>("Runs", typeof(SnippetText));

    static SnippetText()
    {
        RunsProperty.Changed.AddClassHandler<TextBlock>(static (block, e) => Apply(block, e.NewValue as SnippetRun[]));
    }

    public static SnippetRun[]? GetRuns(TextBlock block) => block.GetValue(RunsProperty);

    public static void SetRuns(TextBlock block, SnippetRun[]? value) => block.SetValue(RunsProperty, value);

    private static void Apply(TextBlock block, SnippetRun[]? runs)
    {
        var inlines = block.Inlines;
        if (inlines is null)
        {
            inlines = [];
            block.Inlines = inlines;
        }
        else
        {
            inlines.Clear();
        }

        if (runs is null)
            return;

        var built = new Inline[runs.Length];
        for (var i = 0; i < runs.Length; i++)
        {
            var run = runs[i];
            var text = run.Text;

            // Each run is shaped alone, so Persian letters cut apart by the colour need a zero-width joiner to stay joined.
            if (i > 0 && Connect(runs[i - 1], run))
                text = '\u200D' + text;
            if (i + 1 < runs.Length && Connect(run, runs[i + 1]))
                text += '\u200D';

            built[i] = run.IsMatch
                ? new Run(text) { Foreground = run.Foreground, FontFamily = AppFonts.Bold }
                : new Run(text) { Foreground = run.Foreground };
        }

        inlines.AddRange(built);
        Ui.TextDirection.ApplyToInlines(block);
    }

    private static bool Connect(SnippetRun left, SnippetRun right) =>
        left.Text.Length > 0 && right.Text.Length > 0 && SearchTextHelper.LettersConnect(left.Text[^1], right.Text[0]);
}
