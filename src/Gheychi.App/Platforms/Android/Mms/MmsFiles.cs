using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Gheychi.Core.Mms;
using AndroidUri = global::Android.Net.Uri;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>
/// The files messages travel in between the app and Android's MMS service. Every request has a name of its own that says
/// nothing about the message: the service may keep the right to read an old one.
/// </summary>
internal static class MmsFiles
{
    // As in Resources/xml/file_paths.xml.
    private const string Folder = "mms_transfer";

    // Far longer than Android takes to answer. A request that is still waiting must find its file.
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(1);

    public static AndroidUri UriOf(Context context, string path) =>
        AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + AppFileProvider.AuthoritySuffix, new Java.IO.File(path))!;

    /// <summary>A place for the message at <paramref name="location"/>, which tells later what was downloaded into it.</summary>
    public static string NewDownload(Context context, string location) => NewPath(context, DownloadPrefix(location));

    /// <summary>What was downloaded from <paramref name="location"/> and never stored, because the app ended in between.</summary>
    public static string[] DownloadsOf(Context context, string location) =>
        Directory.GetFiles(FolderOf(context), DownloadPrefix(location) + "*");

    public static string WriteOutgoing(Context context, byte[] pdu)
    {
        var path = NewPath(context, "out-");
        File.WriteAllBytes(path, pdu);
        return path;
    }

    public static string PathOf(Context context, string name) => Path.Combine(FolderOf(context), Path.GetFileName(name));

    /// <summary>Null for a file that is missing, empty, too large to be a message, or not a downloaded message.</summary>
    public static MmsRetrieved? ReadDownload(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length is > 0 and <= MmsPdu.MaxPduBytes
            ? MmsPdu.Decode(File.ReadAllBytes(path), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) as MmsRetrieved
            : null;
    }

    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // DeleteOld takes it later.
        }
    }

    /// <summary>Removes what no answer ever came for.</summary>
    public static void DeleteOld(Context context)
    {
        foreach (var path in Directory.GetFiles(FolderOf(context)))
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > KeepFor)
                Delete(path);
        }
    }

    private static string NewPath(Context context, string prefix) => Path.Combine(FolderOf(context), prefix + Guid.NewGuid().ToString("N"));

    private static string DownloadPrefix(string location) =>
        "in-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(location)).AsSpan(0, 8)) + "-";

    private static string FolderOf(Context context) =>
        Directory.CreateDirectory(Path.Combine(context.CacheDir!.AbsolutePath, Folder)).FullName;
}
