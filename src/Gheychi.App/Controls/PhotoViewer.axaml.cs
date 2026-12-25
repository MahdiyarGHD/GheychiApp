using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Ui;
using Gheychi.Core.Mms;
using Gheychi.Core.Services;

namespace Gheychi.App.Controls;

/// <summary>
/// The photos of one message, one at a time over the whole screen. The photo shown and its two neighbours are drawn by three
/// pages; under the fingers and after them only the compositor moves and scales those, so a photo costs no layout.
/// <para>The window is mirrored in Persian: positions run in reading direction, and so the next photo is on the other side there.</para>
/// </summary>
public partial class PhotoViewer : UserControl
{
    private const double Slop = 8;
    private const double Gap = 16;
    private const long SpeedWindowMs = 100;

    private static readonly TimeSpan TapDuration = TimeSpan.FromMilliseconds(200);
    private static readonly IEasing Decelerate = new CubicEaseOut();

    private enum Drag { None, Pan, Swipe, Pinch, Ignored }

    private readonly Page[] _pages = [new(), new(), new()];
    private IReadOnlyList<MmsAttachment> _photos = [];
    private int _index;
    private PhotoView _view = PhotoView.Fitted;
    private double _swipe;
    private Task _fade = Task.CompletedTask;
    private bool _busy;

    // The first two fingers, in the order they came down.
    private readonly List<(IPointer Pointer, Point At)> _fingers = [];
    private readonly Queue<(ulong Time, double X)> _samples = new();
    private Drag _drag;
    private Point _pressed;
    private bool _secondTap;

    public PhotoViewer()
    {
        InitializeComponent();
        Stage.Children.AddRange(_pages);
        Stage.SizeChanged += (_, _) => Refit();
        Stage.PointerPressed += OnPressed;
        Stage.PointerMoved += OnMoved;
        Stage.PointerReleased += OnReleased;
        Stage.PointerCaptureLost += OnCaptureLost;
    }

    public bool IsOpen { get; private set; }

    private Page Current => _pages[_index % _pages.Length];

    public void Open(IReadOnlyList<MmsAttachment> photos, int index)
    {
        if (IsOpen || photos.Count == 0)
            return;

        IsOpen = true;
        _fade = OpenAsync(_fade, photos, Math.Clamp(index, 0, photos.Count - 1));
    }

    /// <returns>False when it was not open.</returns>
    public bool Close()
    {
        if (!IsOpen)
            return false;

        IsOpen = false;
        IsHitTestVisible = false;
        _fade = CloseAsync(_fade);
        return true;
    }

    /// <summary>Gone at once: something else takes the screen.</summary>
    public void Park()
    {
        IsOpen = false;
        if (IsVisible)
            Hide();
    }

    // IsOpen is left alone: it may have been opened again while it faded out.
    private void Hide()
    {
        IsVisible = false;
        MainActivity.UseBlackBars(false);
        _photos = [];
        _fingers.Clear();
        foreach (var page in _pages)
            page.Clear();
    }

    private async Task OpenAsync(Task before, IReadOnlyList<MmsAttachment> photos, int index)
    {
        await before;
        if (!IsOpen)
            return;

        _photos = photos;
        Opacity = 0;
        IsVisible = true;
        IsHitTestVisible = true;
        MainActivity.UseBlackBars(true);
        Show(index);
        Pose();
        await OverlayAnimator.SettleAsync();
        await OverlayAnimator.FadeAsync(this, 0, 1, OverlayAnimator.OpenDuration);
    }

    private async Task CloseAsync(Task before)
    {
        await before;
        if (!IsVisible)
            return;

        await OverlayAnimator.FadeAsync(this, 1, 0, OverlayAnimator.CloseDuration);
        Hide();
    }

    // ---- Photos ----------------------------------------------------------------------------------

    private void Show(int index)
    {
        _index = index;
        _view = PhotoView.Fitted;
        Counter.Text = _photos.Count < 2 ? string.Empty
            : string.Format(LocalizationManager.Instance["Chat_SearchCounter"], LocalizedNumbers.Number(index + 1), LocalizedNumbers.Number(_photos.Count));

        var window = TopLevel.GetTopLevel(this);
        var size = window?.ClientSize ?? default;
        var pixels = PhotoZoom.ScreenPixels(size.Width, size.Height, window?.RenderScaling ?? 1);
        // The one that is looked at is read first.
        foreach (var each in (int[])[index, index + 1, index - 1])
        {
            var page = _pages[(each + _pages.Length) % _pages.Length];
            if (each < 0 || each >= _photos.Count)
                page.Clear();
            else if (page.Index != each)
                _ = page.ShowAsync(each, _photos[each], pixels);
            else
                page.DropDetail();
        }
    }

    private void Refit()
    {
        _view = PhotoView.Fitted;
        _swipe = 0;
        if (_drag != Drag.None)
            _drag = Drag.Ignored;
        Pose();
    }

    // A photo that is looked at closely is read once more, as large as it may be.
    private void ShowDetail()
    {
        if (_view.IsZoomed)
            _ = Current.ShowDetailAsync(_photos[_index]);
    }

