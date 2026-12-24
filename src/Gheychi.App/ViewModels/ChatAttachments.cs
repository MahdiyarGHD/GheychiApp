using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using Android.Provider;
using Android.Webkit;
using Avalonia.Media.Imaging;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.Core.Mms;
using Gheychi.Core.Scheduling;
using Gheychi.Core.Services;
using AndroidUri = global::Android.Net.Uri;

namespace Gheychi.App.ViewModels;

/// <summary>One attachment above the message box.</summary>
/// <param name="Bytes">What <see cref="OutgoingPlan"/> counts it with.</param>
/// <param name="Thumbnail">Of a photo; null for everything else.</param>
/// <param name="SmsParts">How many SMS a contact is charged as when it goes as one; 0 for everything else.</param>
internal sealed record AttachmentTile(AttachmentItem Item, long Bytes, Bitmap? Thumbnail, int SmsParts = 0)
{
    public string Name => MmsRows.FileName(Item.Name);
    public MmsAttachmentKind Kind => Item.Kind;
    public string SizeText => ChatMessage.SizeText(Item.Size);
}

/// <summary>
/// What is attached in one open chat. Everything is copied into a private folder at once. Whoever has the folder's id owns it: first
/// this and the draft, then a waiting message or the outbox. For the UI thread; the work itself is done off it.
/// </summary>
internal sealed class ChatAttachments : INotifyPropertyChanged
{
    // Far above any camera's. Everything but photos has the carrier's limit.
    private const long MaxPhotoBytes = 200L << 20;
    private const long MaxContactsBytes = 8 << 20;
    private const int ThumbnailPixels = 320;

    private readonly SemaphoreSlim _turn = new(1);
    private AttachmentFolder? _folder;
    private MmsLimits _limits = new();
    private int _subId = -1;
    private int _people = 1;
    private int _working;
    private string? _text;
    private string _summary = string.Empty;
    private string? _notice;
    private bool _sendsMms;
    private long? _sendAtMillis;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<AttachmentTile> Tiles { get; } = [];

    public bool HasItems => Tiles.Count > 0;

    /// <summary>How many more can be attached.</summary>
    public int Room => Math.Max(0, MmsFit.MaxItems - Tiles.Count);

    /// <summary>Something is being copied or prepared for sending: nothing can be sent now.</summary>
    public bool IsBusy => _working > 0;

    /// <summary>It is on its way to the outbox, which removes the draft.</summary>
    public bool IsSending { get; private set; }

    /// <summary>"3 items, 2 MMS", or why it cannot go. SMS are counted as they are charged.</summary>
    public string Summary => _summary;

    /// <summary>Why it cannot go out with this SIM to these people, to say before it is held or scheduled; null when it can.</summary>
    public string? Notice => _notice;

    /// <summary>Whether any of it goes by MMS, the text alone in a group included.</summary>
    public bool SendsMms => _sendsMms;

    /// <summary>For the draft and the waiting message; null without attachments.</summary>
    public string? FolderId => HasItems ? _folder?.Id : null;

    /// <summary>The time the user chose for this message; null to send it at once.</summary>
    public long? SendAtMillis
    {
        get => _sendAtMillis;
        set => Set(ref _sendAtMillis, value, nameof(SendAtMillis));
    }

    /// <summary>The message box's text. It takes room in the first message, and goes as an SMS of its own before contacts.</summary>
    public string? Text
    {
        get => _text;
        set
        {
            _text = value;
            Update();
        }
    }

    /// <summary>The SIM and the number of people of the conversation, when it opens and when the SIM is changed.</summary>
    public async Task SetTargetAsync(int subId, int people)
    {
        (_subId, _people) = (subId, people);
        Update();
        var limits = await Task.Run(() => MmsOutbox.LimitsFor(Platform.AppContext, subId));
        if (_subId != subId)
            return;

        _limits = limits;
        Update();
    }

