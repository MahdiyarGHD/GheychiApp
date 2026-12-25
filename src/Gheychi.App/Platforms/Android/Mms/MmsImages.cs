using System.Runtime.CompilerServices;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Avalonia;
using Avalonia.Platform;
using Gheychi.Core.Mms;
using AndroidBitmap = Android.Graphics.Bitmap;
using Bitmap = Avalonia.Media.Imaging.Bitmap;
using Matrix = Android.Graphics.Matrix;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>The photos of multimedia messages: read from the store off the UI thread, no larger than asked for, the newest kept.</summary>
internal static class MmsImages
{
    // About a dozen photos as large as the chat shows them.
    private const long CacheBytes = 32 << 20;

    private const int MaxMeasured = 2000;

    private static readonly global::Android.Net.Uri Parts = global::Android.Net.Uri.Parse("content://mms/part")!;

    // A fling asks for many at once, and each takes its size in memory a few times over while it is decoded.
    private static readonly SemaphoreSlim Slots = new(2);

    private static readonly object Gate = new();
    private static readonly Dictionary<(MmsAttachment Photo, int MaxPixels), Bitmap> Cache = [];
    private static readonly List<(MmsAttachment Photo, int MaxPixels)> Oldest = [];
    private static long _cached;

    private static readonly Dictionary<MmsAttachment, SizedPhoto> Measured = [];

    private static readonly ConditionalWeakTable<Bitmap, Weight> Weights = [];

    /// <summary>A photo's proportions and file size, for its row to have its height before the photo is decoded. Without a width it is no picture Android can read; null when it cannot be opened.</summary>
    public static SizedPhoto? Measure(MmsAttachment photo)
    {
        lock (Gate)
        {
            if (Measured.TryGetValue(photo, out var known))
                return known;
        }

        return Read(photo, file =>
        {
            var sizedFile = photo with { Size = Math.Max(0, file.StatSize) };
            if (Bounds(file) is not { OutWidth: > 0, OutHeight: > 0 } bounds)
                return new SizedPhoto(sizedFile, 0, 0);

            // From 5 on the picture lies on its side.
            var isTurned = Orientation(file) >= 5;
            var sized = new SizedPhoto(
                sizedFile,
                isTurned ? bounds.OutHeight : bounds.OutWidth,
                isTurned ? bounds.OutWidth : bounds.OutHeight);
            lock (Gate)
            {
                if (Measured.Count >= MaxMeasured)
                    Measured.Clear();
                Measured[photo] = sized;
            }

            return sized;
        });
    }

