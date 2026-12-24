using System.Text.Json.Serialization;

namespace Gheychi.Core.Models;

/// <summary>
/// Text typed into a conversation and not sent. The address and name are kept so a conversation with no message yet
/// (a new one) can still be listed.
/// </summary>
/// <param name="Attachments">The private folder of what is attached to the text; null for text alone.</param>
/// <param name="SendAtMillis">The time chosen to send it at; null to send it at once.</param>
public sealed record MessageDraft(long ThreadId, string Address, string Name, int SubId, string Text, long DateMs,
    // Left out when there is none, so that a draft without attachments is saved as it always was.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Attachments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SendAtMillis = null);
