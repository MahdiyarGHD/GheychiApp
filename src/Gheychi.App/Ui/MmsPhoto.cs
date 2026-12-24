using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Automation.Peers;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Theming;
using Gheychi.App.ViewModels;
using Gheychi.Core.Mms;

namespace Gheychi.App.Ui;

/// <summary>
/// The photos of one message, drawn by one control: its size follows from the photos' own, so nothing moves when a picture
/// arrives. Rows are reused as the list scrolls, so new photos first drop the old ones and stop their loading.
/// </summary>
public sealed class MmsPhoto : Control
{
    private const double Corner = 10;
    private const double IconSize = 24;
    private const double WordsMargin = 8;

    private static readonly IBrush Empty = Palette.Accent(AccentRole.Soft);
    private static readonly IBrush Glyph = Palette.Accent(AccentRole.Text);
    private static readonly IBrush MoreShade = Palette.Brush("#80000000");
    private static readonly IBrush MoreText = Palette.Brush("#FFFFFF");

    public static readonly StyledProperty<IReadOnlyList<SizedPhoto>?> PhotosProperty =
        AvaloniaProperty.Register<MmsPhoto, IReadOnlyList<SizedPhoto>?>(nameof(Photos));

    private readonly Bitmap?[] _bitmaps = new Bitmap?[MmsRows.MaxTiles];
    // What stands in the place of the photos that turned out to be unreadable: their row keeps the height it has.
    private readonly MmsLine?[] _files = new MmsLine?[MmsRows.MaxTiles];
    private MmsTile[] _tiles = [];
    private CancellationTokenSource? _loading;

    static MmsPhoto() => AffectsMeasure<MmsPhoto>(PhotosProperty);

    public IReadOnlyList<SizedPhoto>? Photos
    {
        get => GetValue(PhotosProperty);
        set => SetValue(PhotosProperty, value);
    }

    /// <summary>The number of the photo at a point of this control.</summary>
    public int PhotoAt(Point point) =>
        Math.Max(0, Array.FindIndex(_tiles, t => Place(t).Inflate(2).Contains(point)));

