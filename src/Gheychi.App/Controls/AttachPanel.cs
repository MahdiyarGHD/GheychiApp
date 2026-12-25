using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Gheychi.App.Localization;
using Gheychi.App.Theming;
using Gheychi.App.Ui;
using Gheychi.Core.Services;

namespace Gheychi.App.Controls;

public enum AttachTile { Gallery, Camera, File, Contact, Location, Schedule }

/// <summary>
/// The attach panel that takes the keyboard's place under the message box: six tiles in two rows, or in one when it is
/// dragged down, and an arrow on its top edge that turns with the finger.
/// <para>
/// It goes directly under the box, in a row of its own of automatic height, without margin or spacing. It is laid out only
/// at rest: as soon as it moves it takes no room in the layout at all, so the chat is laid out as tall as it can get, and
/// the panel and its <see cref="Riders"/> are lifted by the compositor. Once it has settled it takes its room again and the
/// lift is gone.
/// </para>
/// </summary>
public sealed class AttachPanel : Panel
{
    private const double Slop = 8;
    private const double LabelWidth = 104;
    private const double BarThickness = 3;
    private const long SpeedWindowMs = 100;

    // The arrow is drawn this far under the edge. Its touch area ends where the tiles of one row begin, so it reaches up over the edge.
    private const double ArrowMiddle = 14;
    private const double ArrowTouchTop = -14;
    private const double ArrowTouchHeight = 44;

    // In the order of AttachTile.
    private static readonly (string Icon, string Name)[] Tiles =
    [
        ("Icon.Photo", "Attach_Gallery"), ("Icon.Camera", "Attach_Camera"), ("Icon.File", "Attach_File"),
        ("Icon.Person", "Attach_Contact"), ("Icon.LocationOn", "Attach_Location"), ("Icon.Clock", "Attach_Schedule")
    ];

    // The key frames of a settling panel, as shares of its time.
    private static readonly float[] Shares = [.. Enumerable.Range(0, 17).Select(i => i / 16f)];
    private static readonly IEasing Linear = new LinearEasing();

    private readonly double _labelHeight = Math.Floor(TextScale.Body * 1.35);
    private readonly Border _surface;
    private readonly BareButton _arrow;
    private readonly BareButton[] _tiles = new BareButton[PanelMotion.TileCount];
    private readonly List<Move> _moves = [];

    private double _width;
    private double _expanded;
    private double _height;
    private double _room;
    private double _laidOutFor;

    private int _run;
    private bool _settling;
    private double _from;
    private double _to;
    private TimeSpan _duration;
    private readonly Stopwatch _clock = new();

    private readonly Queue<(ulong Time, double Y)> _samples = new();
    private IPointer? _pointer;
    private bool _dragging;
    private Point _pressed;
    private double _grabbedY;
    private double _grabbedHeight;

