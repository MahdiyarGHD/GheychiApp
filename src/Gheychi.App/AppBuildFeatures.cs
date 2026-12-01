namespace Gheychi.App;

public static class AppBuildFeatures
{
#if GOOGLE_PLAY
    public const bool FeedbackAndSpamReportingEnabled = false;
    public const bool SpamModelUpdatesEnabled = false;
#else
    public const bool FeedbackAndSpamReportingEnabled = true;
    public const bool SpamModelUpdatesEnabled = true;
#endif
}