    /// <summary>The file a tile shows because its photo cannot be read; null for any other. Under "+n" there are more photos to see.</summary>
    public MmsAttachment? FileAt(int index) => HidesMore(index) ? null : _files[index]?.File;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    // Under a right-to-left page a control is drawn mirrored, and a photo in it would be too. The order of the tiles is
    // turned here instead.
    protected override bool BypassFlowDirectionPolicies => true;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PhotosProperty)
        {
            Load();
            ControlAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, null, null);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Load();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Drop();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Photos is not { Count: > 0 } photos)
            return default;

        var width = Math.Min(MmsRows.PhotoWidth, availableSize.Width);
        _tiles = MmsRows.Tiles(photos.Count, photos[0].Width, photos[0].Height, width);
        return new Size(width, _tiles[^1].Y + _tiles[^1].Height);
    }

    public override void Render(DrawingContext context)
    {
        if (Photos is not { Count: > 0 } photos)
            return;

        for (var i = 0; i < _tiles.Length && i < photos.Count; i++)
        {
            var place = Place(_tiles[i]);
            using var corners = context.PushClip(new RoundedRect(place, Corner));
            if (_bitmaps[i] is { } bitmap)
            {
                // Filled, and what does not fit cut off evenly.
                var size = bitmap.Size;
                var scale = Math.Max(place.Width / size.Width, place.Height / size.Height);
                var shown = new Size(place.Width / scale, place.Height / scale);
                context.DrawImage(bitmap, new Rect(size).CenterRect(new Rect(shown)), place);
            }
            else
            {
                context.FillRectangle(Empty, place);
                if (HidesMore(i))
                {
                    // "+n" stands in the middle.
                }
                else if (_files[i] is { } file)
                    DrawFile(context, place, file);
                else
                    DrawIcon(context, "Icon.Photo", place.Center);
            }

            if (HidesMore(i))
            {
                context.FillRectangle(MoreShade, place);
                var text = new FormattedText($"+{LocalizedNumbers.Number(photos.Count - _tiles.Length)}", CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface(AppFonts.Bold), 22, MoreText);
                context.DrawText(text, place.Center - new Point(text.Width / 2, text.Height / 2));
            }
        }
    }

    private bool HidesMore(int index) => index == MmsRows.MaxTiles - 1 && Photos?.Count > MmsRows.MaxTiles;

    private void DrawIcon(DrawingContext context, string key, Point center)
    {
        if (!this.TryFindResource(key, out var icon) || icon is not Geometry geometry)
            return;

        using var middle = context.PushTransform(Matrix.CreateTranslation(center.X - IconSize / 2, center.Y - IconSize / 2));
        context.DrawGeometry(Glyph, null, geometry);
    }

    private void DrawFile(DrawingContext context, Rect place, MmsLine file)
    {
        var name = Words(file.Title, TextScale.Body, place);
        var detail = Words(file.Detail, TextScale.Meta, place);
        var top = place.Center.Y - (IconSize + 4 + name.Height + detail.Height) / 2;
        DrawIcon(context, "Icon.File", new Point(place.Center.X, top + IconSize / 2));
        context.DrawText(name, new Point(place.X + WordsMargin, top + IconSize + 4));
        context.DrawText(detail, new Point(place.X + WordsMargin, top + IconSize + 4 + name.Height));
    }

    private FormattedText Words(string text, double size, Rect place) =>
        new(text, CultureInfo.InvariantCulture, TextDirection.Detect(text) ?? FlowDirection, new Typeface(AppFonts.Regular), size, Glyph)
        {
            MaxTextWidth = Math.Max(1, place.Width - 2 * WordsMargin),
            MaxLineCount = size == TextScale.Body && place.Height < MmsRows.PhotoWidth / 2 ? 1 : 2,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center
        };

    private Rect Place(MmsTile tile) => new(
        FlowDirection == FlowDirection.RightToLeft ? Bounds.Width - tile.X - tile.Width : tile.X, tile.Y, tile.Width, tile.Height);

    private void Drop()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
        Array.Clear(_bitmaps);
        Array.Clear(_files);
    }

    private void Load()
    {
        Drop();
        if (Photos is not { Count: > 0 } photos || TopLevel.GetTopLevel(this) is not { } window)
            return;

        // As large as the widest message shows them: in a narrower row they are only drawn smaller.
        var tiles = MmsRows.Tiles(photos.Count, photos[0].Width, photos[0].Height, MmsRows.PhotoWidth);
        for (var i = 0; i < tiles.Length; i++)
        {
            var pixels = MmsRows.PixelsFor(photos[i].Width, photos[i].Height, tiles[i], window.RenderScaling);
            if (MmsImages.TryGetCached(photos[i].File, pixels, out var bitmap))
                _bitmaps[i] = bitmap;
            else
                _ = LoadAsync(i, photos[i].File, pixels, (_loading ??= new()).Token);
        }

        InvalidateVisual();
    }

    private async Task LoadAsync(int index, MmsAttachment photo, int pixels, CancellationToken token)
    {
        try
        {
            var bitmap = await MmsImages.LoadAsync(photo, pixels, token);
            if (token.IsCancellationRequested)
                return;

            _bitmaps[index] = bitmap;
            if (bitmap is null)
                _files[index] = ChatMessage.LineOf(photo, isOutgoing: false);
            InvalidateVisual();
        }
        catch (OperationCanceledException)
        {
        }
    }

    // It draws itself: without this a screen reader would find nothing here.
    private sealed class Peer(MmsPhoto owner) : ImageAutomationPeer(owner)
    {
        protected override string? GetNameCore() => owner.Photos?.Count switch
        {
            null or 0 => null,
            1 => LocalizationManager.Instance["Mms_Photo"],
            var count => string.Format(LocalizationManager.Instance["Mms_PhotoCount"], LocalizedNumbers.Number(count.Value))
        };
    }
}
