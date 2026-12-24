using System.Globalization;
using System.Text;
using Gheychi.Core.Services;

namespace Gheychi.Core.Mms;

/// <summary>Which conversation a multimedia message belongs to, and the forms its texts have in the phone's store.</summary>
public static class MmsConversation
{
    /// <summary>What the store holds in place of the phone's own number, which the phone often does not know.</summary>
    public const string Self = "insert-address-token";

    /// <summary>The sender of a message that names none: a conversation has to be with someone.</summary>
    public const string UnknownSender = "Unknown";

    /// <summary>The phone compares each one with every address it knows; a stranger could list thousands.</summary>
    public const int MaxPeople = 100;

    // The text of a part is one value in the store. Beyond about a megabyte Android can neither write nor read such a row,
    // and one that cannot be read takes the whole conversation with it.
    private const int MaxInlineBytes = 100 * 1024;

    /// <summary>
    /// The chat lays out a whole message at once, and a few million characters take a phone's memory. More than
    /// <see cref="ToStore"/> leaves in the store as text, so only a message another app stored is ever cut.
    /// </summary>
    public const int MaxBodyChars = 120_000;

    private const int Utf8 = 106;

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// Everyone in the conversation of a received message but the phone itself, the sender first. Never empty.
    /// </summary>
    /// <param name="ownNumbers">As far as known. The only recipient of a message is the phone in any case, as in AOSP.</param>
    public static List<string> Participants(
        string? from, IReadOnlyCollection<string> to, IReadOnlyCollection<string> cc, IReadOnlyCollection<string> ownNumbers)
    {
        IEnumerable<string> others = to.Count + cc.Count == 1 ? [] : to.Concat(cc);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var people = new List<string>();
        if (IsSomeone(from) && seen.Add(KeyOf(from!)))
            people.Add(from!);

        seen.UnionWith(ownNumbers.Select(KeyOf));
        foreach (var address in others)
        {
            if (people.Count < MaxPeople && IsSomeone(address) && seen.Add(KeyOf(address)))
                people.Add(address);
        }

        return people.Count > 0 ? people : [UnknownSender];
    }

    private static bool IsSomeone(string? address) => !string.IsNullOrWhiteSpace(address) && address != Self;

    internal static string KeyOf(string address) => PhoneNumberNormalizer.ToLookupKey(address) is { Length: > 0 } key ? key : address;

    /// <summary>The address to download from. Some carriers leave the message's id off its end and expect it to be added.</summary>
    public static string Location(string location, string? transactionId, bool appendId) =>
        // An id can end in "=" itself, and is not added to an address that has it already.
        appendId && location.EndsWith('=') && !location.EndsWith("=" + transactionId, StringComparison.Ordinal) ? location + transactionId : location;

    /// <summary>The store keeps the UTF-8 octets of a subject or an address, each as one character; the charset beside it is 106.</summary>
    public static string SubjectToStore(string subject) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(subject));

    /// <param name="charset">The number in the column beside it; 0 when there is none.</param>
    public static string? SubjectFromStore(string? stored, int charset)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return null;
        // Not octets: an app stored the text itself.
        if (stored.Any(c => c > 0xFF))
            return stored;

        var octets = Encoding.Latin1.GetBytes(stored);
        if (charset is not (0 or Utf8))
            return MmsWellKnown.Decode(octets, MmsWellKnown.Charset(charset));

        try
        {
            return StrictUtf8.GetString(octets);
        }
        catch (DecoderFallbackException)
        {
            return stored;
        }
    }

    /// <summary>What the message says: its subject when it has one, then its text parts, each on its own line. Empty without text.</summary>
    public static string Body(string? subject, IEnumerable<string> texts) =>
        Cut(string.Join('\n', texts.Prepend(subject).Where(t => !string.IsNullOrWhiteSpace(t))), MaxBodyChars);

    public static string Cut(string text, int maxChars) =>
        text.Length <= maxChars ? text : string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars), "\u2026");

    /// <summary>
    /// The parts of one message as the store can hold them and the app reads them back. Text that is too long becomes a file,
    /// whether it is one part or many: all of it together is what the chat has to show.
    /// </summary>
    public static List<MmsPart> ToStore(IEnumerable<MmsPart> parts)
    {
        var textRoom = MaxInlineBytes;
        var stored = new List<MmsPart>();
        foreach (var part in parts)
        {
            // Some phones send a contact as plain text, and it would be shown as such.
            if (part.IsText && part.Data.AsSpan().StartsWith("BEGIN:VCARD"u8))
                stored.Add(part with { ContentType = "text/x-vcard" });
            else if ((part.IsText && part.Data.Length > textRoom) || (part.IsSmil && part.Data.Length > MaxInlineBytes))
                stored.Add(part with { ContentType = MmsWellKnown.AnyBytes, Name = part.Name ?? "text.txt" });
            else
            {
                stored.Add(part);
                if (part.IsText)
                    textRoom -= part.Data.Length;
            }
        }

        return stored;
    }
}