    /// <summary>What <see cref="AttachmentPicker"/> gave. Returns what to tell the user when some of it was not attached.</summary>
    public Task<string?> AddAsync(PickedAttachments picked) => AddAsync((folder, room) =>
    {
        if (picked.Photo is { } photo)
        {
            try
            {
                using var file = File.OpenRead(photo);
                return Copy(folder, file, "photo.jpg", "image/jpeg", room);
            }
            finally
            {
                MmsFiles.Delete(photo);
            }
        }

        return picked.Source == AttachmentSource.Contact
            ? AddContacts(folder, picked.Uris.Select(ReadContact).ToList(), room)
            : Copy(folder, picked.Uris, room);
    });

    /// <summary>What another app shared. Returns what to tell the user when some of it was not attached.</summary>
    public Task<string?> AddAsync(IReadOnlyList<AndroidUri> uris) => AddAsync((folder, room) => Copy(folder, uris, room));

    public Task<string?> AddContactAsync(ContactCard card) => AddAsync((folder, room) => AddContacts(folder, [card], room));

    public void Remove(AttachmentTile tile) => _ = RemoveAsync(tile);

    /// <summary>Ends when the draft may be saved again. False when it is still attached.</summary>
    public async Task<bool> RemoveAsync(AttachmentTile tile)
    {
        var index = Tiles.IndexOf(tile);
        // While it is being sent or saved elsewhere the folder has to stay as it is.
        if (IsBusy || index < 0 || _folder is not { } folder)
            return false;

        Tiles.RemoveAt(index);
        // Busy until it is off the disk: what is in the folder is what is sent.
        await BeginAsync();
        try
        {
            await Task.Run(() => Quietly(() => folder.Remove(tile.Item)));
            // The disk is full: it would go out unseen.
            if (_folder != folder || !folder.Items.Contains(tile.Item))
                return true;

            Tiles.Insert(Math.Min(index, Tiles.Count), tile);
            return false;
        }
        finally
        {
            End();
        }
    }

