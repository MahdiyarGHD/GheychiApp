using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Gheychi.App.Theming;

namespace Gheychi.App.Ui;

/// <summary>
/// The round selection check: an empty ring when off, a filled disc with a tick when on, with a dash when only some of
/// a group is on (null). Drawn, not text: a "✓" comes from whichever font the phone falls back to.
/// </summary>
public sealed class SelectionMark : Control
{
    private const double ViewBox = 24;

    public static readonly StyledProperty<bool?> CheckedProperty =
        AvaloniaProperty.Register<SelectionMark, bool?>(nameof(Checked), false);

    private static readonly IBrush Fill = Palette.Accent(AccentRole.Solid);
    private static readonly IPen Ring = new ImmutablePen(Palette.Brush("#8A8F98").ToImmutable(), 1.75);
    private static readonly IPen Mark = new ImmutablePen(Brushes.White, 2.25, null, PenLineCap.Round, PenLineJoin.Round);
    private static readonly Geometry Tick = Geometry.Parse("M7.4 12.5 L10.6 15.7 L16.8 9.1");
    private static readonly Geometry Dash = Geometry.Parse("M8 12 L16 12");

    static SelectionMark()
    {
        AffectsRender<SelectionMark>(CheckedProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<SelectionMark>(false);
    }

    public bool? Checked
    {
        get => GetValue(CheckedProperty);
        set => SetValue(CheckedProperty, value);
    }

    // A right-to-left layout is drawn mirrored; a tick is not.
    protected override bool BypassFlowDirectionPolicies => true;

    public override void Render(DrawingContext context)
    {
        var scale = Math.Min(Bounds.Width, Bounds.Height) / ViewBox;
        if (scale <= 0)
            return;

        var center = new Point(ViewBox / 2, ViewBox / 2);
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            if (Checked == false)
            {
                context.DrawEllipse(null, Ring, center, 11, 11);
                return;
            }

            context.DrawEllipse(Fill, null, center, 12, 12);
            context.DrawGeometry(null, Mark, Checked == true ? Tick : Dash);
        }
    }
}