    public AttachPanel()
    {
        IsVisible = false;
        ClipToBounds = true;
        _expanded = PanelMotion.ExpandedHeight(0, double.PositiveInfinity, _labelHeight);

        _surface = new Border { Background = Sheet.Surface, CornerRadius = new CornerRadius(20, 20, 0, 0) };
        Children.Add(_surface);
        _moves.Add(new(_surface, "Translation", Lift));

        _arrow = new BareButton(BuildArrow(), "Attach_Collapse") { Width = 64, Height = ArrowTouchHeight };
        _arrow.Click += (_, _) => _ = GoAsync(State == PanelSize.Expanded ? PanelSize.Collapsed : PanelSize.Expanded);
        Children.Add(_arrow);
        _moves.Add(new(_arrow, "Translation", Lift));

        for (var i = 0; i < _tiles.Length; i++)
            Children.Add(_tiles[i] = BuildTile(i));

        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// What stands on the panel's top edge and moves with it: the chat's list and the message box, each without the
    /// panel inside. Their composition <c>Translation</c> belongs to the panel.
    /// </summary>
    public IReadOnlyList<Control> Riders
    {
        init => _moves.AddRange(value.Select(rider => new Move(rider, "Translation", height => new Vector3D(0, _room - height, 0))));
    }

    /// <summary>The size it has, or is settling to.</summary>
    public PanelSize State { get; private set; }

    /// <summary>How much of it shows, also under the finger and while it settles.</summary>
    public double CurrentHeight =>
        _settling ? PanelMotion.Settling(_from, _to, _clock.Elapsed / _duration) : _height;

    public event Action<AttachTile>? TileTapped;

    /// <summary>The user let go of it on its way out. <see cref="Settled"/> follows when it is gone.</summary>
    public event Action? DraggedAway;

    public event Action<PanelSize>? Settled;

    /// <summary>
    /// The room it takes in the layout changes by this much (when it starts to move and when it has settled); the layout
    /// itself is still to come. A list stands still only if, before this returns, it is laid out and its offset set to
    /// what it was plus this change.
    /// </summary>
    public event Action<double>? RoomChanged;

    /// <summary>Sets the full height: before opening, and when the window's size changes.</summary>
    /// <param name="keyboardHeight">The room the keyboard takes under the message box.</param>
    /// <param name="available">What the chat, the message box and the panel share.</param>
    public void Fit(double keyboardHeight, double available)
    {
        var expanded = PanelMotion.ExpandedHeight(keyboardHeight, available, _labelHeight);
        if (expanded == _expanded)
            return;

        _expanded = expanded;
        _arrow.IsVisible = expanded > PanelMotion.CollapsedHeight;
        TakeRoom(_room);
        InvalidateMeasure();
        if (State != PanelSize.Closed)
            _ = GoAsync(State, slide: false);
    }

    /// <summary>Opens it with two rows, also from one.</summary>
    /// <param name="slide">False when it replaces the keyboard: the message box is already where it belongs.</param>
    public void Open(bool slide = true) => _ = GoAsync(
        Gheychi.App.Services.AppPreferences.AttachPanelCollapsed ? PanelSize.Collapsed : PanelSize.Expanded, slide: slide);

    /// <summary>To its full size, whatever it was opened with.</summary>
    public void Expand() => _ = GoAsync(PanelSize.Expanded);

    public void Close(bool slide = true) => _ = GoAsync(PanelSize.Closed, slide: slide);

    public void Toggle()
    {
        if (State == PanelSize.Closed)
            Open();
        else
            Close();
    }

    // Read each time: it can be changed while the app is open.
    private static bool AnimationsOn => global::Android.Provider.Settings.Global.GetFloat(
        Platform.AppContext.ContentResolver, global::Android.Provider.Settings.Global.AnimatorDurationScale, 1) > 0;

    // ---- Layout: at rest only ---------------------------------------------------------------------

    // The control is always as tall as the panel can get and reaches up over what is above it, so that it can show and
    // clip a panel of any height; the margin leaves only the room it takes.
    private double FullHeight => _expanded + PanelMotion.MaxStretch;

    private void TakeRoom(double room)
    {
        var change = room - _room;
        _room = room;
        Margin = new Thickness(0, room - FullHeight, 0, 0);
        if (change != 0)
            RoomChanged?.Invoke(change);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
            child.Measure(Size.Infinity);
        return new Size(0, FullHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _width = finalSize.Width;
        var top = FullHeight - _laidOutFor;
        _surface.Arrange(new Rect(0, top, _width, FullHeight));
        _arrow.Arrange(new Rect((_width - _arrow.DesiredSize.Width) / 2, top + ArrowTouchTop, _arrow.DesiredSize.Width, _arrow.DesiredSize.Height));

        var column = Math.Abs(TileAt(1, _laidOutFor).X - TileAt(0, _laidOutFor).X);
        for (var i = 0; i < _tiles.Length; i++)
        {
            var at = TileAt(i, _laidOutFor);
            var height = Math.Max(0, Math.Min(_tiles[i].DesiredSize.Height, _laidOutFor - at.Y));
            _tiles[i].Arrange(new Rect(at.X - column / 2, top + at.Y, column, height));
        }

        // The width may be new, and so may the visuals (the chat was taken out of the window and put back).
        if (!_settling)
            Pose();
        return finalSize;
    }

    private PanelTilePlace TileAt(int index, double height) =>
        PanelMotion.Tile(index, PanelMotion.Progress(height, _expanded), _width, _expanded, _labelHeight);

    // ---- Moving -----------------------------------------------------------------------------------

    private async Task GoAsync(PanelSize size, double velocity = 0, bool slide = true)
    {
        var to = PanelMotion.HeightOf(size, _expanded);
        if (size == State && !_settling && _height == to && _room == to && IsVisible == size > PanelSize.Closed)
            return;

        var opening = !IsVisible;
        State = size;
        // Without the arrow there is no room for two sizes, and the user chose none.
        if (size != PanelSize.Closed && _arrow.IsVisible)
            Gheychi.App.Services.AppPreferences.AttachPanelCollapsed = size == PanelSize.Collapsed;
        // A panel on its way out cannot be caught: whoever opened it has been told that it is closed.
        IsHitTestVisible = size != PanelSize.Closed;
        AutomationProperties.SetName(_arrow, LocalizationManager.Instance[size == PanelSize.Expanded ? "Attach_Collapse" : "Attach_Expand"]);
        _pointer = null;
        _dragging = false;
        var run = Hold();

        if (slide && _height != to && AnimationsOn)
        {
            TakeRoom(0);
            if (opening)
            {
                _laidOutFor = to;
                IsVisible = true;
                Pose();
                await OverlayAnimator.SettleAsync();
                if (run != _run)
                    return;
            }

            Play(to, PanelMotion.SettleTime(to - _height, velocity));
            await Task.Delay(_duration + TimeSpan.FromMilliseconds(20));
            if (run != _run)
                return;

            _settling = false;
        }

        _height = to;
        _laidOutFor = to;
        IsVisible = size != PanelSize.Closed;
        InvalidateArrange();
        TakeRoom(to);
        Pose();
        Settled?.Invoke(size);
    }

    // Stops where it is.
    private int Hold()
    {
        _height = CurrentHeight;
        _settling = false;
        return ++_run;
    }

    private void Pose()
    {
        foreach (var move in _moves)
        {
            if (ElementComposition.GetElementVisual(move.Control) is { } visual)
                Set(move, visual, move.At(_height));
        }
    }

    // On the compositor, as in OverlayAnimator. The tiles do not move evenly with the height (they only start to at one
    // row), so the way is cut in short straight pieces that are the same for everything that moves.
    private void Play(double to, TimeSpan duration)
    {
        (_from, _to, _duration, _settling) = (_height, to, duration, true);

        // The animations start when they are handed to the compositor, and CurrentHeight with them.
        _clock.Reset();
        ElementComposition.GetElementVisual(this)?.Compositor.RequestCompositionUpdate(_clock.Start);

        foreach (var move in _moves)
        {
            if (ElementComposition.GetElementVisual(move.Control) is not { } visual)
                continue;

            var end = move.At(to);
            var start = move.At(_from);
            // The value set by hand is always the one the animation ends at. It is what stays when nothing stops the
            // animation, and any other value set later stops it.
            Set(move, visual, end);
            if (start == end)
                continue;

            Vector3D ValueAt(float share) => move.At(PanelMotion.Settling(_from, to, share));
            KeyFrameAnimation animation;
            if (move.Property is "Opacity" or "RotationAngle")
            {
                var numbers = visual.Compositor.CreateScalarKeyFrameAnimation();
                foreach (var share in Shares)
                    numbers.InsertKeyFrame(share, (float)ValueAt(share).X, Linear);
                animation = numbers;
            }
            else
            {
                var vectors = visual.Compositor.CreateVector3DKeyFrameAnimation();
                foreach (var share in Shares)
                    vectors.InsertKeyFrame(share, ValueAt(share), Linear);
                animation = vectors;
            }

            animation.Duration = duration;
            visual.StartAnimation(move.Property, animation);
        }
    }

    private static void Set(Move move, CompositionVisual visual, Vector3D value)
    {
        switch (move.Property)
        {
            case "Translation":
                visual.Translation = value;
                break;
            case "Scale":
                visual.CenterPoint = move.Pivot;
                visual.Scale = value;
                break;
            case "RotationAngle":
                visual.RotationAngle = (float)value.X;
                break;
            case "Opacity":
                // Drawing the control again writes its own opacity to the visual, so both have it.
                move.Control.Opacity = value.X;
                visual.Opacity = (float)value.X;
                break;
        }
    }

    private Vector3D Lift(double height) => new(0, _laidOutFor - height, 0);

    /// <summary>One composition property as a function of the panel's height (a single number is in X). A scale or a turn is about the pivot.</summary>
    private sealed record Move(Control Control, string Property, Func<double, Vector3D> At, Vector3D Pivot = default);

    // ---- The finger ------------------------------------------------------------------------------

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        // A second finger neither drags nor presses. The first of a new touch does, whatever became of the last one.
        if (_pointer is not null && !e.Pointer.IsPrimary)
        {
            e.Handled = true;
            return;
        }

        _pointer = e.Pointer;
        _dragging = false;
        _pressed = e.GetPosition(null);
        _samples.Clear();
        Sample(e);
        if (!_settling)
            return;

        // Caught on its way: it stops under the finger, which then presses no tile.
        Hold();
        Pose();
        Grab(_pressed.Y, e);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer))
            return;