    private void Pose(TimeSpan duration = default)
    {
        var width = Stage.Bounds.Width + Gap;
        foreach (var page in _pages)
        {
            if (page.Index < 0)
                continue;

            var view = page.Index == _index ? _view : PhotoView.Fitted;
            page.Pose(new Vector3D((page.Index - _index) * width + _swipe + view.X, view.Y, 0), view.Scale, duration);
        }
    }

    // ---- Fingers ---------------------------------------------------------------------------------

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_fingers.Count == 2 || !IsOpen)
            return;

        var at = At(e);
        _fingers.Add((e.Pointer, at));
        e.Pointer.Capture(Stage);
        e.Handled = true;

        if (_fingers.Count == 2)
        {
            _drag = Drag.Pinch;
            _swipe = 0;
        }
        else
        {
            _drag = Drag.None;
            _pressed = at;
            _secondTap = e.ClickCount % 2 == 0;
            _samples.Clear();
            Sample(e, at.X);
        }

        // What was still on its way is there at once: the next photo can be reached without waiting.
        Pose();
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        var finger = _fingers.FindIndex(f => ReferenceEquals(f.Pointer, e.Pointer));
        if (finger < 0)
            return;

        e.Handled = true;
        var before = _fingers[finger].At;
        var at = At(e);
        if (_drag == Drag.Pinch)
        {
            var (from, apart) = Between();
            _fingers[finger] = (e.Pointer, at);
            var (to, now) = Between();
            _view = Current.Zoom.Pinch(_view, now / Math.Max(apart, 1), from.X, from.Y, to.X, to.Y);
            Pose();
            return;
        }

        Sample(e, at.X);
        if (_drag == Drag.None)
        {
            var way = at - _pressed;
            if (Math.Max(Math.Abs(way.X), Math.Abs(way.Y)) <= Slop)
                return;

            _drag = Current.Zoom.Holds(_view, way.X, way.Y) ? Drag.Pan
                : Math.Abs(way.X) > Math.Abs(way.Y) ? Drag.Swipe
                : Drag.Ignored;
            // Counted from here on, so that it does not jump by the slop.
            _pressed = at;
            before = at;
        }

        _fingers[finger] = (e.Pointer, at);
        if (_drag == Drag.Pan)
            _view = Current.Zoom.Move(_view, at.X - before.X, at.Y - before.Y);
        else if (_drag == Drag.Swipe)
            _swipe = PhotoZoom.Swipe(at.X - _pressed.X, _index, _photos.Count);
        else
            return;
        Pose();
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_fingers.RemoveAll(f => ReferenceEquals(f.Pointer, e.Pointer)) == 0)
            return;

        e.Handled = true;
        if (_drag == Drag.Pinch)
        {
            // The finger that stays goes on moving the photo, but no longer changes to another one.
            _drag = _view.IsZoomed ? Drag.Pan : Drag.Ignored;
            ShowDetail();
        }
        else if (_drag == Drag.Swipe)
        {
            // A finger that stopped before letting go sends no more moves: without this its old speed would still count.
            var x = At(e).X;
            Sample(e, x);
            Settle(PhotoZoom.Land(x - _pressed.X, Velocity(), _index, _photos.Count, Stage.Bounds.Width));
        }
        else if (_drag == Drag.None && _secondTap)
        {
            var at = At(e);
            _view = Current.Zoom.Tap(_view, at.X, at.Y);
            Pose(TapDuration);
            ShowDetail();
        }
    }

    // Android took the finger away: that decides nothing.
    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_fingers.RemoveAll(f => ReferenceEquals(f.Pointer, e.Pointer)) == 0)
            return;

        if (_drag == Drag.Swipe)
            Settle(_index);
        _drag = Drag.Ignored;
    }

    private void Settle(int index)
    {
        var width = Stage.Bounds.Width + Gap;
        var left = Math.Abs((index - _index) * width + _swipe);
        var duration = PanelMotion.SettleTime(left, Velocity());
        _swipe = 0;
        if (index != _index)
            Show(index);
        Pose(duration);
    }

    private Point At(PointerEventArgs e)
    {
        var at = e.GetPosition(Stage);
        return new Point(at.X - Stage.Bounds.Width / 2, at.Y - Stage.Bounds.Height / 2);
    }

    private (Point Middle, double Apart) Between()
    {
        var (a, b) = (_fingers[0].At, _fingers[1].At);
        return ((a + b) / 2, Point.Distance(a, b));
    }

    private void Sample(PointerEventArgs e, double x)
    {
        _samples.Enqueue((e.Timestamp, x));
        while (e.Timestamp - _samples.Peek().Time > SpeedWindowMs)
            _samples.Dequeue();
    }

    private double Velocity()
    {
        if (_samples.Count < 2)
            return 0;

        var (first, last) = (_samples.Peek(), _samples.Last());
        return last.Time == first.Time ? 0 : (last.X - first.X) * 1000 / (last.Time - first.Time);
    }

    // ---- Buttons ---------------------------------------------------------------------------------

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private async void OnSaveClicked(object? sender, RoutedEventArgs e) =>
        await RunAsync(async photo => await MmsFileActions.SaveAsync(photo) ? "Mms_Saved" : "Mms_SaveFailed");

    private async void OnShareClicked(object? sender, RoutedEventArgs e) =>
        await RunAsync(photo => MmsFileActions.ShareAsync([photo]));

    /// <param name="action">Gives the text to show after it; null for none.</param>
    private async Task RunAsync(Func<MmsAttachment, Task<string?>> action)
    {
        if (_busy || !IsOpen)
            return;

        _busy = true;
        try
        {
            if (await action(_photos[_index]) is { } text)
                Toast.Show(LocalizationManager.Instance[text]);
        }
        catch (OperationCanceledException)
        {
            // The user backed out of choosing a place.
        }
        finally
        {
            _busy = false;
        }
    }

    // ---- One photo -------------------------------------------------------------------------------

    /// <summary>Draws one photo as large as it fits. Another photo in it costs a redraw, never a layout.</summary>
    private sealed class Page : Control
    {
        private static readonly IBrush Faint = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Colors.White, 0.4);
        private const double MissingSize = 64;

        private Bitmap? _photo;
        private Bitmap? _detail;
        private bool _missing;
        private CancellationTokenSource? _reading;
        private bool _readingDetail;
        private (Vector3D At, double Scale)? _posed;

        public Page()
        {
            IsHitTestVisible = false;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);
        }

        /// <summary>The photo's place in the message; -1 without one.</summary>
        public int Index { get; private set; } = -1;

        public PhotoZoom Zoom =>
            PhotoZoom.Fit(_photo?.PixelSize.Width ?? 0, _photo?.PixelSize.Height ?? 0, Bounds.Width, Bounds.Height);

        // The window is drawn mirrored in Persian; a photo is not.
        protected override bool BypassFlowDirectionPolicies => true;

        public async Task ShowAsync(int index, MmsAttachment photo, int pixels)
        {
            Clear();
            Index = index;
            var token = (_reading = new CancellationTokenSource()).Token;
            if (!MmsImages.TryGetCached(photo, pixels, out var read))
            {
                try
                {
                    read = await MmsImages.LoadAsync(photo, pixels, token);
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (token.IsCancellationRequested)
                return;

            _photo = read;
            _missing = read is null;
            InvalidateVisual();
        }

        public async Task ShowDetailAsync(MmsAttachment photo)
        {
            if (_readingDetail || _photo is null || _reading is not { } reading)
                return;

            _readingDetail = true;
            try
            {
                var detail = await MmsImages.LoadAsync(photo, MmsRows.MaxPixels, reading.Token);
                if (reading.IsCancellationRequested || !_readingDetail)
                    return;

                _detail = detail;
                InvalidateVisual();
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>The photo is off the screen's middle: it does not keep what only a close look needs.</summary>
        public void DropDetail()
        {
            _readingDetail = false;
            if (_detail is null)
                return;

            _detail = null;
            InvalidateVisual();
        }

        // The bitmaps belong to MmsImages, which the rows of the chat share: they are let go, not disposed.
        public void Clear()
        {
            _reading?.Cancel();
            _reading = null;
            _photo = null;
            _missing = false;
            _posed = null;
            Index = -1;
            DropDetail();
            InvalidateVisual();
        }

        /// <param name="duration">Zero puts it there at once and ends what was still moving.</param>
        public void Pose(Vector3D at, double scale, TimeSpan duration)
        {
            if (ElementComposition.GetElementVisual(this) is not { } visual)
                return;

            var from = _posed;
            _posed = (at, scale);
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.CenterPoint = new Vector3D(Bounds.Width / 2, Bounds.Height / 2, 0);
            visual.Translation = at;
            visual.Scale = new Vector3D(scale, scale, 1);
            // A page that has just got another photo comes from nowhere.
            if (duration == default || from is not { } start || start == _posed)
                return;

            Play(visual, "Translation", start.At, at, duration);
            Play(visual, "Scale", new Vector3D(start.Scale, start.Scale, 1), visual.Scale, duration);
        }

        private static void Play(CompositionVisual visual, string property, Vector3D from, Vector3D to, TimeSpan duration)
        {
            var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
            animation.InsertKeyFrame(0f, from);
            animation.InsertKeyFrame(1f, to, Decelerate);
            animation.Duration = duration;
            visual.StartAnimation(property, animation);
        }

        public override void Render(DrawingContext context)
        {
            if (_photo is not null)
            {
                var zoom = Zoom;
                var shown = _detail ?? _photo;
                context.DrawImage(shown, new Rect(shown.Size),
                    new Rect((Bounds.Width - zoom.Width) / 2, (Bounds.Height - zoom.Height) / 2, zoom.Width, zoom.Height));
            }
            else if (_missing && Application.Current?.FindResource("Icon.Photo") is Geometry icon)
            {
                var scale = MissingSize / 24;
                using (context.PushTransform(new Matrix(scale, 0, 0, scale, (Bounds.Width - MissingSize) / 2, (Bounds.Height - MissingSize) / 2)))
                    context.DrawGeometry(Faint, null, icon);
            }
        }
    }
}
