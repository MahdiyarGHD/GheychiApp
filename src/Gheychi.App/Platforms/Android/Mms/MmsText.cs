using Gheychi.App.Localization;
using Gheychi.Core.Mms;

namespace Gheychi.App.Platforms.Android.Mms;

internal static class MmsText
{
    /// <summary>The words for a message without text, for previews and notifications: "Photo", "3 photos", the file's name, "Contact: name".</summary>
    public static string Describe(MmsContent content)
    {
        var texts = LocalizationManager.Instance;
        var items = content.Attachments;
        if (content.State != MmsDownloadState.Complete || items.Count == 0)
            return texts["Mms_Message"];
        if (items.Count > 1)
            return string.Format(texts[items.All(i => i.Kind == MmsAttachmentKind.Photo) ? "Mms_PhotoCount" : "Mms_ItemCount"], LocalizedNumbers.Number(items.Count));

        var item = items[0];
        return item.Kind switch
        {
            MmsAttachmentKind.Photo => texts["Mms_Photo"],
            MmsAttachmentKind.Video => texts["Mms_Video"],
            MmsAttachmentKind.Audio => texts["Mms_Audio"],
            MmsAttachmentKind.Contact when ContactCard.FromVCard(item.Text) is { Name.Length: > 0 } card => $"{texts["Mms_Contact"]}: {card.Name}",
            MmsAttachmentKind.Contact => texts["Mms_Contact"],
            _ => MmsRows.FileName(item.Name) is { Length: > 0 } name ? name : texts["Mms_File"]
        };
    }
}
