namespace Gheychi.App.Platforms.Android.Notifications;

internal static class NotificationIds
{
    public const string ChannelMessages = "messages";
    public const string GroupKey = "com.evergreen.gheychiapp.MESSAGES";
    public const int SummaryId = 1;

    public const string ChannelSpamDigest = "spam_digest";
    public const string SpamDigestGroupKey = "com.evergreen.gheychiapp.SPAM_DIGEST";
    public const int SpamDigestId = 2;

    public const string ChannelDelivery = "delivery_reports";
    public const string DeliveryGroupKey = "com.evergreen.gheychiapp.DELIVERY";
    public const string DeliveryTag = "delivery";

#if SELF_UPDATE
    public const string ChannelUpdates = "app_updates";
    public const string UpdateGroupKey = "com.evergreen.gheychiapp.UPDATES";
    public const int UpdateId = 3;
#endif

    public const string ExtraThreadId = "com.evergreen.gheychiapp.THREAD_ID";
    public const string ExtraAddress = "com.evergreen.gheychiapp.ADDRESS";
    public const string ExtraName = "com.evergreen.gheychiapp.NAME";
    public const string ExtraSubId = "com.evergreen.gheychiapp.SUB_ID";
    public const string ExtraMayBeGroup = "com.evergreen.gheychiapp.MAY_BE_GROUP";
    public const string ExtraCode = "com.evergreen.gheychiapp.CODE";
    public const string ExtraOpenSpamTab = "com.evergreen.gheychiapp.OPEN_SPAM_TAB";
#if SELF_UPDATE
    public const string ExtraOpenAbout = "com.evergreen.gheychiapp.OPEN_ABOUT";
#endif

    private const int ThreadIdBase = 1000;
    private const int ThreadIdRange = 100_000_000;

    public static int ForThread(long threadId) => ThreadIdBase + (int)(threadId % ThreadIdRange);

    /// <summary>Request codes must differ per thread and per action, or the PendingIntents overwrite each other.</summary>
    public static int RequestCode(long threadId, PendingSlot slot) => ForThread(threadId) * 4 + (int)slot;

    public enum PendingSlot
    {
        Open = 0,
        MarkRead = 1,
        Reply = 2,
        CopyCode = 3
    }
}
