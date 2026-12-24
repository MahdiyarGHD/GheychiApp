using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Theming;
using Gheychi.Core.Mms;
using Gheychi.Core.Services;

namespace Gheychi.App.ViewModels;

/// <summary>One line of a multimedia message: a file with its size, or the message itself while it is not here.</summary>
/// <param name="File">What a tap opens; null when there is no file.</param>
public sealed record MmsLine(string IconKey, string Title, string Detail, string Note, MmsAttachment? File, bool IsOutgoing)
{
    private static readonly IBrush MutedIn = Palette.Brush("#8A8F98");

    public Geometry? Icon => Application.Current?.TryFindResource(IconKey, out var icon) == true ? icon as Geometry : null;
    public bool HasDetail => Detail.Length > 0;
    public bool HasNote => Note.Length > 0;
    public IBrush TextColor => IsOutgoing ? Palette.Accent(AccentRole.OnBubble) : ChatMessage.MessageTextColor;
    public IBrush MutedColor => IsOutgoing ? Palette.Accent(AccentRole.OnBubbleMuted) : MutedIn;
}

// What only a multimedia message or a contact has. An SMS that is a contact card is shown as one too.
public sealed partial class ChatMessage
{
    // A sender can put thousands of tiny files in a message.
    private const int MaxLines = 20;

    private string? _shownText;

    /// <summary>Null for an SMS.</summary>
    public MmsContent? Mms { get; init; }

    /// <summary>The contact this message is, shown as a card in place of its text; null for any other message.</summary>
    public ContactCard? Contact { get; init; }

    /// <summary>The name the contact's number has in the address book.</summary>
    public string? SavedName { get; init; }

    public IReadOnlyList<SizedPhoto> Photos { get; init; } = [];
    public IReadOnlyList<MmsLine> Lines { get; init; } = [];

    /// <summary>The text as it is laid out: a multimedia message's can be too long for that.</summary>
    public string ShownText => _shownText ??= Mms is null ? Body : MmsRows.Shown(Body);

    /// <summary>A multimedia message with only a text looks like any other.</summary>
    public bool ShowsAsMms => Photos.Count > 0 || Lines.Count > 0 || !ReferenceEquals(ShownText, Body);

    public bool HasPhotos => Photos.Count > 0;
    public bool HasLines => Lines.Count > 0;
    public bool HasText => Mms is not null && Body.Length > 0;

    /// <summary>A text under photos ends where they do.</summary>
    public double TextWidth => HasPhotos ? MmsRows.PhotoWidth : double.PositiveInfinity;

    /// <summary>What the held message shows: its text, the contact, or words for what it holds.</summary>
    public string MenuText =>
        // In one text with a Persian name a number needs a direction of its own, or its groups come out backwards.
        Contact is not null ? $"{ContactName}\n\u2066{ContactNumbers.Replace("\n", "\u2069\n\u2066")}\u2069".Trim()
        : Body.Length > 0 || Mms is null ? ShownText
        : MmsText.Describe(Mms);

    /// <summary>Also while it is on its way: the answer may never come, and only a request finds out that it is too late for it.</summary>
    public bool CanDownload => Mms?.State is MmsDownloadState.Waiting or MmsDownloadState.Failed or MmsDownloadState.Downloading;

    /// <summary>The line that a tap anywhere on the bubble is meant for; null when there is more than one thing to tap, or nothing.</summary>
    public MmsLine? OnlyLine => !HasPhotos && Lines is [var line] && (line.File is not null || CanDownload) ? line : null;

    /// <summary>The row that took this one's place in the list, see <see cref="Current"/>.</summary>
    public ChatMessage? ReplacedBy { private get; set; }

    /// <summary>
    /// This message as it is in the list now. A menu or a question may still be open for a row that a finished download has
    /// replaced since, often under another id.
    /// </summary>
    public ChatMessage Current => ReplacedBy?.Current ?? this;

    // ---- Contact --------------------------------------------------------------------------------