        Sample(e);
        var at = e.GetPosition(null);
        if (!_dragging)
        {
            var way = at - _pressed;
            if (Math.Max(Math.Abs(way.X), Math.Abs(way.Y)) <= Slop)
                return;

            // Taking the pointer is what makes the tile under it let go, also when the finger went sideways.
            e.Pointer.Capture(this);
            if (Math.Abs(way.Y) <= Slop)
                return;

            TakeRoom(0);
            Grab(_pressed.Y + Math.Sign(way.Y) * Slop, e);
        }

        _height = PanelMotion.Follow(_grabbedHeight, _grabbedY - at.Y, _expanded);
        Pose();
        e.Handled = true;
    }

    private void Grab(double y, PointerEventArgs e)
    {
        _dragging = true;
        _grabbedY = y;
        _grabbedHeight = _height;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer))
            return;

        _pointer = null;
        if (!_dragging)
            return;

        // A finger that stopped before letting go sends no more moves: without this its old speed would still count.
        Sample(e);
        e.Handled = true;
        e.Pointer.Capture(null);

        // A finger that caught it and did not move lets it go on to where it was going.
        var moved = Math.Abs(e.GetPosition(null).Y - _pressed.Y) > Slop;
        var velocity = Velocity();
        var size = moved ? PanelMotion.Settle(_height, velocity, State, _expanded) : State;
        State = size;
        if (size == PanelSize.Closed)
            DraggedAway?.Invoke();
        _ = GoAsync(size, velocity);
    }

    // Android or the page's own swipe took the finger away: that decides nothing, so it goes back to the size it had.
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!ReferenceEquals(e.Pointer, _pointer) || ReferenceEquals(e.Pointer.Captured, this))
            return;

        _pointer = null;
        if (_dragging)
            _ = GoAsync(State);
    }

    private void Sample(PointerEventArgs e)
    {
        _samples.Enqueue((e.Timestamp, e.GetPosition(null).Y));
        while (e.Timestamp - _samples.Peek().Time > SpeedWindowMs)
            _samples.Dequeue();
    }

    // Upward, per second.
    private double Velocity()
    {
        var (first, last) = (_samples.Peek(), _samples.Last());
        return last.Time == first.Time ? 0 : (first.Y - last.Y) * 1000 / (last.Time - first.Time);
    }

    // ---- Look ------------------------------------------------------------------------------------

    private BareButton BuildTile(int index)
    {
        var circle = new Border
        {
            Width = PanelMotion.CircleSize,
            Height = PanelMotion.CircleSize,
            CornerRadius = new CornerRadius(PanelMotion.CircleSize / 2),
            Background = Palette.Accent(AccentRole.Soft),
            Child = new Icon
            {
                Data = Application.Current?.FindResource(Tiles[index].Icon) as Geometry,
                Width = 24,
                Height = 24,
                Foreground = Palette.Accent(AccentRole.Text),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var label = new TextBlock
        {
            Text = LocalizationManager.Instance[Tiles[index].Name],
            FontSize = TextScale.Body,
            Height = _labelHeight,
            LineHeight = _labelHeight,
            Foreground = Sheet.Ink,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var face = new StackPanel
        {
            Width = LabelWidth,
            Spacing = PanelMotion.LabelGap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Children = { circle, label }
        };

        var tile = new BareButton(face, Tiles[index].Name);
        tile.Click += (_, _) =>
        {
            if (State != PanelSize.Closed)
                TileTapped?.Invoke((AttachTile)index);
        };
        tile.PropertyChanged += (_, e) =>
        {
            if (e.Property == Button.IsPressedProperty)
                circle.Background = Palette.Accent(tile.IsPressed ? AccentRole.Strong : AccentRole.Soft);
        };

        _moves.Add(new(tile, "Translation", height =>
        {
            var (now, laidOut) = (TileAt(index, height), TileAt(index, _laidOutFor));
            return Lift(height) + new Vector3D(now.X - laidOut.X, now.Y - laidOut.Y, 0);
        }));
        _moves.Add(new(face, "Scale", height =>
        {
            var scale = TileAt(index, height).Scale;
            return new Vector3D(scale, scale, 1);
        }, new Vector3D(LabelWidth / 2, 0, 0)));
        _moves.Add(new(label, "Opacity", height =>
            new Vector3D(PanelMotion.LabelOpacity(PanelMotion.Progress(height, _expanded)), 0, 0)));
        return tile;
    }

    // Two bars that meet at the tip: a line's own points cannot be animated on the compositor, but turning, stretching
    // and moving the bars puts their ends exactly on them.
    private Canvas BuildArrow()
    {
        var arrow = new Canvas
        {
            Width = PanelMotion.ArrowWidth,
            Height = PanelMotion.ArrowHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, ArrowMiddle - ArrowTouchTop - PanelMotion.ArrowHeight / 2, 0, 0)
        };
        PanelArrow At(double height) => PanelMotion.Arrow(PanelMotion.Progress(height, _expanded));
        double Drop(PanelArrow at) => at.TipY - at.EndsY;

        // As long as at rest and shorter on the way: stretched instead, the round ends would stick out at the tip.
        var flat = PanelMotion.Arrow(0.5);
        var across = flat.TipX - flat.StartX;
        var length = Math.Sqrt(across * across + Math.Pow(Drop(PanelMotion.Arrow(1)), 2));
        foreach (var side in (int[])[-1, 1])
        {
            var bar = new Border
            {
                Width = length + BarThickness,
                Height = BarThickness,
                CornerRadius = new CornerRadius(BarThickness / 2),
                Background = Sheet.Muted
            };
            Canvas.SetLeft(bar, flat.TipX - (side < 0 ? length : 0) - BarThickness / 2);
            Canvas.SetTop(bar, flat.TipY - BarThickness / 2);
            arrow.Children.Add(bar);

            _moves.Add(new(bar, "Translation", height => new Vector3D(0, At(height).TipY - flat.TipY, 0)));
            _moves.Add(new(bar, "RotationAngle", height => new Vector3D(-side * Math.Atan(Drop(At(height)) / across), 0, 0)));
            _moves.Add(new(bar, "Scale", height => new Vector3D(Math.Sqrt(across * across + Math.Pow(Drop(At(height)), 2)) / length, 1, 1),
                new Vector3D(side < 0 ? length + BarThickness / 2 : BarThickness / 2, BarThickness / 2, 0)));
        }

        return arrow;
    }

    /// <summary>
    /// A button without a theme, whose press would animate on the UI thread, and which takes no focus, like the buttons
    /// of the emoji panel. The screen reader gets its name and its click; what is drawn inside is not read again.
    /// </summary>
    private sealed class BareButton : Button
    {
        public BareButton(Control face, string name)
        {
            Focusable = false;
            // The screen reader looks for the button right above what the finger touches.
            face.IsHitTestVisible = false;
            Template = new FuncControlTemplate<BareButton>((_, _) => new Border { Background = Palette.Transparent, Child = face });
            AutomationProperties.SetName(this, LocalizationManager.Instance[name]);
        }
    }
}
