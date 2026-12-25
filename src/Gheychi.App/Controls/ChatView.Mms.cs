using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Ui;
using Gheychi.App.ViewModels;
using Gheychi.Core.Mms;
using Gheychi.Core.Services;

namespace Gheychi.App.Controls;

// What a tap does on a photo, a file, a message that is not downloaded, and a contact's card.
public partial class ChatView
{
    /// <summary>How the marks of these parts start in the rows, see <see cref="PartOf"/>.</summary>
    internal const string MmsPart = "mms.";

    /// <summary>A photo was tapped: all photos of its message, and which one.</summary>
    public event Action<IReadOnlyList<MmsAttachment>, int>? PhotoRequested;

    /// <summary>The message of the row an element is in. A file's line has a context of its own.</summary>
    internal static ChatMessage? MessageOf(object? source)
    {
        for (var visual = source as Visual; visual is not null and not ChatList; visual = visual.GetVisualParent())
        {
            if (visual.DataContext is ChatMessage message)
                return message;
        }

        return null;
    }

    private async void OnMmsPartTapped(string part, ChatMessage message, TappedEventArgs e)
    {
        try
        {
            switch (part)
            {
                case "mms.photo" when e.Source is MmsPhoto photos:
                    var index = photos.PhotoAt(e.GetPosition(photos));
                    if (photos.FileAt(index) is { } unreadable)
                        Tell(await MmsFileActions.OpenAsync(unreadable));
                    else
                        PhotoRequested?.Invoke([.. message.Photos.Select(p => p.File)], index);
                    break;

                case "mms.line" when message.CanDownload:
                    var id = MmsRowId.ToStore(message.Id);
                    Tell(await Task.Run(() => MmsDownloads.Start(Platform.AppContext, id)));
                    break;

                case "mms.line" when (message.OnlyLine ?? (e.Source as Visual)?.DataContext as MmsLine) is { File: { } file }:
                    Tell(await MmsFileActions.OpenAsync(file));
                    break;

                case "mms.message" when await PickNumberAsync(message) is { } number:
                    ConversationRequested?.Invoke(number);
                    break;

                case "mms.call" when await PickNumberAsync(message) is { } number:
                    ProfileLauncher.Dial(PhoneNumberNormalizer.ToSendAddress(number));
                    break;

                case "mms.save" when message.Contact is { } contact:
                    if (!await MmsFileActions.SaveContactAsync(contact))
                        Toast.Show(LocalizationManager.Instance["Mms_SaveFailed"]);
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Tap on a multimedia message failed: {ex.GetType().Name}");
        }
    }

    private static void Tell(string? error)
    {
        if (error is not null)
            Toast.Show(LocalizationManager.Instance[error]);
    }

    private static async Task<string?> PickNumberAsync(ChatMessage message)
    {
        if (message.Contact is not { Numbers: { Count: > 0 } numbers } contact)
            return null;
        if (numbers.Count == 1)
            return numbers[0];

        var shown = numbers.Select(PhoneNumberNormalizer.FormatDisplay).ToArray();
        var picked = await Dialogs.ActionSheetAsync(contact.Name, LocalizationManager.Instance["Chat_Cancel"], null, shown);
        return Array.IndexOf(shown, picked) is >= 0 and var index ? numbers[index] : null;
    }
}
