using System.Text;

namespace Gheychi.Core.Mms;

/// <summary>The numbers WSP (WAP-230) gives to content types, and IANA to charsets.</summary>
internal static class MmsWellKnown
{
    public const string AnyBytes = "application/octet-stream";

    /// <summary>By their assigned number.</summary>
    private static readonly string[] ContentTypes =
    [
        "*/*", "text/*", "text/html", "text/plain", "text/x-hdml", "text/x-ttml", "text/x-vcalendar", "text/x-vcard",
        "text/vnd.wap.wml", "text/vnd.wap.wmlscript", "text/vnd.wap.wta-event", "multipart/*", "multipart/mixed",
        "multipart/form-data", "multipart/byteranges", "multipart/alternative",
        // 0x10
        "application/*", "application/java-vm", "application/x-www-form-urlencoded", "application/x-hdmlc",
        "application/vnd.wap.wmlc", "application/vnd.wap.wmlscriptc", "application/vnd.wap.wta-eventc",
        "application/vnd.wap.uaprof", "application/vnd.wap.wtls-ca-certificate", "application/vnd.wap.wtls-user-certificate",
        "application/x-x509-ca-cert", "application/x-x509-user-cert", "image/*", "image/gif", "image/jpeg", "image/tiff",
        // 0x20
        "image/png", "image/vnd.wap.wbmp", "application/vnd.wap.multipart.*", "application/vnd.wap.multipart.mixed",
        "application/vnd.wap.multipart.form-data", "application/vnd.wap.multipart.byteranges",
        "application/vnd.wap.multipart.alternative", "application/xml", "text/xml", "application/vnd.wap.wbxml",
        "application/x-x968-cross-cert", "application/x-x968-ca-cert", "application/x-x968-user-cert", "text/vnd.wap.si",
        "application/vnd.wap.sic", "text/vnd.wap.sl",
        // 0x30
        "application/vnd.wap.slc", "text/vnd.wap.co", "application/vnd.wap.coc", "application/vnd.wap.multipart.related",
        "application/vnd.wap.sia", "text/vnd.wap.connectivity-xml", "application/vnd.wap.connectivity-wbxml",
        "application/pkcs7-mime", "application/vnd.wap.hashed-certificate", "application/vnd.wap.signed-certificate",
        "application/vnd.wap.cert-response", "application/xhtml+xml", "application/wml+xml", "text/css",
        "application/vnd.wap.mms-message", "application/vnd.wap.rollover-certificate",
        // 0x40
        "application/vnd.wap.locc+wbxml", "application/vnd.wap.loc+xml", "application/vnd.syncml.dm+wbxml",
        "application/vnd.syncml.dm+xml", "application/vnd.syncml.notification", "application/vnd.wap.xhtml+xml",
        "application/vnd.wv.csp.cir", "application/vnd.oma.dd+xml", "application/vnd.oma.drm.message",
        "application/vnd.oma.drm.content", "application/vnd.oma.drm.rights+xml", "application/vnd.oma.drm.rights+wbxml",
        "application/vnd.wv.csp+xml", "application/vnd.wv.csp+wbxml", "application/vnd.syncml.ds.notification", "audio/*",
        // 0x50
        "video/*", "application/vnd.oma.dd2+xml", "application/mikey"
    ];

    public static string ContentType(long number) => number < ContentTypes.Length ? ContentTypes[number] : AnyBytes;

    /// <summary>-1 for a type that has to be written out.</summary>
    public static int NumberOf(string contentType) => Array.IndexOf(ContentTypes, contentType);

    /// <summary>Null for any charset, and for one that is not among those phones use.</summary>
    public static string? Charset(long mibEnum) => mibEnum switch
    {
        3 => "us-ascii",
        >= 4 and <= 12 => $"iso-8859-{mibEnum - 3}",
        106 => "utf-8",
        1000 or 1015 => "utf-16",
        1013 => "utf-16be",
        1014 => "utf-16le",
        >= 2250 and <= 2258 => $"windows-{mibEnum - 1000}",
        _ => null
    };

    public static string Decode(ReadOnlySpan<byte> bytes, string? charset)
    {
        var encoding = EncodingOf(charset);
        if (encoding is UnicodeEncoding)
        {
            if (bytes is [0xFF, 0xFE, ..])
                encoding = Encoding.Unicode;
            // The octet that ends a text is not half a character of it.
            bytes = bytes[..(bytes.Length & ~1)];
        }

        return encoding.GetString(bytes).TrimStart('\uFEFF').TrimEnd('\0');
    }

    /// <summary>Text that is UTF-8 already stays as it is, damaged octets included, but for its byte order mark.</summary>
    public static byte[] ToUtf8(ReadOnlySpan<byte> bytes, string? charset)
    {
        if (EncodingOf(charset) is not UTF8Encoding)
            return Encoding.UTF8.GetBytes(Decode(bytes, charset));

        var mark = Encoding.UTF8.Preamble;
        return (bytes.StartsWith(mark) ? bytes[mark.Length..] : bytes).ToArray();
    }

    private static Encoding EncodingOf(string? charset)
    {
        switch (charset?.ToLowerInvariant())
        {
            // UTF-8 contains ASCII.
            case null or "us-ascii":
                return Encoding.UTF8;
            // Big-endian unless a byte order mark says otherwise (RFC 2781); .NET's "utf-16" is the opposite.
            case "utf-16" or "iso-10646-ucs-2":
                return Encoding.BigEndianUnicode;
        }

        try
        {
            return Encoding.GetEncoding(charset);
        }
        // Not supported is .NET's answer to utf-7, which it knows and refuses.
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }
}