/// <summary>
/// The app's own note of a transfer it asked Android for. The store has no reliable place for it, and Android may never
/// answer: after a restart of the phone it has forgotten the request.
/// </summary>
/// <param name="StartedMs">On the clock that counts from the phone's start, which nobody can set.</param>
/// <param name="Boot">Which start of the phone that was.</param>
/// <param name="Failure">Why it failed: Android's code (1 to 13), the carrier's status (192 to 255) or an HTTP status; 0 while there is no answer.</param>
/// <param name="SubId">The SIM it was asked for with; -1 when none is known.</param>
public sealed record MmsTransfer(long StartedMs, int Boot, bool ByHand, int Failure = 0, int SubId = -1)
{
    public static readonly TimeSpan DownloadLimit = TimeSpan.FromMinutes(10);

    /// <summary>Android itself may wait half an hour for the network. Only after this is a message nobody answered for "unconfirmed".</summary>
    public static readonly TimeSpan SendLimit = TimeSpan.FromMinutes(40);

    public bool IsRunning(TimeSpan limit, long uptimeMs, int boot) =>
        Failure == 0 && Boot == boot && uptimeMs >= StartedMs && uptimeMs - StartedMs < limit.TotalMilliseconds;

    /// <param name="download">Null when none was ever started.</param>
    public static MmsDownloadState StateOf(MmsTransfer? download, long expiresAtMs, long nowMs, long uptimeMs, int boot)
    {
        if (download?.IsRunning(DownloadLimit, uptimeMs, boot) == true)
            return MmsDownloadState.Downloading;
        if (expiresAtMs > 0 && expiresAtMs <= nowMs)
            return MmsDownloadState.Expired;
        return download is null ? MmsDownloadState.Waiting : MmsDownloadState.Failed;
    }

    /// <summary>
    /// The SIM to try next for a message that came without one: each in turn, because with the wrong one the carrier does not
    /// give it. -1 without a SIM.
    /// </summary>
    public static int NextSim(IReadOnlyList<int> sims, int lastTried)
    {
        for (var i = 0; i < sims.Count - 1; i++)
        {
            if (sims[i] == lastTried)
                return sims[i + 1];
        }

        return sims.Count > 0 ? sims[0] : -1;
    }

    public string ToSetting() => string.Create(CultureInfo.InvariantCulture, $"{StartedMs}|{Boot}|{(ByHand ? 1 : 0)}|{Failure}|{SubId}");

    public static MmsTransfer? FromSetting(string? setting) =>
        setting?.Split('|') is [var started, var boot, var byHand, var failure, var sim]
        && long.TryParse(started, NumberStyles.Integer, CultureInfo.InvariantCulture, out var startedMs)
        && int.TryParse(boot, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bootCount)
        && int.TryParse(failure, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
        && int.TryParse(sim, NumberStyles.Integer, CultureInfo.InvariantCulture, out var subId)
            ? new MmsTransfer(startedMs, bootCount, byHand == "1", code, subId)
            : null;
}
