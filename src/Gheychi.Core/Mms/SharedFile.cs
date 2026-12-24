using System.Globalization;

namespace Gheychi.Core.Mms;

/// <summary>What another app is told about an attachment it opens or gets. Its name and type come from a stranger.</summary>
public static class SharedFile
{
    public const string UnknownType = "application/octet-stream";

    // A file name may take 255 bytes, and one letter up to four.
    private const int MaxNameLength = 60;
    private const int MaxExtensionLength = 10;

    // Programs, pages with scripts, certificates and network settings.
    private static readonly HashSet<string> RunningTypes = new(StringComparer.Ordinal)
    {
        "application/vnd.android.package-archive", "application/vnd.android.package-delta", "application/java-archive",
        "application/x-java-archive", "application/java-vm", "application/x-msdownload", "application/x-msdos-program",
        "application/x-executable", "application/x-elf", "application/x-sharedlib", "application/x-sh", "application/x-shellscript",
        "text/x-shellscript", "text/x-sh", "text/html", "application/xhtml+xml", "image/svg+xml", "multipart/related",
        "message/rfc822", "text/javascript", "application/javascript", "application/x-javascript", "application/x-pkcs12",
        "application/x-x509-ca-cert", "application/x-x509-user-cert", "application/x-x509-server-cert", "application/pkix-cert",
        "application/x-pem-file", "application/x-wifi-config"
    };

    private static readonly HashSet<string> RunningExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".apk", ".apks", ".apkm", ".xapk", ".aab", ".apex", ".dex", ".jar", ".so", ".sh", ".exe", ".msi", ".bat", ".cmd", ".com",
        ".scr", ".html", ".htm", ".xhtml", ".xht", ".mht", ".mhtml", ".svg", ".js", ".cer", ".crt", ".der", ".pem", ".p12", ".pfx"
    };

    /// <summary>True for a file that can install or run something: it is shared, never opened.</summary>
    /// <param name="name">As <see cref="NameOf"/> gives it.</param>
    public static bool MayRun(string contentType, string name) =>
        RunningTypes.Contains(TypeOf(contentType)) || RunningExtensions.Contains(Path.GetExtension(name));

    /// <summary>The bare type, in the spelling Android knows; <see cref="UnknownType"/> for one that says nothing.</summary>
    public static string TypeOf(string contentType)
    {
        var end = contentType.IndexOf(';');
        var type = (end < 0 ? contentType : contentType[..end]).Trim().ToLowerInvariant();
        return type is "image/jpg" or "image/pjpeg" ? "image/jpeg"
            : type.Length == 0 || type.Contains('*') || !type.Contains('/') ? UnknownType
            : type;
    }

    /// <summary>
    /// Whether an address another app gave may be read. The app can read its own files and the phone's messages, so whoever
    /// names one of those would make it send them.
    /// </summary>
    /// <param name="authority">With the user in front ("10@media"), as Android writes it for a second profile.</param>
    public static bool MayRead(string? scheme, string? authority, string ownPackage)
    {
        if (scheme != "content" || string.IsNullOrEmpty(authority))
            return false;

        authority = authority[(authority.LastIndexOf('@') + 1)..].ToLowerInvariant();
        return authority is not ("" or "mms" or "sms" or "mms-sms" or "telephony")
            && authority != ownPackage && !authority.StartsWith(ownPackage + ".", StringComparison.Ordinal);
    }

    /// <summary>
    /// False for the characters that only turn or hide a part of a name ("gpj.apk" can be made to read "kpa.jpg"). The two
    /// that belong to Persian words stay.
    /// </summary>
    internal static bool IsShown(char c) => c is '\u200c' or '\u200d'
        || CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Control or UnicodeCategory.Format);

    /// <summary>A name that is safe as a file's and shows its real extension.</summary>
    /// <param name="typeExtension">What the type is called at the end of a name, without the dot, for a name that has none.</param>
    public static string NameOf(string? name, string? typeExtension)
    {
        name ??= string.Empty;
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        name = string.Concat(name.Where(c => IsShown(c) && !"<>:\"|?*".Contains(c)));
        // Android takes "a.apk." and "a.apk " for a package too.
        name = name.Trim(' ', '.', '\u200c', '\u200d');

        var extension = Path.GetExtension(name);
        if (extension.Length is < 2 or > MaxExtensionLength || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
            extension = string.Empty;
        var stem = name[..^extension.Length];
        if (extension.Length == 0 && !string.IsNullOrEmpty(typeExtension))
            extension = "." + typeExtension;

        if (stem.Length > MaxNameLength)
            stem = stem[..(char.IsHighSurrogate(stem[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)];
        return (stem.Length == 0 ? "file" : stem) + extension;
    }
}
