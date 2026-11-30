using System.Collections;

namespace Gheychi.Core.Models;

/// <summary>The oldest provider row of a page. The next older page is read from below it, by value rather than by
/// OFFSET: rows stored or deleted above it don't shift it, and the provider doesn't walk the skipped rows.</summary>
public readonly record struct SmsPageCursor(long DateMs, long Id);

/// <summary>
/// A page of messages plus how many provider rows it was read from. Reaction SMS are folded into
/// the message they react to, so the list can be shorter than the page; paging (offset, "is there
/// more") has to count provider rows, not list items.
/// </summary>
public sealed class SmsMessagePage(List<SmsMessage> messages, int rawCount, SmsPageCursor? oldest = null) : IReadOnlyList<SmsMessage>
{
    public int RawCount { get; } = rawCount;

    /// <summary>Taken from the provider rows, not the list: the oldest row may be a reaction that was folded away.</summary>
    public SmsPageCursor? Oldest { get; } = oldest;

    public int Count => messages.Count;

    public SmsMessage this[int index] => messages[index];

    public IEnumerator<SmsMessage> GetEnumerator() => messages.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public static int RawCountOf(IReadOnlyList<SmsMessage> messages) =>
        messages is SmsMessagePage page ? page.RawCount : messages.Count;

    public static SmsPageCursor? OldestOf(IReadOnlyList<SmsMessage> messages) =>
        messages is SmsMessagePage page ? page.Oldest : null;
}