    /// <summary>The photo as it is meant to be seen, its longer side at most <paramref name="maxPixels"/>; null when it cannot be read.</summary>
    public static async Task<Bitmap?> LoadAsync(MmsAttachment photo, int maxPixels, CancellationToken token)
    {
        if (TryGetCached(photo, maxPixels, out var cached))
            return cached;

        await Slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Decode(photo, maxPixels, token), token).ConfigureAwait(false);
        }
        finally
        {
            Slots.Release();
        }
    }

    public static bool TryGetCached(MmsAttachment photo, int maxPixels, out Bitmap? bitmap)
    {
        var key = (photo, maxPixels);
        lock (Gate)
        {
            if (!Cache.TryGetValue(key, out bitmap))
                return false;

            Oldest.Remove(key);
            Oldest.Add(key);
            return true;
        }
    }

    private static Bitmap? Decode(MmsAttachment photo, int maxPixels, CancellationToken token) => Read(photo, file =>
    {
        if (Bounds(file) is not { OutWidth: > 0, OutHeight: > 0 } bounds)
            return null;

        token.ThrowIfCancellationRequested();
        var options = new BitmapFactory.Options
        {
            InSampleSize = MmsRows.SampleSize(Math.Max(bounds.OutWidth, bounds.OutHeight), maxPixels),
            InPreferredConfig = AndroidBitmap.Config.Argb8888
        };
        // A photo in the wide colours of a newer camera would look pale without this.
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            options.InPreferredColorSpace = ColorSpace.Get(ColorSpace.Named.Srgb!);

        // Each step gives the bitmap of the one before when there is nothing to do.
        AndroidBitmap? decoded = null, turned = null, shown = null;
        try
        {
            decoded = BitmapFactory.DecodeFileDescriptor(file.FileDescriptor, null, options);
            if (decoded is null)
                return null;

            token.ThrowIfCancellationRequested();
            var matrix = Upright(Orientation(file));
            var scale = (float)Math.Min(1, (double)maxPixels / Math.Max(decoded.Width, decoded.Height));
            matrix.PostScale(scale, scale);
            turned = AndroidBitmap.CreateBitmap(decoded, 0, 0, decoded.Width, decoded.Height, matrix, true);
            shown = turned.GetConfig()?.Equals(AndroidBitmap.Config.Argb8888) == true ? turned : turned.Copy(AndroidBitmap.Config.Argb8888!, false);
            return shown is null ? null : Keep((photo, maxPixels), ToAvalonia(shown));
        }
        finally
        {
            // The pixels are not the garbage collector's to count, and it would leave them for long.
            decoded?.Recycle();
            turned?.Recycle();
            shown?.Recycle();
        }
    });

    /// <summary>Null when the photo cannot be opened or read; only a cancellation is thrown.</summary>
    private static T? Read<T>(MmsAttachment photo, Func<ParcelFileDescriptor, T?> read) where T : class
    {
        try
        {
            var file = Platform.AppContext.ContentResolver?.OpenFileDescriptor(ContentUris.WithAppendedId(Parts, photo.PartId), "r");
            if (file is null)
                return null;

            try
            {
                return read(file);
            }
            finally
            {
                file.Close();
            }
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Among them Java's own OutOfMemoryError. Only the kind of error: its text can hold a file's name.
            global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Reading a photo failed: {ex.GetType().Name}");
            return null;
        }
    }

    private static BitmapFactory.Options Bounds(ParcelFileDescriptor file)
    {
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeFileDescriptor(file.FileDescriptor, null, bounds);
        return bounds;
    }

    // Of every format: BitmapFactory turns none, and many phones take their photos as HEIC.
    private static int Orientation(ParcelFileDescriptor file)
    {
        try
        {
            var exif = new ExifInterface(file.FileDescriptor!);
            return exif.GetAttributeInt(ExifInterface.TagOrientation, 1);
        }
        catch (Exception)
        {
            return 1;
        }
    }

    // The eight ways a camera can be held, 2, 4, 5 and 7 seen in a mirror.
    private static Matrix Upright(int orientation)
    {
        var matrix = new Matrix();
        matrix.SetRotate(orientation switch { 3 or 4 => 180, 5 or 6 => 90, 7 or 8 => 270, _ => 0 });
        if (orientation is 2 or 4 or 5 or 7)
            matrix.PostScale(-1, 1);
        return matrix;
    }

    private static Bitmap ToAvalonia(AndroidBitmap bitmap)
    {
        // Android's ARGB_8888 is red first in memory.
        var pixels = bitmap.LockPixels();
        try
        {
            return new Bitmap(global::Avalonia.Platform.PixelFormat.Rgba8888, AlphaFormat.Premul, pixels, new PixelSize(bitmap.Width, bitmap.Height), new Vector(96, 96), bitmap.RowBytes);
        }
        finally
        {
            bitmap.UnlockPixels();
        }
    }

    private static Bitmap Keep((MmsAttachment Photo, int MaxPixels) key, Bitmap bitmap)
    {
        Weights.Add(bitmap, new Weight(SizeOf(bitmap)));
        lock (Gate)
        {
            // One as large as the screen or larger is the viewer's, which holds it while it shows it.
            if (SizeOf(bitmap) > CacheBytes / 4 || !Cache.TryAdd(key, bitmap))
                return bitmap;

            Oldest.Add(key);
            _cached += SizeOf(bitmap);
            while (_cached > CacheBytes)
            {
                // Not disposed: a row may still show it.
                if (Cache.Remove(Oldest[0], out var dropped))
                    _cached -= SizeOf(dropped);
                Oldest.RemoveAt(0);
            }
        }

        return bitmap;
    }

    private static long SizeOf(Bitmap bitmap) => 4L * bitmap.PixelSize.Width * bitmap.PixelSize.Height;

    /// <summary>Tells the garbage collector what a picture really holds: to it a photo is a few bytes, and it would let dozens pile up.</summary>
    private sealed class Weight
    {
        private readonly long _bytes;

        public Weight(long bytes) => GC.AddMemoryPressure(_bytes = bytes);

        ~Weight() => GC.RemoveMemoryPressure(_bytes);
    }
}
