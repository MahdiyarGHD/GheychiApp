using System.Text.Json;
using Gheychi.Core.Models;
using Gheychi.Core.Services;

namespace Gheychi.App.Services;

/// <summary>
/// Unsent drafts, kept in the app preferences. Held in memory and written through: the inbox reads them on every refresh.
/// </summary>
public sealed class PreferencesDraftStore : IDraftStore
{
    private const string Key = "message_drafts_v1";

    private readonly object _gate = new();
    private readonly Dictionary<long, MessageDraft> _drafts = [];
    private int _version;

    public PreferencesDraftStore()
    {
        try
        {
            var raw = Preferences.Default.Get(Key, string.Empty);
            if (!string.IsNullOrEmpty(raw) && JsonSerializer.Deserialize(raw, AppJsonContext.Default.ListMessageDraft) is { } saved)
            {
                foreach (var draft in saved.Where(HasContent))
                    _drafts[draft.ThreadId] = draft;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the drafts failed: {ex}");
        }
    }

    public int Version
    {
        get
        {
            lock (_gate)
                return _version;
        }
    }

    public MessageDraft? Get(long threadId)
    {
        lock (_gate)
            return _drafts.GetValueOrDefault(threadId);
    }

    public IReadOnlyCollection<MessageDraft> GetAll()
    {
        lock (_gate)
            return _drafts.Values.ToList();
    }

    public void Save(MessageDraft draft)
    {
        if (!HasContent(draft))
        {
            Remove(draft.ThreadId);
            return;
        }

        lock (_gate)
        {
            if (_drafts.TryGetValue(draft.ThreadId, out var known) && known.Text == draft.Text
                && known.Attachments == draft.Attachments && known.SendAtMillis == draft.SendAtMillis)
                return;

            _drafts[draft.ThreadId] = draft;
            Persist();
        }
    }

    public void SaveText(MessageDraft draft, bool onlyIfKept)
    {
        // The outbox removes drafts from another thread.
        lock (_gate)
        {
            var known = _drafts.GetValueOrDefault(draft.ThreadId);
            if (known is not null || !onlyIfKept)
                Save(draft with { Attachments = known?.Attachments });
        }
    }

    public void Remove(long threadId) => Remove([threadId]);

    public void Remove(IEnumerable<long> threadIds)
    {
        lock (_gate)
        {
            var removed = false;
            foreach (var id in threadIds)
                removed |= _drafts.Remove(id);

            if (removed)
                Persist();
        }
    }

    private static bool HasContent(MessageDraft draft) =>
        !string.IsNullOrWhiteSpace(draft.Text) || draft.Attachments is not null || draft.SendAtMillis is not null;

    private void Persist()
    {
        _version++;
        try
        {
            Preferences.Default.Set(Key, JsonSerializer.Serialize(_drafts.Values.ToList(), AppJsonContext.Default.ListMessageDraft));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Saving the drafts failed: {ex}");
        }
    }
}
