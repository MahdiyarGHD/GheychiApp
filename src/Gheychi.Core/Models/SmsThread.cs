namespace Gheychi.Core.Models;

/// <param name="Address">Of a group, everyone's: see <see cref="Services.GroupConversation"/>.</param>
public sealed record SmsThread(
    long ThreadId,
    string Address,
    string? ContactName,
    string Snippet,
    DateTime Timestamp,
    int TotalCount,
    int UnreadCount,
    bool HasFailed,
    int SubId,
    bool HasDraft = false
);