    public string ContactName => Contact?.Name ?? string.Empty;
    public bool HasContactName => ContactName.Length > 0;
    public string ContactNumbers => string.Join('\n', (Contact?.Numbers ?? []).Select(PhoneNumberNormalizer.FormatDisplay));
    public string ContactInitials => MmsRows.Initials(ContactName);
    public bool HasNoInitials => ContactInitials.Length == 0;
    public bool IsSavedContact => SavedName is not null;
    public string SavedAsText => SavedName is null ? string.Empty : string.Format(LocalizationManager.Instance["Contact_SavedAs"], SavedName);

    // ---- What the lines say ---------------------------------------------------------------------

    /// <param name="files">Everything attached that is not shown as a photo or a card.</param>
    public static IReadOnlyList<MmsLine> LinesOf(MmsContent mms, IReadOnlyList<MmsAttachment> files, bool isEmpty, bool isOutgoing, IDateFormattingService dates)
    {
        var texts = LocalizationManager.Instance;
        if (mms.State != MmsDownloadState.Complete)
        {
            var expiry = mms.State != MmsDownloadState.Expired && MmsRows.Expiry(mms.ExpiresAtMs) is { } at
                ? string.Format(texts["Mms_Expires"], dates.FormatThreadTime(at, DateTime.Now, CultureInfo.CurrentUICulture))
                : string.Empty;
            var state = mms.State switch
            {
                MmsDownloadState.Downloading => texts["Mms_Downloading"],
                MmsDownloadState.Failed => texts["Mms_DownloadFailed"],
                MmsDownloadState.Expired => texts["Mms_Expired"],
                _ => mms.Size > 0 ? string.Format(texts["Mms_TapToDownload"], SizeText(mms.Size)) : texts["Mms_TapToDownloadPlain"]
            };
            return [new("Icon.Download", texts["Mms_Message"], state, expiry, null, isOutgoing)];
        }

        // Without a word a bubble would be empty.
        if (isEmpty)
            return [new("Icon.File", texts["Mms_Message"], string.Empty, string.Empty, null, isOutgoing)];

        var lines = files.Take(MaxLines).Select(file => LineOf(file, isOutgoing)).ToList();
        if (files.Count > MaxLines)
            lines.Add(new("Icon.File", $"+{LocalizedNumbers.Number(files.Count - MaxLines)}", string.Empty, string.Empty, null, isOutgoing));
        return lines;
    }

    public static MmsLine LineOf(MmsAttachment file, bool isOutgoing)
    {
        var texts = LocalizationManager.Instance;
        var (icon, kind) = file.Kind switch
        {
            MmsAttachmentKind.Photo => ("Icon.Photo", "Mms_Photo"),
            MmsAttachmentKind.Video => ("Icon.Play", "Mms_Video"),
            MmsAttachmentKind.Audio => ("Icon.Audio", "Mms_Audio"),
            MmsAttachmentKind.Contact => ("Icon.File", "Mms_Contact"),
            _ => ("Icon.File", "Mms_File")
        };
        var name = MmsRows.FileName(file.Name);
        return new(icon, name.Length > 0 ? name : texts[kind],
            file.Size > 0 ? string.Format(texts["Mms_TapToOpen"], SizeText(file.Size)) : string.Empty, string.Empty, file, isOutgoing);
    }

    /// <summary>"84 KB" or "1.4 MB", in the language's own words and digits.</summary>
    public static string SizeText(long bytes)
    {
        var (number, isMegabytes) = MmsRows.Size(bytes);
        return string.Format(LocalizationManager.Instance[isMegabytes ? "Settings_Megabytes" : "Mms_Kilobytes"], LocalizedNumbers.Digits(number));
    }

    /// <summary>All of the message, as far as it is known.</summary>
    public long MmsBytes => Mms is not { } mms ? 0
        : mms.Size > 0 ? mms.Size
        : Photos.Sum(p => p.File.Size) + mms.Attachments.Where(a => a.Kind != MmsAttachmentKind.Photo).Sum(a => a.Size);
}
