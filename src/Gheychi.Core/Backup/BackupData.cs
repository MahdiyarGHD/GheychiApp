using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gheychi.Core.Folders;

namespace Gheychi.Core.Backup;

/// <summary>
/// Everything a backup holds. Conversations are named by their address: thread and message ids mean nothing on another phone.
/// A field added later needs a default value, so files written before it still open.
/// </summary>
public sealed record BackupData(
    long CreatedAtMs,
    IReadOnlyList<BackupMessage> Messages,
    IReadOnlyList<string> Pinned,
    IReadOnlyList<string> Archived,
    IReadOnlyList<BackupFolder> Folders,
    IReadOnlyList<BackupDraft> Drafts,
    IReadOnlyList<string> Blocked,
    IReadOnlyList<string> Trusted,
    BackupSettings Settings);

public sealed record BackupMessage(
    string Address,
    string Body,
    long DateMs,
    int Type,
    bool Read,
    int Status,
    bool Starred = false,
    string? Reaction = null,
    bool ReactionFromMe = false);

public sealed record BackupFolder(string Id, string Name, string IconKey, SmartFolder? Smart, IReadOnlyList<string> Addresses);

public sealed record BackupDraft(string Address, string Name, string Text, long DateMs);

/// <summary>A setting the file does not have is null, and restoring leaves the phone's own as it is.</summary>
public sealed record BackupSettings
{
    public int? Theme { get; init; }
    public string? Accent { get; init; }
    public int? TextSize { get; init; }
    public string? Language { get; init; }
    public int? Calendar { get; init; }
    public bool? ShowContentOnLockScreen { get; init; }
    public bool? DeliveryNotifications { get; init; }
    public bool? OpenInSmallWindow { get; init; }
    public bool? ChatBubbles { get; init; }
    public bool? AutoCopyDynamicPassword { get; init; }
    public int? SendDelaySeconds { get; init; }
    public bool? ShowCharCounter { get; init; }
    public bool? ShowQuickReplies { get; init; }
    public string? QuickReplies { get; init; }
    public bool? MmsAutoDownload { get; init; }
    public bool? MmsDownloadRoaming { get; init; }
    public bool? ShowFolderCounts { get; init; }
    public bool? ShowFolderBar { get; init; }
    public bool? RememberLastFolder { get; init; }
    public bool? AutoUpdateCheck { get; init; }
    public bool? SpamEnabled { get; init; }
    public float? SpamThreshold { get; init; }
    public int? SpamRetentionDays { get; init; }
    public bool? SpamDigestEnabled { get; init; }
    public int? SpamDigestMinute { get; init; }
}

/// <summary>A message as it is stored on this phone.</summary>
public sealed record StoredSms(long Id, long ThreadId, BackupMessage Message);

[JsonSerializable(typeof(BackupData))]
internal sealed partial class BackupJsonContext : JsonSerializerContext
{
    // The relaxed encoder keeps Persian text as it is: the default one writes six characters for every letter.
    public static readonly BackupJsonContext Compact = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    });
}
