using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Gheychi.Core.Mms;
using Gheychi.Core.Scheduling;

namespace Gheychi.App.Services;

/// <summary>
/// The messages waiting to be sent, kept in the app preferences. Held in memory and written through; the receiver that
/// the alarm starts reads the same instance, so a claim made there is seen by the chat at once.
/// </summary>
public sealed class PreferencesScheduledSendStore : IScheduledSendStore
{
    private const string Key = "scheduled_sends_v1";

    // Apart from the texts: a version of the app from before MMS would send the text without what belongs to it.
    private const string MultimediaKey = "scheduled_sends_mms_v1";
    private const string SendingKey = "mms_sending_v1";

    private readonly object _gate = new();
    private readonly List<ScheduledMessage> _messages = [];
    private readonly List<MmsSendJob> _sending = [];
    private readonly IReadOnlyList<MmsSendJob> _interrupted;

    public PreferencesScheduledSendStore()
    {
        _messages.AddRange(Read(Key, AppJsonContext.Default.ListScheduledMessage).Where(m => !string.IsNullOrWhiteSpace(m.Text) && !string.IsNullOrEmpty(m.Id)));
        _messages.AddRange(Read(MultimediaKey, AppJsonContext.Default.ListScheduledMessage));
        // Before anybody can claim one of the waiting: the clean-up works on what is left here while messages are sent.
        _sending.AddRange(Read(SendingKey, AppJsonContext.Default.ListMmsSendJob).Where(job => !job.StillWaits(_messages)));
        _interrupted = [.. _sending];
    }

    private static List<T> Read<T>(string key, JsonTypeInfo<List<T>> type)
    {
        try
        {
            var raw = Preferences.Default.Get(key, string.Empty);
            return string.IsNullOrEmpty(raw) ? [] : JsonSerializer.Deserialize(raw, type) ?? [];
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the scheduled messages failed: {ex.GetType().Name}");
            return [];
        }
    }

    public event Action? Changed;

    public IReadOnlyList<ScheduledMessage> GetAll()
    {
        lock (_gate)
            return _messages.OrderBy(m => m.SendAtMillis).ToList();
    }

    public IReadOnlyList<ScheduledMessage> ForThread(long threadId)
    {
        lock (_gate)
            return _messages.Where(m => m.ThreadId == threadId).OrderBy(m => m.SendAtMillis).ToList();
    }

    public void Add(ScheduledMessage message)
    {
        lock (_gate)
        {
            _messages.RemoveAll(m => m.Id == message.Id);
            _messages.Add(message);
            Persist(message.IsMultimedia);
        }

        Changed?.Invoke();
    }

    public ScheduledMessage? Claim(string id)
    {
        ScheduledMessage? claimed;
        lock (_gate)
        {
            claimed = _messages.Find(m => m.Id == id);
            if (claimed is null)
                return null;

            // First of the two, so that whenever the app ends one of them has the message.
            if (claimed.IsMultimedia)
            {
                _sending.RemoveAll(job => job.Message.Id == id);
                _sending.Add(new MmsSendJob(claimed));
                Write(SendingKey, _sending, AppJsonContext.Default.ListMmsSendJob);
            }

            _messages.Remove(claimed);
            Persist(claimed.IsMultimedia);
        }

        Changed?.Invoke();
        return claimed;
    }

    public IReadOnlyList<MmsSendJob> Sending()
    {
        lock (_gate)
            return _sending.ToList();
    }

    public IReadOnlyList<MmsSendJob> Interrupted()
    {
        lock (_gate)
            return _interrupted.Where(old => _sending.Exists(job => job.Message.Id == old.Message.Id)).ToList();
    }

    public bool Save(MmsSendJob job)
    {
        lock (_gate)
        {
            _sending.RemoveAll(other => other.Message.Id == job.Message.Id);
            _sending.Add(job);
            try
            {
                // With everything before it, the claim included: after this the message may be handed over, and must not be found waiting again.
                return Preferences.Default.SetNow(SendingKey, JsonSerializer.Serialize(_sending, AppJsonContext.Default.ListMmsSendJob));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Saving a message being sent failed: {ex.GetType().Name}");
                return false;
            }
        }
    }

    public void Finish(string id)
    {
        lock (_gate)
        {
            if (_sending.RemoveAll(job => job.Message.Id == id) > 0)
                Write(SendingKey, _sending, AppJsonContext.Default.ListMmsSendJob);
        }
    }

    private void Persist(bool multimedia) =>
        Write(multimedia ? MultimediaKey : Key, _messages.Where(m => m.IsMultimedia == multimedia).ToList(), AppJsonContext.Default.ListScheduledMessage);

    private static void Write<T>(string key, List<T> values, JsonTypeInfo<List<T>> type)
    {
        try
        {
            Preferences.Default.Set(key, JsonSerializer.Serialize(values, type));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Saving the scheduled messages failed: {ex.GetType().Name}");
        }
    }
}