    /// <summary>Shows a draft's attachments. False when they are gone.</summary>
    public async Task<bool> LoadAsync(string folderId)
    {
        await BeginAsync();
        try
        {
            return await AdoptAsync(folderId);
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Takes over what undone messages had, and returns those it worked for. The draft is to be saved right after it with their texts,
    /// and then <see cref="PendingSends.Release"/> called with them; any other is left in the conversation as failed.
    /// They may be more than can be attached by hand; none is dropped.
    /// </summary>
    public async Task<IReadOnlyList<ScheduledMessage>> TakeBackAsync(IReadOnlyList<ScheduledMessage> messages)
    {
        await BeginAsync();
        try
        {
            var taken = new List<ScheduledMessage>();
            foreach (var message in messages)
            {
                if (message.Attachments is not { } id || await AdoptAsync(id))
                    taken.Add(message);
                else
                    _ = MmsOutbox.LeaveFailedAsync(message);
            }

            return taken;
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// Sends the text and what is attached. When it is accepted the attachments are gone from here and the text is to be cleared;
    /// otherwise nothing changed, and the outcome says why. Null while <see cref="IsBusy"/>.
    /// </summary>
    public async Task<MmsSendOutcome?> SendAsync(IReadOnlyList<string> to, string? text, int subId, long threadId)
    {
        if (IsBusy)
            return null;

        IsSending = true;
        await BeginAsync();
        try
        {
            var folder = _folder;
            var outcome = await MmsOutbox.SendAsync(Platform.AppContext, to, text, HasItems ? folder : null, subId, threadId);
            if (outcome.IsAccepted && _folder == folder)
                Release();
            return outcome;
        }
        finally
        {
            IsSending = false;
            End();
        }
    }

    /// <summary>Forgets the attachments without deleting them: a waiting message has <see cref="FolderId"/> now, or the draft of a chat that closes.</summary>
    public void Release()
    {
        _folder = null;
        Tiles.Clear();
        SendAtMillis = null;
        Update();
    }

    /// <summary>The user drops all of it. Not while <see cref="IsBusy"/>: what is being sent is not theirs to drop any more.</summary>
    public void Clear()
    {
        if (IsBusy)
            return;

        var folder = _folder;
        Release();
        if (folder is not null)
            _ = Task.Run(() => Quietly(folder.Delete));
    }

    private async Task<string?> AddAsync(Func<AttachmentFolder, int, (List<AttachmentTile> Added, string? Notice)> add)
    {
        await BeginAsync();
        try
        {
            var room = Room;
            if (room == 0)
                return TooMany;

            var mine = _folder;
            var folder = mine;
            var before = mine?.Items ?? [];
            var (added, notice) = await Task.Run<(List<AttachmentTile>, string?)>(() =>
            {
                try
                {
                    folder ??= AttachmentFolder.Create(MmsOutbox.Attachments);
                    var result = add(folder, room);
                    KeepOnly(folder, before.Concat(result.Item1.Select(t => t.Item)));
                    return result;
                }
                catch (Exception ex)
                {
                    // Only the kind of error: its text can hold names and addresses.
                    global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Attaching failed: {ex.GetType().Name}");
                    KeepOnly(folder, before);
                    return ([], Failed);
                }
            });

            // The chat moved on to another conversation meanwhile, or nothing came of it.
            if (_folder != mine || added.Count == 0)
            {
                if (mine is null && folder is not null)
                    _ = Task.Run(() => Quietly(folder.Delete));
                return notice;
            }

            _folder = folder;
            foreach (var tile in added)
                Tiles.Add(tile);
            return notice;
        }
        finally
        {
            End();
        }
    }

    // What is in the folder is sent, so nothing may be left there that is not shown.
    private static void KeepOnly(AttachmentFolder? folder, IEnumerable<AttachmentItem> items)
    {
        foreach (var item in folder?.Items.Except(items).ToList() ?? [])
            Quietly(() => folder!.Remove(item));
    }

    private async Task<bool> AdoptAsync(string folderId)
    {
        var mine = _folder;
        var before = mine?.Items ?? [];
        var (folder, tiles) = await Task.Run<(AttachmentFolder?, List<AttachmentTile>)>(() =>
        {
            try
            {
                return Adopt(mine, folderId);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Taking over attachments failed: {ex.GetType().Name}");
                KeepOnly(mine, before);
                return (null, []);
            }
        });

        if (folder is null || _folder != mine)
            return false;

        if (mine is null || mine.Id == folderId)
            Tiles.Clear();
        _folder = folder;
        foreach (var tile in tiles)
            Tiles.Add(tile);
        return true;
    }

    private static (AttachmentFolder? Folder, List<AttachmentTile> Tiles) Adopt(AttachmentFolder? mine, string folderId)
    {
        if (AttachmentFolder.Open(MmsOutbox.Attachments, folderId) is not { } found)
            return (null, []);
        if (mine is null || mine.Id == folderId)
            return (found, found.Items.Select(item => TileOf(found, item)).ToList());

        var copies = found.Items.Select(item =>
        {
            using var file = File.OpenRead(found.PathOf(item));
            return TileOf(mine, mine.Add(item.Name, item.ContentType, file.CopyTo));
        }).ToList();
        return (mine, copies);
    }

    private (List<AttachmentTile> Added, string? Notice) Copy(AttachmentFolder folder, IReadOnlyList<AndroidUri> uris, int room)
    {
        var added = new List<AttachmentTile>();
        string? notice = null;
        foreach (var uri in uris)
        {
            if (added.Count >= room)
                return (added, TooMany);

            try
            {
                if (!AttachmentPicker.MayRead(uri))
                    throw new IOException();

                var (name, type) = NameAndType(uri);
                using var stream = Platform.AppContext.ContentResolver!.OpenInputStream(uri) ?? throw new IOException();
                var (tiles, problem) = Copy(folder, stream, name, type, room - added.Count);
                added.AddRange(tiles);
                notice = problem ?? notice;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Copying an attachment failed: {ex.GetType().Name}");
                notice = Failed;
            }
        }

        return (added, notice);
    }

    private (List<AttachmentTile> Added, string? Notice) Copy(AttachmentFolder folder, Stream stream, string name, string type, int room)
    {
        var kind = MmsAttachmentKinds.Of(type, name);
        if (kind == MmsAttachmentKind.Contact)
        {
            using var cards = new MemoryStream();
            CopyUpTo(stream, cards, MaxContactsBytes);
            return AddContacts(folder, ContactCard.AllFromVCard(cards.GetBuffer().AsSpan(0, (int)cards.Length)), room);
        }

        AttachmentItem item;
        try
        {
            // The size is what arrives, not what the other app says it is.
            item = folder.Add(name, type, copy => CopyUpTo(stream, copy, kind == MmsAttachmentKind.Photo ? MaxPhotoBytes : _limits.MaxMessageBytes));
        }
        catch (TooBigException)
        {
            return ([], MmsOutbox.TooBigNotice(MmsRows.FileName(name), _limits));
        }

        const string gif = "image/gif";
        if (PhotoFitter.TypeOf(folder.PathOf(item)) is { } real && (kind != MmsAttachmentKind.Photo || real == gif != (type == gif)))
        {
            // Named wrongly or not at all, a GIF would stand still, and a photo go out with the place it was taken at.
            using var file = File.OpenRead(folder.PathOf(item));
            var renamed = folder.Add(name, real, file.CopyTo);
            folder.Remove(item);
            item = renamed;
        }

        var tile = TileOf(folder, item);
        var problem = tile.Bytes == 0 ? Failed : NoticeOf([tile], null);
        if (problem is null)
            return ([tile], null);

        folder.Remove(item);
        return ([], problem);
    }

    // All of them or none: with some left out nobody would see who is missing.
    private (List<AttachmentTile> Added, string? Notice) AddContacts(AttachmentFolder folder, List<ContactCard> cards, int room)
    {
        if (cards.Count == 0)
            return ([], Failed);
        if (cards.Count > room)
            return ([], TooMany);

        var added = cards.ConvertAll(card => TileOf(folder, folder.Add(
            SharedFile.NameOf((card.Name.Length > 0 ? card.Name : card.Numbers.FirstOrDefault()) + ".vcf", "vcf"), "text/x-vcard",
            file => file.Write(Encoding.UTF8.GetBytes(card.ToVCard())))));
        if (NoticeOf(added, null) is not { } problem)
            return (added, null);

        added.ForEach(tile => folder.Remove(tile.Item));
        return ([], problem);
    }

    private static AttachmentTile TileOf(AttachmentFolder folder, AttachmentItem item)
    {
        var path = folder.PathOf(item);
        var small = item.Kind == MmsAttachmentKind.Photo ? PhotoFitter.Thumbnail(path, ThumbnailPixels) : null;
        using var picture = small is null ? null : new MemoryStream(small);
        var card = item.Kind == MmsAttachmentKind.Contact ? ContactCard.AllFromVCard(File.ReadAllBytes(path)).FirstOrDefault() : null;
        return new AttachmentTile(
            item, OutgoingPlan.CanShrink(item) ? PhotoFitter.SmallestSize(path) : item.Size, picture is null ? null : new Bitmap(picture),
            card is null ? 0 : SmsSegmentCounter.Count(card.ToSmsText()).Parts);
    }

    /// <summary>The one row a picker of phone numbers gives the right to.</summary>
    private static ContactCard ReadContact(AndroidUri uri)
    {
        using var row = Platform.AppContext.ContentResolver!.Query(
            uri, [ContactsContract.CommonDataKinds.Phone.Number, ContactsContract.Contacts.InterfaceConsts.DisplayName], null, null, null);
        if (row is null || !row.MoveToFirst() || row.GetString(0) is not { Length: > 0 } number)
            throw new IOException();
        return new ContactCard(row.GetString(1) ?? string.Empty, [number]);
    }

    private static (string Name, string Type) NameAndType(AndroidUri uri)
    {
        var resolver = Platform.AppContext.ContentResolver!;
        string? name = null;
        try
        {
            using var row = resolver.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            name = row is not null && row.MoveToFirst() ? row.GetString(0) : null;
        }
        catch (Exception)
        {
            // Not every app that gives a file has a name for it.
        }

        var type = SharedFile.TypeOf(resolver.GetType(uri) ?? string.Empty);
        name = SharedFile.NameOf(name, MimeTypeMap.Singleton?.GetExtensionFromMimeType(type));
        if (type == SharedFile.UnknownType)
            type = SharedFile.TypeOf(MimeTypeMap.Singleton?.GetMimeTypeFromExtension(Path.GetExtension(name).TrimStart('.').ToLowerInvariant()) ?? string.Empty);
        return (name, type);
    }

    private static void CopyUpTo(Stream from, Stream to, long most)
    {
        var buffer = new byte[81920];
        long copied = 0;
        while (from.Read(buffer, 0, buffer.Length) is > 0 and var read)
        {
            copied += read;
            if (copied > most)
                throw new TooBigException();
            to.Write(buffer, 0, read);
        }
    }

    private sealed class TooBigException : IOException;

    private static string Failed => LocalizationManager.Instance["Attach_Failed"];

    private static string TooMany => string.Format(LocalizationManager.Instance["Attach_TooMany"], LocalizedNumbers.Number(MmsFit.MaxItems));

    private static void Quietly(Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            // Nobody names it any more, and a later start deletes it.
            global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Removing an attachment failed: {ex.GetType().Name}");
        }
    }

    private OutgoingPlanResult Plan(IReadOnlyList<AttachmentTile> tiles, string? text) =>
        OutgoingPlan.Build(text, tiles.Select(t => t.Item).ToList(), tiles.Select(t => t.Bytes).ToList(), _limits, _people);

    private string? NoticeOf(IReadOnlyList<AttachmentTile> tiles, string? text) =>
        MmsOutbox.NoticeOf(Plan(tiles, text), _limits, tiles.Select(t => t.Name).ToList());

    // Cheap enough for every key that is pressed: the sizes are known.
    private void Update()
    {
        var texts = LocalizationManager.Instance;
        var plan = Plan(Tiles, _text);
        var notice = NoticeOf(Tiles, _text);
        var sendsMms = _people > 1 || plan.Refusal != OutgoingRefusal.None || plan.Messages.Any(m => m.Kind == OutgoingKind.Mms);
        var messages = plan.Messages.Sum(m =>
            m.Kind == OutgoingKind.Mms ? 1 : m.Items.Count > 0 ? Tiles[m.Items[0]].SmsParts : SmsSegmentCounter.Count(m.Text?.Trim()).Parts);
        var items = Tiles.Count == 1 ? texts["Attach_ItemOne"] : string.Format(texts["Attach_Items"], LocalizedNumbers.Number(Tiles.Count));
        Set(ref _notice, notice, nameof(Notice));
        Set(ref _sendsMms, sendsMms, nameof(SendsMms));
        Set(ref _summary, !HasItems ? string.Empty : notice
            ?? string.Format(texts[sendsMms ? "Attach_SummaryMms" : "Attach_SummarySms"], items, LocalizedNumbers.Number(messages)), nameof(Summary));
        Raise(nameof(HasItems));
        Raise(nameof(Room));
        Raise(nameof(FolderId));
    }

    private Task BeginAsync()
    {
        _working++;
        Raise(nameof(IsBusy));
        return _turn.WaitAsync();
    }

    private void End()
    {
        _turn.Release();
        _working--;
        Update();
        Raise(nameof(IsBusy));
    }

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        Raise(name);
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
