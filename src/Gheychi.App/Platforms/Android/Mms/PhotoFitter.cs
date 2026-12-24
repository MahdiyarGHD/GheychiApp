using System.Collections.Concurrent;
using Android.Graphics;
using Android.Media;
using Gheychi.Core.Mms;
using Path = System.IO.Path;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>
/// Makes photos small enough to send. Each is drawn anew and written as JPEG, also one that is small already: nothing its camera
/// noted, such as the place, goes with it. Off the main thread.
/// </summary>
internal static class PhotoFitter
{
    /// <summary>More than any phone shows of a photo in a message, and what a small phone has the memory for.</summary>
    private const int MaxLongSide = 2560;

    // Below it the blocks of JPEG show.
    private const int MinQuality = 60;

    private static readonly int[] LongSides = [MaxLongSide, 2048, 1600, 1280, MmsFit.MinPhotoLongSide, 800, 640, 480, 320];
    private static readonly int[] Qualities = [92, 85, 75, 68];

    // By path, which has a name no other file ever gets. Asked for whenever the attachments or the SIM change.
    private static readonly ConcurrentDictionary<string, long> Smallest = new();

    /// <summary>Bytes the photo takes at the smallest useful size, see <see cref="MmsFit.MinPhotoLongSide"/>; 0 for one that cannot be read.</summary>
    public static long SmallestSize(string path)
    {
        if (Smallest.TryGetValue(path, out var known))
            return known;

        var size = Read(path, MmsFit.MinPhotoLongSide, photo => (long)photo.At(MmsFit.MinPhotoLongSide, MinQuality).Length);
        if (size > 0)
            Smallest[path] = size;
        return size;
    }

    /// <summary>The largest size and then the best quality that fit; null when none does or the photo cannot be read.</summary>
    public static byte[]? Fit(string path, int budget) => Read(path, MaxLongSide, photo =>
    {
        var room = budget;
        foreach (var side in LongSides.Where(side => side < photo.LongSide).Prepend(Math.Min(photo.LongSide, MaxLongSide)).Distinct())
        {
            var fitting = photo.At(side, MinQuality);
            if (fitting.Length > room)
                continue;

            // Beyond what the photo took before, more bytes do not make it better.
            room = (int)Math.Min(room, Math.Max(fitting.Length, new FileInfo(path).Length));
            foreach (var quality in Qualities)
            {
                var better = photo.At(side, quality);
                if (better.Length <= room)
                    return better;
            }

            return fitting;
        }

        return null;
    });

    /// <summary>A small picture of the photo as JPEG; null when it cannot be read.</summary>
    public static byte[]? Thumbnail(string path, int longSide) => Read(path, longSide, photo => photo.At(longSide, 85));

    /// <summary>What the file is, whatever it was called; null when Android cannot read it as a picture.</summary>
    public static string? TypeOf(string path)
    {
        var bounds = Bounds(path);
        return bounds is { OutWidth: > 0, OutHeight: > 0 } ? bounds.OutMimeType : null;
    }

    private static T? Read<T>(string path, int pixels, Func<Photo, T?> use)
    {
        try
        {
            var bounds = Bounds(path);
            var longSide = Math.Max(bounds.OutWidth, bounds.OutHeight);
            if (longSide <= 0)
                return default;

            // Never the whole of a large one: 200 megapixels take 800 MB. With no memory for this much, half of it may do.
            for (var sample = MmsRows.SampleSize(longSide, pixels); ; sample *= 2)
            {
                try
                {
                    using var photo = new Photo(path, sample);
                    return use(photo);
                }
                catch (Exception ex) when (ex is Java.Lang.OutOfMemoryError or OutOfMemoryException && longSide / (sample * 2) >= LongSides[^1])
                {
                }
            }
        }
        catch (Exception ex)
        {
            // Only the kind of error: its text can hold a file's name.
            global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Reading a photo to send failed: {ex.GetType().Name}");
            return default;
        }
    }

    private static BitmapFactory.Options Bounds(string path)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeFile(path, bounds);
        return bounds;
    }

    /// <summary>A photo in memory, to be drawn in any size up to its own.</summary>
    private sealed class Photo : IDisposable
    {
        private readonly Bitmap _decoded;
        private readonly int _orientation;
        private Bitmap? _drawn;

        public Photo(string path, int sample)
        {
            var options = new BitmapFactory.Options { InSampleSize = sample, InPreferredConfig = Bitmap.Config.Argb8888 };
            // The colours of a newer camera would come out pale where nobody asks for its colour space.
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                options.InPreferredColorSpace = ColorSpace.Get(ColorSpace.Named.Srgb!);
            _decoded = BitmapFactory.DecodeFile(path, options) ?? throw new IOException();
            _orientation = Orientation(path);
        }

        public int LongSide => Math.Max(_decoded.Width, _decoded.Height);

        public byte[] At(int longSide, int quality)
        {
            longSide = Math.Min(longSide, LongSide);
            if (_drawn is null || Math.Max(_drawn.Width, _drawn.Height) != longSide)
            {
                _drawn?.Recycle();
                _drawn = null;
                _drawn = Draw(longSide);
            }

            using var jpeg = new MemoryStream();
            if (!_drawn.Compress(Bitmap.CompressFormat.Jpeg!, quality, jpeg))
                throw new IOException();
            return jpeg.ToArray();
        }

        private Bitmap Draw(int longSide)
        {
            using var matrix = new Matrix();
            // The eight ways a camera can be held, 2, 4, 5 and 7 seen in a mirror.
            matrix.SetRotate(_orientation switch { 3 or 4 => 180, 5 or 6 => 90, 7 or 8 => 270, _ => 0 });
            if (_orientation is 2 or 4 or 5 or 7)
                matrix.PostScale(-1, 1);
            var scale = (float)longSide / LongSide;
            matrix.PostScale(scale, scale);
            // Turning moves it out of the picture.
            using var place = new RectF(0, 0, _decoded.Width, _decoded.Height);
            matrix.MapRect(place);
            matrix.PostTranslate(-place.Left, -place.Top);

            var drawn = Bitmap.CreateBitmap(
                Math.Max(1, (int)Math.Round(place.Width())), Math.Max(1, (int)Math.Round(place.Height())), Bitmap.Config.Argb8888!);
            // JPEG has no transparency, and would make it black.
            drawn.EraseColor(Color.White);
            using var canvas = new Canvas(drawn);
            using var paint = new Paint(PaintFlags.FilterBitmap);
            canvas.DrawBitmap(_decoded, matrix, paint);
            return drawn;
        }

        // Of every format: BitmapFactory turns none, and many phones take their photos as HEIC.
        private static int Orientation(string path)
        {
            try
            {
                using var exif = new ExifInterface(path);
                return exif.GetAttributeInt(ExifInterface.TagOrientation, 1);
            }
            catch (Exception)
            {
                return 1;
            }
        }

        // The pixels are not the garbage collector's to count, and it would leave them for long.
        public void Dispose()
        {
            _drawn?.Recycle();
            _decoded.Recycle();
        }
    }
}
